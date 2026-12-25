# Clevo NH58AF1 Fan Control

A small Windows tray app for the **Clevo NH58AF1** laptop (NH5xAx board). It reads the CPU and GPU temperatures and sets the fan speeds from a fan curve you control. It can also set a fixed CPU clock and voltage on the Ryzen 9 3900.

![The tray menu, showing the CPU and GPU temperatures, fan speeds and fan modes](docs/tray-menu.png)

> **Only for the Clevo NH58AF1.** It has been tested on that one laptop. Other Clevo models may use different fan commands, so don't assume it works there. This is an unofficial project, not connected to Clevo. Changing fan speeds, CPU clock or voltage is at your own risk.

## Why I made this

I've tested multiple Clevo fan controls, and most of them fail because the Vanguard anti-cheat makes you disable a driver that the fan control needs to read the temperature.

My app fixes that by using Clevo's own signed driver instead, the same one Clevo Control Center uses. It reads the temperatures and sets the fan speeds through that driver, so there's nothing you have to disable. On my laptop it runs with Vanguard on. [More on how it works](#how-it-works-with-vanguard).

## Requirements

- Clevo NH58AF1 with Windows 10 or 11 (64-bit)
- An internet connection the first time, if the drivers aren't installed yet
- Only for the CPU clock and voltage part: a Ryzen 9 3900

You don't need Clevo Control Center. The app installs the drivers it needs.

## Install

1. Download **ClevoFanControl.exe** from the [latest release](https://github.com/ladishash/clevo-nh58af1-fan-control/releases/latest) and put it in a folder you'll keep.
2. Open it and click **Set up**. Windows asks for permission once.
3. When it's done, the temperature appears in the tray. The fans are now controlled from boot, and the tray starts when you sign in.

![The setup window, listing the two drivers, the boot service and the tray icon](docs/setup.png)

Setup skips anything you already have. The files come from the official sources, and each one is checked against a fixed SHA-256 before it's installed:

| What | For | From |
|---|---|---|
| Clevo Acpi Bridge 1.0.0.9 and 7.0.67.0 | Fan control | Microsoft's update servers |
| [PawnIO](https://pawnio.eu) 2.2.0 | CPU clock and voltage | [PawnIO's GitHub releases](https://github.com/namazso/PawnIO.Setup/releases) |

If you choose **Not now**, you can run it later with **Install missing parts (admin)...** in the tray menu.

Windows may warn about an unknown publisher, because the app isn't code-signed. You can also [build it yourself](#build).

To uninstall, pick **Remove boot service (admin)...**, turn off **Start tray with Windows**, exit the tray and delete the folder. The service's own copy and settings stay behind in `C:\Program Files\ClevoFanControl` and `C:\ProgramData\ClevoFanControl`, so delete those too. PawnIO has its own entry in Windows' installed apps.

### After resetting Windows

Do the same three steps. The fans start on the default curve and the CPU on AMD stock. To keep your own settings, back up `fancurve.ini` and `cpu.ini` from `C:\ProgramData\ClevoFanControl` before the reset, and copy them back into that folder after setup.

## How it works with Vanguard

Many fan tools reach the embedded controller through generic port-I/O kernel drivers, such as `WinRing0x64.sys` and `inpoutx64.sys`. Vanguard blocks those drivers because they are known to be exploitable.

The fan control does not use a driver like that. It calls `InsydeDCHU.dll`, which talks to Clevo's own signed **Acpi Bridge** driver (the "Control Center Hotkey Service"). Clevo Control Center 3.0 uses this same interface. The firmware then handles the fans through its ACPI `_DSM` method (UUID `93f224e4-fbdc-4bbf-add6-db71bdc0afad`).

| Command | Meaning |
|---|---|
| `0x63` | CPU fan info: byte0 = duty (0-255), byte2 = CPU °C |
| `0x64` | GPU fan info: byte0 = duty (0-255), byte2 = GPU °C |
| `0x68` | Set duty: `fan1 \| fan2<<8 \| fan3<<16` |
| `0x69` | Back to firmware auto (`0xF` = all fans) |

Controlling the fans needs no administrator rights. Admin is only needed once, to install the boot service.

## Use

ClevoFanControl has two parts:

- **Boot service** (`ClevoFanControl` in Services). It controls the fans from early in boot, before the sign-in screen. It runs as LocalSystem from `C:\Program Files\ClevoFanControl`, which only admins can change. Install or remove it with **Install/Remove boot service (admin)...** in the tray menu.
- **Tray icon**. It shows the hottest temperature: green below 70 °C, orange from 70 °C, red from 85 °C. You also use it to switch between **Custom fan curve**, **Clevo firmware auto** and **Max (100%)**. While the service is running, the tray only displays and changes settings. If the service isn't running, the tray controls the fans itself.

Settings are in `C:\ProgramData\ClevoFanControl\fancurve.ini`, or in `fancurve.ini` next to the app if the service was never installed. Open them with **Edit settings...** in the tray menu. Each curve point is a `temperature:percent` pair, and the app interpolates between points. Changes apply within a second.

The service logs to `C:\ProgramData\ClevoFanControl\service.log`, including how many seconds after boot it started controlling the fans.

**Start tray with Windows** creates a Task Scheduler logon task named `ClevoFanControl` that starts the tray as soon as you sign in.

After rebuilding, run **Install boot service** again to update the copy in Program Files.

## CPU clock and voltage

![The CPU clock and voltage menu, with the running setting at the top](docs/cpu-menu.png)

The tray's **CPU clock & voltage** submenu sets a fixed all-core clock and core voltage on the Ryzen 9 3900 (Zen 2 "Matisse"). You can choose:

- **Stock (AMD default)**
- **Cool:** 3.1 GHz @ 1.000 V
- **Balanced:** 3.6 GHz @ 1.125 V
- **Custom...**

The presets are starting points. Every chip is different, so stress-test any setting before relying on it. That includes the one in the picture, which is tuned for one particular laptop.

![The custom dialog, with fields for the clock in MHz and the voltage in mV](docs/custom-cpu.png)

How it works: the boot service sends the same SMU mailbox commands ZenStates uses (`EnableOcMode`, `SetOverclockFrequencyAllCores`, `SetOverclockCpuVid`, `DisableOcMode`). It sends them through the signed [PawnIO](https://pawnio.eu) driver and its RyzenSMU module, which is embedded in the exe (LGPL-2.1, from PawnIO.Modules 0.2.12). WinRing0 and inpoutx64 are not used. The service runs as LocalSystem because PawnIO only accepts SYSTEM and Administrators. The tray only writes requests to `C:\ProgramData\ClevoFanControl\cpu.ini`.

Safety:

- **Hard limits:** 2000–4200 MHz and 900–1300 mV (6.25 mV steps). The service refuses to run on any CPU other than Matisse.
- **Crash protection:** the service saves "a custom setting is active" to disk before changing anything. If Windows crashes, freezes or is forced off while a custom setting is active, the next boot marks that setting as failed and stays on stock. To retry it, choose it again from the menu.
- **Boot apply:** a setting is applied at boot only after it has run 10 minutes without problems or passed the 10-minute stress test (**Stress-test current setting**). An untested setting waits 60 s after boot.
- **Fallback:** while a setting waits, or after it crashed, the service runs your closest proven setting instead of AMD stock. That is the lowest proven voltage at the same clock, or else your most recently proven setting at a lower clock. It uses stock only if nothing has been proven yet.
- **Temperature guard:** a custom setting switches off AMD's own heat and power limits, so the service watches the CPU temperature.
  - **Trip:** at or above `guard_trip_c` (92 °C) for 5 s, or 97 °C at once, it switches to AMD stock and shows a tray notification. The same happens if no temperature reading arrives for 30 s.
  - **Release:** your setting comes back once the CPU has stayed at or below `guard_resume_c` (75 °C) for 60 s.
  - **Repeat trips:** each trip within 15 minutes doubles that wait, up to 10 min.
  - **Nothing overrides a trip,** including choosing a setting in the menu.
  - **Heat is not instability:** a trip never marks a setting failed.
  - **Limits:** settings are in `cpu.ini`. The trip point can be 60–95 °C, and the release point must be at least 5 °C lower.
- **Stress test and heat:** if the test stops because the guard tripped, or at 95 °C, the result is "too hot". That is inconclusive, so the setting is not marked failed. Only calculation errors and WHEA hardware errors fail a setting.
- **Shared files:** the tray and the service share settings files. A busy file never changes the CPU setting or marks a setting failed; only CPU (SMU) errors do.
- **On battery:** AMD stock, unless you choose another setting in the **On battery** submenu (3.0 GHz at most).
- **Stopping the service** puts the CPU back on stock. A restart always resets the CPU to stock until the service applies a setting again.

Measured on this laptop: SMU firmware 46.54.0. The core voltage is SVI2 plane1, and the SoC rail (plane0) is fixed at about 1.09 V. 3.1 GHz @ 1.150 V and 3.5 GHz @ 1.200 V both applied correctly, and stock restored 0.99 V idle. A fixed clock also overrides the Windows power plan's 99% cap.

## Running alongside Clevo Control Center

ClevoFanControl stays in charge of the fans. It reads the fan speeds back every 250 ms. If something else changes them, it sets its own speeds again right away. That includes Clevo's Fan Speed Setting app, Fn-key fan toggles and the firmware. In testing, a forced change lasted about 0.1–0.3 s before ClevoFanControl set it back.

When Clevo's Fan Speed Setting app is open, the tray menu shows how many times ClevoFanControl has overridden it. To let Clevo's app (or the firmware) control the fans instead, pick **Clevo firmware auto** in the tray menu or exit ClevoFanControl.

## Safety behavior

- At or above `emergency_temp` (default 92 °C), both fans run at 100%. The same happens if a sensor reading looks invalid.
- Fans speed up immediately. They slow down gradually, and only after the temperature has dropped by `hysteresis` degrees.
- The fans go back to **firmware auto** when you exit, when Windows sleeps or shuts down, when a read fails, and when the app crashes.
- Run `ClevoFanControl.exe --exit` to stop a running instance cleanly.
- If the process is force-killed (for example "End task"), the fans stay at the last speed it set. Start the app again and pick **Clevo firmware auto**, or reboot.

## Build

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
```

The build uses the C# compiler that ships with Windows (.NET Framework 4.x), so no SDK is needed.

## License

[MIT](LICENSE), except the two PawnIO modules in `vendor/pawnio-modules-0.2.12`. Those come from [namazso/PawnIO.Modules](https://github.com/namazso/PawnIO.Modules) 0.2.12, under [LGPL-2.1](vendor/pawnio-modules-0.2.12/COPYING).
