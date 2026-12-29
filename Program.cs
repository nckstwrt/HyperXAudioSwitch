using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace HyperXAudioSwitch
{
    internal static class Program
    {
        [STAThread]
        private static void Main()
        {
            using (new Mutex(true, @"Local\HyperXAudioSwitch", out bool first))
            {
                if (!first)
                    return;
                Application.EnableVisualStyles();
                Application.Run(new TrayApp());
            }
        }
    }

    /// <summary>%LOCALAPPDATA%\HyperXAudioSwitch: writable wherever the program itself is kept.</summary>
    internal static class DataFolder
    {
        private static readonly string folder = Directory.CreateDirectory(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HyperXAudioSwitch")).FullName;

        public static string PathOf(string fileName) => Path.Combine(folder, fileName);
    }

    internal static class Log
    {
        private const long MaxBytes = 1024 * 1024;
        private static readonly object gate = new object();

        public static readonly string FilePath = DataFolder.PathOf("HyperXAudioSwitch.log");

        public static void Write(string text)
        {
            lock (gate)
            {
                try
                {
                    if (File.Exists(FilePath) && new FileInfo(FilePath).Length > MaxBytes)
                        File.WriteAllText(FilePath, "");
                    File.AppendAllText(FilePath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff ") + text + Environment.NewLine);
                }
                catch (IOException)
                {
                    // Another program has the log open exclusively; switching matters more than this line.
                }
            }
        }
    }

    /// <summary>The chosen speakers, the chosen auto power-off, and whether the program starts with Windows.</summary>
    internal static class Settings
    {
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunName = "HyperXAudioSwitch";

        private static readonly string filePath = DataFolder.PathOf("speakers.txt");
        private static volatile string speakersId = File.Exists(filePath) ? File.ReadAllText(filePath).Trim() : "";

        /// <summary>The output to use while the headset is off; empty = the PC's own speakers.</summary>
        public static string SpeakersId
        {
            get => speakersId;
            set
            {
                speakersId = value;
                File.WriteAllText(filePath, value);
            }
        }

        private static readonly string autoOffPath = DataFolder.PathOf("autooff.txt");
        private static volatile int autoOffSeconds = File.Exists(autoOffPath) && int.TryParse(File.ReadAllText(autoOffPath).Trim(), out int s) ? s : -1;

        /// <summary>The auto power-off delay to keep the headset at, in seconds; -1 = never chosen, so never changed.</summary>
        public static int AutoOffSeconds
        {
            get => autoOffSeconds;
            set
            {
                autoOffSeconds = value;
                File.WriteAllText(autoOffPath, value.ToString());
            }
        }

        public static bool StartWithWindows
        {
            get
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKey))
                    return string.Equals(key?.GetValue(RunName) as string, RunCommand, StringComparison.OrdinalIgnoreCase);
            }
            set
            {
                using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (value)
                        key.SetValue(RunName, RunCommand);
                    else
                        key.DeleteValue(RunName, false);
                }
            }
        }

        private static string RunCommand => "\"" + Application.ExecutablePath + "\"";
    }

    internal sealed class TrayApp : ApplicationContext
    {
        private readonly WindowsFormsSynchronizationContext ui = new WindowsFormsSynchronizationContext();
        private readonly ContextMenuStrip menu = new ContextMenuStrip();
        private readonly NotifyIcon tray = new NotifyIcon();
        private readonly Switcher switcher = new Switcher();
        private readonly Icon headphones, speakers;

        public TrayApp()
        {
            Log.Write("Started " + Application.ExecutablePath + " " + Application.ProductVersion);
            LogOutputs();

            headphones = Glyph('\uE7F6');
            speakers = Glyph('\uE767');
            menu.Items.Add("");     // an empty menu would never open; Opening fills it
            menu.Opening += (s, e) => FillMenu();
            tray.ContextMenuStrip = menu;
            ShowState();
            tray.Visible = true;

            switcher.StateChanged += () => ui.Post(_ => ShowState(), null);
            switcher.Start();
        }

        private static void LogOutputs()
        {
            try
            {
                foreach (AudioOutput output in AudioOutputs.List())
                    Log.Write("Output: " + output.Name + (output.IsHeadset ? " [headset]" : output.IsPhysicalSpeakers ? " [PC speakers]" : output.IsVirtual ? " [virtual]" : "") + "  " + output.Hardware);
            }
            catch (Exception e)
            {
                // At sign-in the Windows audio service may not be up yet. The switcher keeps trying on its own.
                Log.Write("Cannot list the outputs yet: " + e.Message);
            }
        }

        private string StateText
        {
            get
            {
                switch (switcher.State)
                {
                    case HeadsetState.On: return "Headset is on";
                    case HeadsetState.Off: return "Headset is off";
                    case HeadsetState.NoDongle: return "Dongle is not plugged in";
                    default: return "Checking the headset...";
                }
            }
        }

        private void ShowState()
        {
            tray.Icon = switcher.State == HeadsetState.On ? headphones : speakers;
            tray.Text = "HyperX audio switch: " + StateText;
        }

        private void FillMenu()
        {
            menu.Items.Clear();
            menu.Items.Add(new ToolStripMenuItem(StateText) { Enabled = false });
            menu.Items.Add(new ToolStripSeparator());

            List<AudioOutput> outputs = AudioOutputs.List();
            AudioOutput current = AudioOutputs.PickSpeakers(outputs, Settings.SpeakersId);
            var choose = new ToolStripMenuItem("When the headset is off, use");
            foreach (AudioOutput output in outputs.Where(o => !o.IsHeadset))
            {
                choose.DropDownItems.Add(new ToolStripMenuItem(output.Name, null, (s, e) => Choose(output.Id, current?.Id))
                {
                    Checked = output == current,
                });
            }
            menu.Items.Add(choose);
            menu.Items.Add(AutoOffMenu());

            bool startup = Settings.StartWithWindows;
            menu.Items.Add(new ToolStripMenuItem("Start with Windows", null, (s, e) => Settings.StartWithWindows = !startup) { Checked = startup });
            menu.Items.Add(new ToolStripMenuItem("Open log", null, (s, e) => Process.Start("notepad.exe", "\"" + Log.FilePath + "\"")));
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem("Exit", null, (s, e) => ExitThread()));
        }

        private ToolStripMenuItem AutoOffMenu()
        {
            // HyperX's own app stops at 30 minutes. The headset stores longer delays (tested up to 18 hours).
            int[] choices = { 600, 1200, 1800, 3600, 7200, 14400, HeadsetLink.AutoOffNever };
            int read = switcher.HeadsetAutoOff, chosen = Settings.AutoOffSeconds;
            int shown = chosen >= 0 ? chosen : read;
            var item = new ToolStripMenuItem("Turn the headset off when idle");
            foreach (int seconds in choices)
            {
                string text = seconds == HeadsetLink.AutoOffNever ? "Never" : "After " + HeadsetLink.DescribeAutoOff(seconds);
                item.DropDownItems.Add(new ToolStripMenuItem(text, null, (s, e) => ChooseAutoOff(seconds)) { Checked = seconds == shown });
            }
            if (shown >= 0 && Array.IndexOf(choices, shown) < 0)
                item.DropDownItems.Add(new ToolStripMenuItem("After " + HeadsetLink.DescribeAutoOff(shown) + " (set elsewhere)") { Checked = true, Enabled = false });

            string note = null;
            if (switcher.State != HeadsetState.On && (read < 0 || chosen >= 0 && chosen != read))
                note = chosen >= 0 ? "Applies when the headset is next on" : "Shows the headset's setting once it is on";
            else if (switcher.State == HeadsetState.On && read < 0)
                note = "Reading the headset's setting...";
            if (note != null)
            {
                item.DropDownItems.Add(new ToolStripSeparator());
                item.DropDownItems.Add(new ToolStripMenuItem(note) { Enabled = false });
            }
            return item;
        }

        private void ChooseAutoOff(int seconds)
        {
            Settings.AutoOffSeconds = seconds;
            Log.Write("Auto power-off chosen: " + HeadsetLink.DescribeAutoOff(seconds));
            switcher.AutoOffChosen();
        }

        private void Choose(string id, string previousId)
        {
            Settings.SpeakersId = id;
            switcher.SpeakersChosen(previousId);
        }

        protected override void ExitThreadCore()
        {
            tray.Visible = false;
            switcher.Dispose();
            Log.Write("Stopped");
            base.ExitThreadCore();
        }

        /// <summary>Draws a Windows icon-font symbol in the taskbar's text colour.</summary>
        private static Icon Glyph(char symbol)
        {
            bool light;
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                light = key?.GetValue("SystemUsesLightTheme") is int value && value != 0;

            int size = SystemInformation.SmallIconSize.Width;
            using (var bitmap = new Bitmap(size, size))
            using (Graphics graphics = Graphics.FromImage(bitmap))
            using (var font = new Font("Segoe MDL2 Assets", size, GraphicsUnit.Pixel))
            using (var format = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            {
                graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                graphics.DrawString(symbol.ToString(), font, light ? Brushes.Black : Brushes.White, new RectangleF(0, 0, size, size), format);
                return Icon.FromHandle(bitmap.GetHicon());
            }
        }
    }
}
