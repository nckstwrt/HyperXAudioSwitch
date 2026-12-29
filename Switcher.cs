using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;

namespace HyperXAudioSwitch
{
    internal enum HeadsetState { Unknown, NoDongle, Off, On }

    /// <summary>
    /// Follows the headset on a background thread and moves the Windows default output to match:
    /// headset turned on -> headset; headset off -> speakers.
    ///
    /// While the headset is on, the output is only changed at the moment it turns on, so choosing another
    /// device by hand sticks. While it is off, the headset is never left as the default.
    ///
    /// Each time the headset turns on, the auto power-off delay chosen in the menu is set and read back. Until one
    /// is chosen, the delay is only read, for the menu. It is set before it is read because the headset can take
    /// over two seconds to answer, and an answer to a question asked before the change would look like a refusal.
    /// </summary>
    internal sealed class Switcher : IDisposable
    {
        private const int AskEveryMs = 5000;        // backup for the dongle's own notices
        private const int SilentAfterMs = 20000;    // no answer for this long: reopen the dongle
        private const int OffSettleMs = 1500;       // rides out a brief loss of signal
        private const int LookForDongleMs = 3000;
        private const int RetrySwitchMs = 1000;
        private const int AutoOffTries = 3;
        private const int AutoOffWaitMs = 4000;     // answers take 35 ms to just over 2 s
        private const int AutoOffSettleMs = 1000;   // after the headset turns on
        private const int ReadBackAfterMs = 300;

        private readonly AutoResetEvent wake = new AutoResetEvent(false);
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private readonly Thread thread;
        private volatile bool stopping;
        private volatile HeadsetState state = HeadsetState.Unknown;
        private bool switchToHeadset;               // turned on, but the output has not been moved yet
        private string lastProblem;
        private string lastAnswerText;
        private volatile int headsetAutoOff = -1;   // seconds, as last read from the headset; -1 = not read yet
        private volatile bool autoOffChosen;        // a delay was chosen in the menu since the last check
        private AutoOffStep autoOffStep = AutoOffStep.Idle;
        private long autoOffAt;                     // when to take the next step
        private int setsLeft, asksLeft;

        private enum AutoOffStep { Idle, Set, Ask }

        public Switcher()
        {
            thread = new Thread(Run) { IsBackground = true, Name = "Headset watcher" };
            thread.SetApartmentState(ApartmentState.MTA);
        }

        /// <summary>Raised on the background thread.</summary>
        public event Action StateChanged;

        public HeadsetState State => state;

        /// <summary>The headset's auto power-off delay in seconds, as last read; -1 = not read yet.</summary>
        public int HeadsetAutoOff => headsetAutoOff;

        public void Start() => thread.Start();

        /// <summary>Applies a changed choice of speakers now.</summary>
        public void SpeakersChosen(string previousId)
        {
            AudioOutput speakers = AudioOutputs.PickSpeakers(AudioOutputs.List(), Settings.SpeakersId);
            if (state != HeadsetState.On && speakers != null)
                foreach (int role in AudioOutputs.Roles.Where(r => AudioOutputs.GetDefault(r) == previousId))
                    Move(role, speakers);
            wake.Set();
        }

        /// <summary>Applies a changed choice of auto power-off now, or when the headset is next on.</summary>
        public void AutoOffChosen()
        {
            autoOffChosen = true;
            wake.Set();
        }

        public void Dispose()
        {
            stopping = true;
            wake.Set();
            if (thread.IsAlive)
                thread.Join(3000);
        }

        private void Run()
        {
            while (!stopping)
            {
                try
                {
                    using (HeadsetLink link = HeadsetLink.TryOpen())
                    {
                        if (link != null)
                        {
                            Log.Write("Dongle opened");
                            Follow(link);
                        }
                        else
                        {
                            SetState(HeadsetState.NoDongle);
                        }
                    }
                }
                catch (Exception e)
                {
                    Problem("Dongle: " + (e.InnerException ?? e).Message);
                }
                if (!stopping)
                    wake.WaitOne(LookForDongleMs);
            }
        }

        private void Follow(HeadsetLink link)
        {
            long nextAsk = 0, lastAnswer = clock.ElapsedMilliseconds, offSince = -1;
            while (!stopping)
            {
                long now = clock.ElapsedMilliseconds;
                if (now >= nextAsk)
                {
                    if (now - lastAnswer > SilentAfterMs)
                        throw new TimeoutException("no answer for " + (now - lastAnswer) / 1000 + " s, reopening");
                    link.Ask();
                    nextAsk = now + AskEveryMs;
                }

                long until = nextAsk;
                if (offSince >= 0)
                    until = Math.Min(until, offSince + OffSettleMs);
                if (switchToHeadset)
                    until = Math.Min(until, now + RetrySwitchMs);
                if (autoOffStep != AutoOffStep.Idle)
                    until = Math.Min(until, autoOffAt);

                int signalled = WaitHandle.WaitAny(new[] { wake, link.Readable }, (int)Math.Max(0, until - now));
                now = clock.ElapsedMilliseconds;
                if (signalled == 1)
                {
                    byte[] report = link.Take();
                    int? autoOff = HeadsetLink.ReadAutoOff(report);
                    if (autoOff != null)
                        AutoOffAnswered(autoOff.Value, report, now);
                    bool? on = HeadsetLink.ReadLinkState(report);
                    string text = BitConverter.ToString(report, 0, 10) + (on == null ? "" : on.Value ? " (headset on)" : " (headset off)");
                    if (HeadsetLink.IsNotice(report))
                        Log.Write("Notice from dongle: " + text);
                    else if (on != null && text != lastAnswerText)
                        Log.Write("Answer from dongle: " + (lastAnswerText = text));
                    if (on != null)
                    {
                        lastAnswer = now;
                        if (on.Value)
                        {
                            offSince = -1;
                            SetState(HeadsetState.On);
                        }
                        else if (state != HeadsetState.On)
                        {
                            SetState(HeadsetState.Off);
                        }
                        else if (offSince < 0)
                        {
                            offSince = now;
                        }
                    }
                }
                if (offSince >= 0 && now >= offSince + OffSettleMs)
                {
                    offSince = -1;
                    SetState(HeadsetState.Off);
                }
                MatchOutput();
                KeepAutoOff(link, now);
            }
        }

        /// <summary>Starts setting (when a delay has been chosen) or reading the headset's auto power-off delay.</summary>
        private void StartAutoOff(long at)
        {
            autoOffStep = Settings.AutoOffSeconds >= 0 ? AutoOffStep.Set : AutoOffStep.Ask;
            autoOffAt = at;
            setsLeft = AutoOffTries;
            asksLeft = AutoOffTries;
        }

        private void KeepAutoOff(HeadsetLink link, long now)
        {
            if (state != HeadsetState.On)
            {
                autoOffStep = AutoOffStep.Idle;     // a choice made now stays flagged until the headset is on
                return;
            }
            if (autoOffChosen)
            {
                autoOffChosen = false;
                StartAutoOff(now);
            }
            if (autoOffStep == AutoOffStep.Idle || now < autoOffAt)
                return;

            int wanted = Settings.AutoOffSeconds;
            if (autoOffStep == AutoOffStep.Set)
            {
                if (setsLeft-- == 0)
                {
                    autoOffStep = AutoOffStep.Idle;
                    Problem("The headset kept " + HeadsetLink.DescribeAutoOff(headsetAutoOff) + " when set to " + HeadsetLink.DescribeAutoOff(wanted));
                    return;
                }
                link.SetAutoOff(wanted);
                Log.Write("Set the headset to turn itself off after: " + HeadsetLink.DescribeAutoOff(wanted) + " (" + BitConverter.ToString(HeadsetLink.AutoOffRequest(wanted), 0, 10) + ")");
                autoOffStep = AutoOffStep.Ask;
                autoOffAt = now + ReadBackAfterMs;
                asksLeft = AutoOffTries;
                return;
            }
            if (asksLeft-- == 0)
            {
                autoOffStep = AutoOffStep.Idle;
                Problem("The headset did not say when it turns itself off");
                return;
            }
            link.AskAutoOff();
            autoOffAt = now + AutoOffWaitMs;
        }

        private void AutoOffAnswered(int seconds, byte[] report, long now)
        {
            Log.Write("Headset turns itself off when idle after: " + HeadsetLink.DescribeAutoOff(seconds) + " (" + BitConverter.ToString(report, 0, 10) + ")");
            headsetAutoOff = seconds;
            StateChanged?.Invoke();
            if (autoOffStep == AutoOffStep.Idle)
                return;
            int wanted = Settings.AutoOffSeconds;
            if (wanted < 0 || wanted == seconds)
            {
                autoOffStep = AutoOffStep.Idle;
                return;
            }
            // Not taken yet (or an answer to a question from before the choice changed): set it again.
            autoOffStep = AutoOffStep.Set;
            autoOffAt = now;
        }

        private void SetState(HeadsetState next)
        {
            if (state == next)
                return;
            Log.Write("Headset: " + state + " -> " + next);
            state = next;
            switchToHeadset = next == HeadsetState.On;
            if (next == HeadsetState.On)
                StartAutoOff(clock.ElapsedMilliseconds + AutoOffSettleMs);
            if (next == HeadsetState.NoDongle)
                headsetAutoOff = -1;
            lastProblem = null;
            StateChanged?.Invoke();
        }

        private void MatchOutput()
        {
            if (state != HeadsetState.Off && !switchToHeadset)
                return;
            try
            {
                List<AudioOutput> outputs = AudioOutputs.List();
                AudioOutput headset = outputs.FirstOrDefault(o => o.IsHeadset);
                if (switchToHeadset)
                {
                    if (headset == null)
                    {
                        Problem("The headset is on but Windows has no active output for it yet");
                        return;
                    }
                    foreach (int role in AudioOutputs.Roles.Where(r => AudioOutputs.GetDefault(r) != headset.Id))
                        Move(role, headset);
                    switchToHeadset = false;
                }
                else if (headset != null)
                {
                    int[] wrong = AudioOutputs.Roles.Where(r => AudioOutputs.GetDefault(r) == headset.Id).ToArray();
                    if (wrong.Length == 0)
                        return;
                    AudioOutput speakers = AudioOutputs.PickSpeakers(outputs, Settings.SpeakersId);
                    if (speakers == null)
                    {
                        Problem("The headset is off but there is no other active output");
                        return;
                    }
                    foreach (int role in wrong)
                        Move(role, speakers);
                }
            }
            catch (Exception e)
            {
                Problem("Changing the output failed: " + e.Message);
            }
        }

        private static void Move(int role, AudioOutput output)
        {
            AudioOutputs.SetDefault(output.Id, role);
            Log.Write("Default output (" + new[] { "console", "multimedia", "communications" }[role] + ") -> " + output.Name);
        }

        /// <summary>Logs a problem once, not on every retry.</summary>
        private void Problem(string text)
        {
            if (text != lastProblem)
                Log.Write(text);
            lastProblem = text;
        }
    }
}
