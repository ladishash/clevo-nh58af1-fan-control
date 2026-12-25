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

This app controls the fans through `InsydeDCHU.dll`, which talks to Clevo's own signed **Acpi Bridge** driver (the "Control Center Hotkey Service"). Clevo Control Center 3.0 uses the same interface. The firmware then handles the fans through its ACPI `_DSM` method (UUID `93f224e4-fbdc-4bbf-add6-db71bdc0afad`).

| Command | Meaning |
|---|---|
| `0x63` | CPU fan info: byte0 = duty (0-255), byte2 = CPU °C |
| `0x64` | GPU fan info: byte0 = duty (0-255), byte2 = GPU °C |
| `0x68` | Set duty: `fan1 \| fan2<<8 \| fan3<<16` |
| `0x69` | Back to firmware auto (`0xF` = all fans) |

You don't need administrator rights to control the fans, only for the setup.

## Use

The tray icon shows the hottest temperature. It's green below 70 °C, orange from 70 °C and red from 85 °C. Right-click it to switch between **Custom fan curve**, **Clevo firmware auto** and **Max (100%)**.

The boot service (`ClevoFanControl` in Services) controls the fans from early in boot, before the sign-in screen. It runs as LocalSystem from `C:\Program Files\ClevoFanControl`, which only admins can change. You can install or remove it with **Install/Remove boot service (admin)...** in the tray menu. While the service is running, the tray only displays and changes settings. Without it, the tray controls the fans itself.

Settings are in `C:\ProgramData\ClevoFanControl\fancurve.ini`, or in `fancurve.ini` next to the app if the service was never installed. Open them with **Edit settings...** in the tray menu. Each curve point is a `temperature:percent` pair, and the app interpolates between points. Changes apply within a second.

The service keeps a log in `C:\ProgramData\ClevoFanControl\service.log`. It includes how many seconds after boot the service started controlling the fans.

**Start tray with Windows** creates a Task Scheduler logon task named `ClevoFanControl` that starts the tray as soon as you sign in.

After rebuilding, run **Install boot service** again to update the copy in Program Files.

## CPU clock and voltage

![The CPU clock and voltage menu, with the running setting at the top](docs/cpu-menu.png)

The tray's **CPU clock & voltage** submenu sets a fixed all-core clock and core voltage on the Ryzen 9 3900 (Zen 2 "Matisse"). You can choose:

- **Stock (AMD default)**
- **Cool:** 3.1 GHz @ 1.000 V
- **Balanced:** 3.6 GHz @ 1.125 V
- **Custom...**

The presets are starting points. Every chip is different, so stress-test any setting before relying on it, including the one in the picture, which is tuned for one particular laptop.

![The custom dialog, with fields for the clock in MHz and the voltage in mV](docs/custom-cpu.png)

The boot service sends the same SMU mailbox commands ZenStates uses (`EnableOcMode`, `SetOverclockFrequencyAllCores`, `SetOverclockCpuVid`, `DisableOcMode`). It sends them through the signed [PawnIO](https://pawnio.eu) driver and its RyzenSMU module, which is embedded in the exe (LGPL-2.1, from PawnIO.Modules 0.2.12). WinRing0 and inpoutx64 are not used. The service runs as LocalSystem because PawnIO only accepts SYSTEM and Administrators. The tray only writes requests to `C:\ProgramData\ClevoFanControl\cpu.ini`.

### Limits and crash protection

You can set 2000–4200 MHz and 900–1300 mV, in 6.25 mV steps. CPU control stays off on any CPU other than Matisse.

Before changing anything, the service saves "a custom setting is active" to disk. If Windows crashes, freezes or is forced off while a custom setting is active, the next boot marks that setting as failed. To retry it, choose it again from the menu.

A setting is applied right away at boot only after it has run 10 minutes without problems or passed the 10-minute stress test (**Stress-test current setting**). An untested setting waits 60 s after boot. While a setting waits, or after it crashed, the service runs your closest proven setting: the lowest proven voltage at the same clock, or else your most recently proven setting at a lower clock. If nothing has been proven yet, it uses AMD stock.

On battery, the CPU runs at AMD stock unless you choose another setting in the **On battery** submenu (3.0 GHz at most). Stopping the service puts the CPU back on stock, and so does a restart, until the service applies a setting again.

The tray and the service share settings files. A busy file never changes the CPU setting or marks a setting failed; only CPU (SMU) errors do.

### Temperature guard

A custom setting switches off AMD's own heat and power limits, so the service watches the CPU temperature.

- At or above `guard_trip_c` (92 °C) for 5 s, or 97 °C at once, it switches to AMD stock and shows a tray notification. The same happens if no temperature reading arrives for 30 s.
- Your setting comes back once the CPU has stayed at or below `guard_resume_c` (75 °C) for 60 s. Each trip within 15 minutes doubles that wait, up to 10 min.
- Nothing overrides a trip, including choosing a setting in the menu.
- You can change both temperatures in `cpu.ini`. The trip point can be 60–95 °C, and the release point must be at least 5 °C lower.

Heat never marks a setting failed. If a stress test stops because the guard tripped, or at 95 °C, the result is "too hot", which is inconclusive. Only calculation errors and WHEA hardware errors make a setting fail the test.

### Measurements

My laptop has SMU firmware 46.54.0. The core voltage is SVI2 plane1, and the SoC rail (plane0) is fixed at about 1.09 V. 3.1 GHz @ 1.150 V and 3.5 GHz @ 1.200 V both applied correctly, and stock restored 0.99 V idle. A fixed clock also overrides the Windows power plan's 99% cap.

## Running alongside Clevo Control Center

ClevoFanControl stays in charge of the fans. It reads the fan speeds back every 250 ms, and if Clevo's Fan Speed Setting app, an Fn-key fan toggle or the firmware has changed them, it sets its own speeds again right away. In testing, a forced change lasted about 0.1–0.3 s before ClevoFanControl set it back.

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
