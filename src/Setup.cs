// First-start setup: installs everything ClevoFanControl needs on a freshly installed Windows.
//
//   1. Clevo's Acpi Bridge drivers (fan control), from Microsoft's update servers
//   2. The PawnIO driver (CPU clock and voltage), from its official GitHub release
//   3. The boot service, and the tray's logon task
//
// Anything already installed is skipped. Every download has a fixed address and SHA-256, and is
// refused if the file differs. Files are kept in Program Files while they are used, so a program
// without admin rights can't swap them.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace ClevoFanControl
{
    static class Setup
    {
        class Package { public string Name, File, Url, Sha256; }

        // Microsoft Update Catalog, search "CLV0001" and "CLV0002". Signed by Microsoft (WHCP).
        static readonly Package Bridge = new Package
        {
            Name = "Clevo Acpi Bridge driver (1 of 2)", File = "acpibridge.cab", // Insyde 1.0.0.9, ACPI\CLV0001
            Url = "https://catalog.s.download.windowsupdate.com/c/msdownload/update/driver/drvs/2025/11/eae649d7-74bd-48b7-8d1d-e7b0787aa180_bbed0cdb47bb4a4d9d32e9560006a56e873640bd.cab",
            Sha256 = "409764199a004a194e5d096b73dc54bf849c90db0ccee3b18febe59398bacdca",
        };
        static readonly Package Bridge1 = new Package
        {
            Name = "Clevo Acpi Bridge driver (2 of 2)", File = "acpibridge1.cab", // CLEVO 7.0.67.0, ACPI\CLV0002, has InsydeDCHU.dll
            Url = "https://catalog.s.download.windowsupdate.com/d/msdownload/update/driver/drvs/2026/04/ee63cfc9-dca9-4024-bb5c-103305483e65_6629d324a14a6dc933c4436bc65ed80eaa0bfd4c.cab",
            Sha256 = "d760bd0802ac5f90f7ba441d104421af4541c82b759341a9a8e2478112da8c04",
        };
        static readonly Package Pawn = new Package
        {
            Name = "PawnIO driver", File = "PawnIO_setup.exe", // 2.2.0
            Url = "https://github.com/namazso/PawnIO.Setup/releases/download/2.2.0/PawnIO_setup.exe",
            Sha256 = "1f519a22e47187f70a1379a48ca604981c4fcf694f4e65b734aaa74a9fba3032",
        };

        const int ExitOk = 0, ExitReboot = 3010, ExitNothingToDo = 259;

        // -------------------------------------------------------------- what is there, what is missing
        static string RegString(string key, string name)
        {
            try { using (var k = Registry.LocalMachine.OpenSubKey(key)) return k == null ? "" : (k.GetValue(name) as string) ?? ""; }
            catch { return ""; }
        }

        static bool RegKeyExists(string key)
        {
            try { using (var k = Registry.LocalMachine.OpenSubKey(key)) return k != null; } catch { return false; }
        }

        /// <summary>The NH58AF1 reports its board as "NH5xAx".</summary>
        public static bool IsSupportedLaptop
        {
            get { return RegString(@"HARDWARE\DESCRIPTION\System\BIOS", "BaseBoardProduct").Trim().Equals("NH5xAx", StringComparison.OrdinalIgnoreCase); }
        }

        /// <summary>Zen 2 "Matisse" (Ryzen 9 3900): family 23, model 113. PawnIO is no use to this app on another CPU.</summary>
        static bool IsMatisse
        {
            get { return RegString(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0", "Identifier").Contains("Family 23 Model 113 "); }
        }

        static bool BridgeMissing { get { return !RegKeyExists(@"SYSTEM\CurrentControlSet\Services\AcpiBridge"); } }
        static bool Bridge1Missing { get { return Dchu.FindDll() == null; } }
        public static bool DriverMissing { get { return BridgeMissing || Bridge1Missing; } }
        static bool PawnMissing { get { return IsMatisse && PawnModule.FindLib() == null; } }

        /// <summary>True if setup has something to install on this laptop.</summary>
        public static bool AnythingMissing
        {
            get { return IsSupportedLaptop && (DriverMissing || PawnMissing || !ServiceSetup.IsInstalled()); }
        }

        /// <summary>Ask on the first start, or whenever the fans can't be controlled without setup.</summary>
        public static bool ShouldOffer
        {
            get { return IsSupportedLaptop && (DriverMissing || (!ServiceSetup.IsInstalled() && !File.Exists(Paths.ConfigFile))); }
        }

        public static string Describe() { return Describe(DriverMissing, PawnMissing); }

        static string Describe(bool driver, bool pawn)
        {
            var items = new List<string>();
            if (driver) items.Add("Clevo's Acpi Bridge driver, to control the fans (from Microsoft)");
            if (pawn) items.Add("The PawnIO driver, to set the CPU clock and voltage (from its GitHub page)");
            items.Add("The boot service, to control the fans before you sign in");
            items.Add("The tray icon, started when you sign in");
            return "This installs:\n\n  •  " + string.Join("\n  •  ", items) +
                   (driver || pawn ? "\n\nYou need to be online. Windows will ask for permission once." : "\n\nWindows will ask for permission once.");
        }

        // -------------------------------------------------------------- normal (not elevated) side
        /// <summary>Runs setup with admin rights. Returns true if it finished and the installed copy has taken over.</summary>
        public static bool RunAndHandOver()
        {
            try
            {
                using (var p = Process.Start(new ProcessStartInfo(Application.ExecutablePath, "--setup") { UseShellExecute = true, Verb = "runas" }))
                {
                    p.WaitForExit();
                    if (p.ExitCode != 0) return false; // setup has already shown why
                }
            }
            catch (System.ComponentModel.Win32Exception) { return false; } // UAC prompt cancelled

            // Done here and not in the elevated part, so the logon task belongs to the person signed in.
            try { Startup.Enable(Paths.InstalledExe); }
            catch (Exception ex) { MessageBox.Show("Everything is installed, but the tray won't start with Windows:\n\n" + ex.Message, "ClevoFanControl", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
            if (Paths.Same(Application.ExecutablePath, Paths.InstalledExe)) return false; // already the installed copy: just carry on
            Process.Start(new ProcessStartInfo(Paths.InstalledExe, "--takeover") { UseShellExecute = false });
            return true;
        }

        // -------------------------------------------------------------- elevated side
        /// <summary>Installs whatever is missing. Needs admin. Returns a note for the user, or null.</summary>
        static string Install(Action<string> report)
        {
            if (!IsSupportedLaptop) throw new Exception("This isn't a Clevo NH58AF1 (NH5xAx board), so nothing was installed.");
            string note = null, dir = Path.Combine(Paths.InstallDir, "setup");
            try
            {
                Directory.CreateDirectory(dir);
                if (BridgeMissing) InstallDriver(Bridge, dir, report);
                if (Bridge1Missing) InstallDriver(Bridge1, dir, report);

                report("Checking the temperature sensors...");
                CheckSensors();

                if (PawnMissing)
                {
                    // Fan control works without PawnIO, so a problem here doesn't stop setup.
                    try
                    {
                        string exe = Fetch(Pawn, dir, report);
                        report("Installing the " + Pawn.Name + "...");
                        int code = Run(exe, "-install -silent");
                        if (code == ExitReboot) note = "Restart Windows once to finish installing PawnIO.";
                        else if (code != ExitOk) throw new Exception("its installer returned error " + code);
                    }
                    catch (Exception ex)
                    {
                        Log.Write("setup: PawnIO failed: " + ex);
                        note = "Fan control works, but PawnIO couldn't be installed, so the CPU clock and voltage menu is unavailable:\n" + ex.Message +
                               "\n\nTo try again, pick 'Install missing parts' in the tray menu.";
                    }
                }

                report("Installing the boot service...");
                ServiceSetup.Install(Application.ExecutablePath);
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
            Log.Write("setup finished" + (note == null ? "" : ": " + note));
            return note;
        }

        static void InstallDriver(Package p, string dir, Action<string> report)
        {
            string cab = Fetch(p, dir, report);
            report("Installing the " + p.Name + "...");
            string files = ExtractCab(cab);
            int code = Run(Path.Combine(Environment.SystemDirectory, "pnputil.exe"), "/add-driver \"" + Path.Combine(files, "*.inf") + "\" /install");
            if (code != ExitOk && code != ExitReboot && code != ExitNothingToDo)
                throw new Exception("Windows couldn't install the " + p.Name + " (pnputil error " + code + ").");
        }

        static string ExtractCab(string cab)
        {
            string files = Path.ChangeExtension(cab, null);
            Directory.CreateDirectory(files);
            int code = Run(Path.Combine(Environment.SystemDirectory, "expand.exe"), "\"" + cab + "\" -F:* \"" + files + "\"");
            if (code != 0 || Directory.GetFiles(files, "*.inf").Length == 0)
                throw new Exception("Could not unpack " + Path.GetFileName(cab) + " (error " + code + ").");
            return files;
        }

        static void CheckSensors()
        {
            // The driver can need a few seconds to start after it is installed.
            Exception last = null;
            for (int i = 0; i < 20; i++)
            {
                try
                {
                    Dchu.Init();
                    int t = Dchu.Read().CpuTemp;
                    if (t >= 15 && t <= 110) return;
                    last = new Exception("the CPU temperature reads " + t + " °C");
                }
                catch (Exception ex) { last = ex; }
                Thread.Sleep(1000);
            }
            throw new Exception("The Clevo driver is installed but isn't answering yet. Restart Windows and open ClevoFanControl again.\n\n(" + last.Message + ")");
        }

        /// <summary>Downloads a package and checks its SHA-256. Returns the path of the file.</summary>
        static string Fetch(Package p, string dir, Action<string> report)
        {
            string path = Path.Combine(dir, p.File);
            report("Downloading the " + p.Name + "...");
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
            for (int attempt = 1; ; attempt++)
            {
                try { using (var web = new WebClient()) web.DownloadFile(p.Url, path); break; }
                catch (WebException ex)
                {
                    if (attempt == 3) throw new Exception("Could not download the " + p.Name + ". Check your internet connection and try again.\n\n(" + ex.Message + ")");
                    Thread.Sleep(2000);
                }
            }
            string hash;
            using (var sha = SHA256.Create())
            using (var f = File.OpenRead(path)) hash = BitConverter.ToString(sha.ComputeHash(f)).Replace("-", "").ToLowerInvariant();
            if (hash != p.Sha256)
            {
                File.Delete(path);
                throw new Exception("The downloaded " + p.Name + " isn't the expected file, so it wasn't installed.");
            }
            return path;
        }

        static int Run(string exe, string args)
        {
            using (var p = Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true }))
            {
                if (!p.WaitForExit(180000)) throw new Exception(Path.GetFileName(exe) + " didn't finish within 3 minutes.");
                Log.Write("setup: " + Path.GetFileName(exe) + " " + args + " -> " + p.ExitCode);
                return p.ExitCode;
            }
        }

        /// <summary>Entry point of --setup: shows the progress window. Returns the process exit code.</summary>
        public static int RunElevated()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            using (var f = new SetupProgress(Install)) { f.ShowDialog(); return f.Succeeded ? 0 : 1; }
        }
    }

    /// <summary>Asks whether to run setup.</summary>
    class SetupDialog : Form
    {
        public SetupDialog(string text)
        {
            Text = "Set up ClevoFanControl";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            AutoScaleMode = AutoScaleMode.Font;
            Font = SystemFonts.MessageBoxFont;
            var label = new Label { Text = text, Left = 16, Top = 16, AutoSize = true, MaximumSize = new Size(480, 0) };
            Controls.Add(label);
            Size s = label.PreferredSize;
            int w = Math.Max(s.Width + 32, 320), top = label.Top + s.Height + 20;
            ClientSize = new Size(w, top + 42);
            var go = new Button { Text = "Set up", Left = w - 196, Top = top, Width = 86, Height = 28, DialogResult = DialogResult.OK };
            var no = new Button { Text = "Not now", Left = w - 102, Top = top, Width = 86, Height = 28, DialogResult = DialogResult.Cancel };
            Controls.AddRange(new Control[] { go, no });
            AcceptButton = go; CancelButton = no;
        }
    }

    /// <summary>Runs the installation on a background thread and shows the current step.</summary>
    class SetupProgress : Form
    {
        public bool Succeeded { get; private set; }
        bool busy = true;

        /// <summary>With the default texts this also reports success; otherwise it just closes.</summary>
        public SetupProgress(Func<Action<string>, string> work, string title = "Setting up ClevoFanControl", string failed = null)
        {
            Text = title;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false; ControlBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            AutoScaleMode = AutoScaleMode.Font;
            Font = SystemFonts.MessageBoxFont;
            ClientSize = new Size(400, 84);
            var step = new Label { Text = "Starting...", Left = 16, Top = 16, Width = 368, Height = 20 };
            Controls.Add(step);
            Controls.Add(new ProgressBar { Left = 16, Top = 44, Width = 368, Height = 18, Style = ProgressBarStyle.Marquee });
            FormClosing += (s, e) => { if (busy) e.Cancel = true; };
            Shown += delegate
            {
                new Thread(() =>
                {
                    string note = null; Exception error = null;
                    try { note = work(t => BeginInvoke((Action)(() => step.Text = t))); }
                    catch (Exception ex) { error = ex; Log.Write((failed ?? "setup failed") + ": " + ex); }
                    BeginInvoke((Action)(() =>
                    {
                        busy = false;
                        Succeeded = error == null;
                        if (error != null) MessageBox.Show(this, (failed ?? "Setup didn't finish") + ":\n\n" + error.Message, "ClevoFanControl", MessageBoxButtons.OK, MessageBoxIcon.Error);
                        else if (failed == null) MessageBox.Show(this, note ?? "Everything is installed. The temperature is in the tray, next to the clock.", "ClevoFanControl",
                                             MessageBoxButtons.OK, note == null ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
                        Close();
                    }));
                }) { IsBackground = true }.Start();
            };
        }
    }
}
