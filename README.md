# Clevo NH58AF1 Fan Control

This is a small Windows tray app for the **Clevo NH58AF1** laptop (NH5xAx board). It reads the CPU and GPU temperatures and runs the fans on a curve you set yourself. If you have the Ryzen 9 3900, you can also give the CPU a fixed clock and voltage.

![The window, with the CPU and GPU temperatures, fan speeds, profiles and the fan curve](docs/window.png)

> **Only for the Clevo NH58AF1.** I've only tested it on that one laptop. Other Clevo models may use different fan commands, so don't assume it works there. This is an unofficial project, not connected to Clevo. Changing fan speeds, CPU clock or voltage is at your own risk.

## Why I made this

I've tested multiple Clevo fan controls, and most of them fail because the Vanguard anti-cheat makes you disable a driver that the fan control needs to read the temperature.

My app fixes that by using Clevo's own signed driver instead, the same one Clevo Control Center uses. It reads the temperatures and sets the fan speeds through that driver, so there's nothing you have to disable. On my laptop it runs with Vanguard on. [More on how it works](#how-it-works-with-vanguard).

## Requirements

- Clevo NH58AF1 with Windows 10 or 11 (64-bit)
- An internet connection the first time, if you don't have the drivers yet
- A Ryzen 9 3900, but only if you want to change the CPU clock and voltage

You don't need Clevo Control Center, because the app installs the drivers it needs.

## Install

1. Download **ClevoFanControl.exe** from the [latest release](https://github.com/ladishash/clevo-nh58af1-fan-control/releases/latest) and put it in a folder you'll keep.
2. Open it and click **Set up**. Windows asks for permission once.
3. When it's done, you'll see the temperature in the tray. The app now controls the fans from boot, and the tray starts when you sign in.

![The setup window, listing the two drivers, the boot service and the tray icon](docs/setup.png)

If you already have one of the drivers, setup skips it. It downloads the rest from the official sources and checks each file against a fixed SHA-256 before installing it:

| What | For | From |
|---|---|---|
| Clevo Acpi Bridge 1.0.0.9 and 7.0.67.0 | Fan control | Microsoft's update servers |
| [PawnIO](https://pawnio.eu) 2.2.0 | CPU clock and voltage | [PawnIO's GitHub releases](https://github.com/namazso/PawnIO.Setup/releases) |

If you clicked **Not now**, you can still run setup later with **Install missing parts (admin)...** in the tray menu.

The app isn't code-signed, so Windows may warn you about an unknown publisher. You can also [build it yourself](#build).

To uninstall it, pick **Remove boot service (admin)...**, turn off **Start with Windows**, exit the app and delete the folder. The service leaves its own copy and your settings in `C:\Program Files\ClevoFanControl` and `C:\ProgramData\ClevoFanControl`, so delete those too. PawnIO is listed separately in Windows' installed apps.

### After resetting Windows

Do the same three steps again. The fans start on the default curve and the CPU on AMD stock. If you want your own settings back, copy `fancurve.ini` and `cpu.ini` from `C:\ProgramData\ClevoFanControl` to somewhere safe before the reset, and put them back in that folder after setup.

## How it works with Vanguard

A lot of fan tools reach the embedded controller through generic port-I/O kernel drivers like `WinRing0x64.sys` and `inpoutx64.sys`. Those are known to be exploitable, so Vanguard blocks them.

This app goes through `InsydeDCHU.dll`, which talks to Clevo's own signed **Acpi Bridge** driver (the "Control Center Hotkey Service"). Clevo Control Center 3.0 does it the same way. From there the firmware handles the fans through its ACPI `_DSM` method (UUID `93f224e4-fbdc-4bbf-add6-db71bdc0afad`).

| Command | Meaning |
|---|---|
| `0x63` | CPU fan info: byte0 = duty (0-255), byte2 = CPU °C |
| `0x64` | GPU fan info: byte0 = duty (0-255), byte2 = GPU °C |
| `0x68` | Set duty: `fan1 \| fan2<<8 \| fan3<<16` |
| `0x69` | Back to firmware auto (`0xF` = all fans) |

You only need administrator rights for the setup, not to control the fans.

## Use

The tray icon shows whichever is hotter, the CPU or the GPU. It's green below 70 °C, orange from 70 °C and red from 85 °C. Click it to open the window, or open `ClevoFanControl.exe` again. Closing the window doesn't stop anything, because the app stays in the tray. **Exit** closes the tray icon too.

At the top you see the temperatures, the highest ones since the app started, and the fan speeds. Below that you pick a profile:

- **Custom curve:** the fans follow your own curve.
- **Clevo default:** Clevo's firmware controls the fans.
- **50% speed:** both fans stay at 50%, but still go to 100% at the safety temperature.
- **Maximum:** both fans at 100%.

### Fan curve

The CPU and GPU each have their own curve. Drag a point to move it, double-click to add one and right-click a point to remove it. You can also pick a point with the left and right arrow keys and change its speed with up and down. Changes apply within about a second of letting go.

A curve can't slow a fan down as it gets hotter, so if you drag a point past its neighbours, they move along. The thin black line shows the temperature right now. From the red line (the safety temperature) the fan always runs at 100%.

The settings are in `C:\ProgramData\ClevoFanControl\fancurve.ini`, or in the `fancurve.ini` next to the app if you never installed the service. You can edit that file by hand too, with **Settings > Open in Notepad**. A curve there is a list of `temperature:percent` points.

### Service and tray

**Settings** in the window shows whether the boot service and the drivers are installed. You can also right-click the tray icon for a menu with the same options.

The boot service (`ClevoFanControl` in Services) is what controls the fans early in boot, before you even get to the sign-in screen. While it's running, the tray only shows the temperatures and changes settings. If it isn't, the tray controls the fans itself. The service runs as LocalSystem from `C:\Program Files\ClevoFanControl`, which only admins can change, and you can add or remove it under **Settings**.

If you want to know what the service is doing, look in `C:\ProgramData\ClevoFanControl\service.log`. It even says how many seconds after boot it took over the fans.

**Start with Windows** makes a Task Scheduler logon task called `ClevoFanControl`, which starts the app in the tray as soon as you sign in.

### Updates

When there's a new release, the window shows **Update available** with an **Update** button. It downloads the release from this repo, checks it against the SHA-256 that GitHub lists, installs it and opens the new version. Your settings stay the same. Windows asks for permission if you use the boot service.

The app asks GitHub for the latest version shortly after it starts and then every 6 hours. It doesn't send anything about you or your laptop, and it never installs an update by itself. You can also check yourself under **Settings**.

Versions before 1.2.0 don't have the button. To update one of those, or to install a version you built yourself, open a terminal as administrator in the folder with the new exe and run:

```powershell
.\ClevoFanControl.exe --exit
.\ClevoFanControl.exe --install-service
```

Then open the app again. That updates the copy in Program Files.

## CPU clock and voltage

![The CPU clock and voltage window, with the running setting at the top](docs/cpu-window.png)

The **CPU clock & voltage** button opens a window where you can set one clock for all cores and a fixed core voltage on the Ryzen 9 3900 (Zen 2 "Matisse"). You can choose:

- **Stock (AMD default)**
- **Cool:** 3.1 GHz @ 1.000 V
- **Balanced:** 3.6 GHz @ 1.125 V
- **Custom:** type a clock and a voltage, then click **Apply custom**

Treat the presets as a starting point. Every chip is different, so stress-test a setting before you rely on it. Don't just copy the one in the picture either, because it's tuned for my laptop.

The boot service sends the CPU the same SMU mailbox commands that ZenStates uses (`EnableOcMode`, `SetOverclockFrequencyAllCores`, `SetOverclockCpuVid`, `DisableOcMode`). They go through the signed [PawnIO](https://pawnio.eu) driver and its RyzenSMU module, which is built into the exe (LGPL-2.1, from PawnIO.Modules 0.2.12). It doesn't use WinRing0 or inpoutx64. PawnIO only accepts SYSTEM and Administrators, so that's why the service runs as LocalSystem. The tray only writes what you asked for to `C:\ProgramData\ClevoFanControl\cpu.ini`.

### Limits and crash protection

You can go from 2000 to 4200 MHz and from 900 to 1300 mV, in steps of 6.25 mV. On any CPU other than Matisse, CPU control stays off.

Before the service changes anything, it writes "a custom setting is active" to disk. If Windows then crashes, freezes or gets forced off, the next boot marks that setting as failed. You can try it again by choosing it from the menu.

A setting only gets applied right away at boot once it has run for 10 minutes without problems or passed the 10-minute stress test (**Stress-test**). If it hasn't, it waits until 60 s after boot. While a setting waits, or after it crashed, the service runs the closest one that's proven: the lowest proven voltage at the same clock, or else the most recently proven setting at a lower clock. If you don't have a proven one yet, you get AMD stock.

On battery the CPU runs at AMD stock, unless you choose something else under **On battery** (3.0 GHz at most). Stopping the service puts the CPU back on stock. So does a restart, until the service applies your setting again.

The tray and the service use the same settings files. If a file is busy, that never changes your CPU setting or marks it failed. Only CPU (SMU) errors do.

### Temperature guard

A custom setting turns off AMD's own heat and power limits, so the service keeps an eye on the CPU temperature.

- If the CPU stays at or above `guard_trip_c` (92 °C) for 5 s, or hits 97 °C, the service switches to AMD stock and shows a tray notification. It does the same if it gets no temperature reading for 30 s.
- You get your setting back once the CPU has stayed at or below `guard_resume_c` (75 °C) for 60 s. If it trips again within 15 minutes, that wait doubles, up to 10 min.
- Nothing overrides a trip, not even choosing another setting.
- You can change both temperatures in `cpu.ini`. The trip point can be 60–95 °C, and the release point has to be at least 5 °C lower.

Heat never marks a setting as failed. If a stress test stops because the guard tripped or the CPU reached 95 °C, you get "too hot", which doesn't tell you if the setting is stable. A setting only fails the test on calculation errors and WHEA hardware errors.

### Measurements

These are from my laptop, with SMU firmware 46.54.0. The core voltage is SVI2 plane1, and the SoC rail (plane0) is fixed at about 1.09 V. 3.1 GHz @ 1.150 V and 3.5 GHz @ 1.200 V both applied correctly. Going back to stock restored 0.99 V idle. A fixed clock also overrides the 99% cap of the Windows power plan.

## Running alongside Clevo Control Center

You can keep Clevo Control Center installed, but ClevoFanControl stays in charge of the fans. It reads the fan speeds back every 250 ms, and if something else changed them, it sets its own again right away. That goes for Clevo's Fan Speed Setting app, the Fn-key fan toggles and the firmware. In testing, a forced change lasted about 0.1–0.3 s.

If Clevo's Fan Speed Setting app is open, the tray menu shows how many times it got overridden. If you'd rather let Clevo's app or the firmware control the fans, pick **Clevo default** or exit ClevoFanControl.

## Safety behavior

- With **Custom curve** and **50% speed**, a fan goes to 100% at or above its safety temperature (92 °C by default), or if its sensor reading looks invalid.
- The fans speed up immediately. They slow down gradually, and only once the temperature has dropped by `hysteresis` degrees.
- They go back to **firmware auto** when you exit the app, when Windows sleeps or shuts down, when a read fails and when the app crashes.
- If you force-kill the app (for example with "End task"), the fans stay at the last speed it set. Start it again and pick **Clevo default**, or reboot. To stop it cleanly, run `ClevoFanControl.exe --exit`.

## Build

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
```

It uses the C# compiler that ships with Windows (.NET Framework 4.x), so you don't need an SDK.

## License

[MIT](LICENSE), except for the two PawnIO modules in `vendor/pawnio-modules-0.2.12`. Those come from [namazso/PawnIO.Modules](https://github.com/namazso/PawnIO.Modules) 0.2.12 and are under [LGPL-2.1](vendor/pawnio-modules-0.2.12/COPYING).
