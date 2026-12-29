# HyperX Audio Switch

A small Windows tray app for the **HyperX Cloud III S Wireless** headset. Turn the headset on and your sound goes to it. Turn it off and your sound goes back to your speakers.

Windows can't do this by itself with this headset: the USB dongle looks like a working sound device even when the headset is off, so sound keeps going to a headset nobody is wearing. This app asks the dongle whether the headset is really connected.

## Download

Get `HyperXAudioSwitch.exe` from the [latest release](https://github.com/nckstwrt/HyperXAudioSwitch/releases/latest), put it somewhere permanent, and run it. There is nothing to install.

The program isn't code-signed, so Windows may warn you the first time you run it. Choose **More info**, then **Run anyway**, or build it yourself from the source here.

## What you need

- A HyperX Cloud III S Wireless headset, connected through its USB dongle (USB ID `03F0:02CC` or `03F0:06BE`)
- 64-bit Windows 11, or Windows 10 version 1903 or later

Other HyperX headsets, including the Cloud III Wireless without the S, use different commands and won't work. Bluetooth and wired connections aren't covered either.

It has been tested on Windows 11 with a `02CC` dongle. The `06BE` dongle is an earlier ID for the same headset and answers the same commands, but I haven't been able to test one. If you have one, please open an issue and say whether it works.

## How it behaves

- **Headset turned on:** sound moves to the headset straight away. If you then choose another output in Windows, the app leaves it alone.
- **Headset turned off:** sound moves to your speakers after about 1.5 seconds. The delay stops a brief loss of signal from switching it.
- **While the headset is off:** if something makes the headset the default output again, the app moves it back to the speakers within about 5 seconds.
- **Microphone:** not changed.
- **Apps with their own output:** an app you have set to a particular output in the Windows volume mixer stays on that output.
- **The headset's own power-off timer:** left alone unless you choose a setting in the tray menu (see below).

## The tray icon

It is a headphones symbol when the headset is on, and a speaker otherwise. It may be behind the `^` arrow near the clock. Right-click it to:

- **When the headset is off, use:** choose which speakers to switch to. Until you choose, it uses your PC's own speakers.
- **Turn the headset off when idle:** the headset turns itself off after it has been idle for a while (20 minutes on the headset this was tested with). Choose 10, 20 or 30 minutes, 1, 2 or 4 hours, or **Never**. HyperX's own app stops at 30 minutes. The headset accepts and stores the longer times, but nobody has yet waited that long to confirm it actually stays on. The menu shows the headset's current setting once the headset is on. Your choice is sent to the headset straight away, or the next time it is on, and again each time it turns on. Until you choose, the app never changes it.
- **Start with Windows:** off until you tick it. If you move the program later, run it from the new place and tick this again.
- **Open log:** see what the app has done.

## Removing it

Untick **Start with Windows**, choose **Exit**, and delete the program. Its log and your choices are in `%LOCALAPPDATA%\HyperXAudioSwitch`, which you can delete too.

## Building it

With the [.NET SDK](https://dotnet.microsoft.com/download) (version 9 or later) on Windows:

```
dotnet build -c Release
```

The program is written to `bin\Release\HyperXAudioSwitch.exe`.

## How it works

The dongle has a command channel that takes 64-byte HID reports:

| | Bytes |
|---|---|
| Question: is the headset connected? | `0C 02 03 01 00 02` |
| Answer | `0C 02 03 01 00 02 nn`, where `nn` is `02` for on and `00` for off |
| Sent by the dongle when the headset turns on or off | `0D 02 03 00 0C nn`, where `nn` is `01` for on and `00` for off |
| Question: when does the headset turn itself off? | `0C 02 03 01 00 4B` |
| Answer | `0C 02 03 01 00 4B hh ll`: the delay in seconds, high byte first |
| Set when the headset turns itself off | `0C 02 03 00 00 4A hh ll`: the delay in seconds; `7A C0` is what HyperX's own app sends for "never" |

The app reacts to the dongle's own messages and also asks every 5 seconds as a backup. The dongle answers the on/off question itself; the power-off questions go over the air to the headset, which answers in anything from 35 ms to just over 2 seconds. The only thing the app ever changes on the headset is the power-off timer, and only once you have chosen a setting. It makes no network connections.

"Never" sends the same value HyperX's own app does, and the headset stores it as sent. That value is also what 8 hours 44 minutes would be in seconds. Whether the headset treats it as truly never, or switches off after that long, hasn't been tested.

## Credits

These commands were worked out by the people behind [HyperHeadset](https://github.com/LennardKittner/HyperHeadset) and [HeadsetControl](https://github.com/Sapd/HeadsetControl). Both do much more than this app, such as battery level and equaliser settings.

This project is not affiliated with or endorsed by HyperX or HP.

## Licence

[GPL-3.0](LICENSE)
