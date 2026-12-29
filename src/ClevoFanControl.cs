// ClevoFanControl - temperature-based fan curve for Clevo NH5xAx (NH58AF1) laptops.
//
// It talks to the fans only through Clevo's own signed ACPI driver (AcpiBridge.sys)
// via InsydeDCHU.dll, the same path Clevo Control Center uses. It installs and loads
// no kernel driver of its own (no WinRing0 / inpoutx64 / EC port I/O).
//
// Two ways to run:
//   * Boot service ("ClevoFanControl", runs as LocalService): controls the fans from early boot,
//     before the sign-in screen. Installed to C:\Program Files\ClevoFanControl by --install-service.
//   * Tray app and window (MainWindow.cs): show temperatures and change the settings. If the service is
//     running they only display; if it isn't, the tray controls the fans itself.
//
// DCHU / ACPI _DSM commands (UUID 93f224e4-fbdc-4bbf-add6-db71bdc0afad):
//   0x63  get CPU fan info : byte0 = duty 0-255, byte2 = CPU temp C
//   0x64  get GPU fan info : byte0 = duty 0-255, byte2 = GPU temp C
//   0x68  set fan duty     : fan1 | fan2 << 8 | fan3 << 16 (0-255 each)
//   0x69  set auto         : 0xF = all fans back to firmware control
//
// Build: powershell -ExecutionPolicy Bypass -File build.ps1   (C# 5, .NET Framework 4.x)

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using Diag = System.Diagnostics;

[assembly: System.Reflection.AssemblyTitle("ClevoFanControl")]
[assembly: System.Reflection.AssemblyProduct("ClevoFanControl")]
[assembly: System.Reflection.AssemblyVersion("1.2.0.0")]

namespace ClevoFanControl
{
    // ------------------------------------------------------------------ hardware
    static class Dchu
    {
        const int CMD_CPU_FAN_INFO = 0x63;
        const int CMD_GPU_FAN_INFO = 0x64;
        const int CMD_SET_DUTY = 0x68;
        const int CMD_SET_AUTO = 0x69;
        const uint AUTO_ALL_FANS = 0xF;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr LoadLibraryW(string path);
        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
        static extern IntPtr GetProcAddress(IntPtr module, string name);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate int GetIntFn(int cmd, IntPtr outBuf);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate int SetFn(int cmd, byte[] data, int len);

        static GetIntFn getInt;
        static SetFn setData;
        static IntPtr buf;
        static readonly object gate = new object();
        public static string LoadedFrom { get; private set; }
        public static bool Ready { get { return setData != null; } }

        public static void Init()
        {
            if (Ready) return;
            string dll = FindDll();
            if (dll == null)
                throw new Exception("Clevo's Acpi Bridge driver isn't installed (InsydeDCHU.dll not found). Open the app again and choose 'Set up', or run Windows Update.");
            IntPtr h = LoadLibraryW(dll);
            if (h == IntPtr.Zero)
                throw new Exception("Could not load " + dll + " (error " + Marshal.GetLastWin32Error() + ")");
            IntPtr g = GetProcAddress(h, "GetDCHU_Data_Integer");
            IntPtr s = GetProcAddress(h, "SetDCHU_Data");
            if (g == IntPtr.Zero || s == IntPtr.Zero)
                throw new Exception(dll + " does not export the expected DCHU functions.");
            getInt = (GetIntFn)Marshal.GetDelegateForFunctionPointer(g, typeof(GetIntFn));
            buf = Marshal.AllocHGlobal(1024);
            LoadedFrom = dll;
            setData = (SetFn)Marshal.GetDelegateForFunctionPointer(s, typeof(SetFn));
        }

        public static string FindDll()
        {
            var candidates = new List<string>();
            try
            {
                string store = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"DriverStore\FileRepository");
                foreach (var d in Directory.GetDirectories(store, "acpibridge*.inf_amd64_*")
                                           .OrderByDescending(Directory.GetLastWriteTimeUtc))
                    candidates.Add(Path.Combine(d, "InsydeDCHU.dll"));
            }
            catch { }
            candidates.Add(@"C:\Program Files (x86)\ControlCenter\DCHU\InsydeDCHU.dll");
            return candidates.FirstOrDefault(File.Exists);
        }

        static uint Get(int cmd)
        {
            lock (gate)
            {
                Marshal.WriteInt64(buf, 0);
                getInt(cmd, buf);
                return (uint)Marshal.ReadInt32(buf);
            }
        }

        static void Set(int cmd, uint arg)
        {
            lock (gate) { setData(cmd, BitConverter.GetBytes(arg), 4); }
        }

        public static Reading Read()
        {
            uint c = Get(CMD_CPU_FAN_INFO), g = Get(CMD_GPU_FAN_INFO);
            return new Reading
            {
                CpuTemp = (int)((c >> 16) & 0xFF),
                GpuTemp = (int)((g >> 16) & 0xFF),
                CpuDuty = (int)(c & 0xFF),
                GpuDuty = (int)(g & 0xFF),
            };
        }

        /// <summary>Fan duty in raw units (0-255).</summary>
        public static void SetDutyRaw(uint a, uint b)
        {
            uint c = Math.Max(a, b); // possible third fan follows the faster one
            Set(CMD_SET_DUTY, a | (b << 8) | (c << 16));
        }

        public static void SetAuto()
        {
            if (!Ready) return;
            try { Set(CMD_SET_AUTO, AUTO_ALL_FANS); } catch { }
        }

        public static uint PctToRaw(int pct) { return (uint)Math.Round(Math.Max(0, Math.Min(100, pct)) * 255 / 100.0); }
        public static int RawToPct(int raw) { return (int)Math.Round(raw * 100 / 255.0); }
    }

    struct Reading { public int CpuTemp, GpuTemp, CpuDuty, GpuDuty; }

    // ------------------------------------------------------------------ paths / logging
    static class Paths
    {
        public static string DataDir { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ClevoFanControl"); } }
        public static string InstallDir { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "ClevoFanControl"); } }
        public static string InstalledExe { get { return Path.Combine(InstallDir, "ClevoFanControl.exe"); } }
        public static string LogFile { get { return Path.Combine(DataDir, "service.log"); } }

        /// <summary>Shared settings in ProgramData once the service is installed, else next to the exe.</summary>
        public static string ConfigFile
        {
            get
            {
                string shared = Path.Combine(DataDir, "fancurve.ini");
                if (File.Exists(shared)) return shared;
                return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "fancurve.ini");
            }
        }

        public static bool Same(string a, string b)
        {
            try { return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase); }
            catch { return false; }
        }
    }

    static class Log
    {
        public static void Write(string msg)
        {
            try
            {
                Directory.CreateDirectory(Paths.DataDir);
                var fi = new FileInfo(Paths.LogFile);
                if (fi.Exists && fi.Length > 512 * 1024) fi.Delete();
                File.AppendAllText(Paths.LogFile, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff ", CultureInfo.InvariantCulture) + msg + "\r\n");
            }
            catch { }
        }
    }

    // ------------------------------------------------------------------ config
    enum Mode { Curve, Auto, Half, Max }

    class Config
    {
        public Mode Mode = Mode.Curve;
        public int IntervalMs = 1000;
        public const int MinEmergency = 60, MaxEmergency = 105;
        public int CpuEmergencyTemp = 92, GpuEmergencyTemp = 92; // at/above this, that fan goes to 100%
        public int Hysteresis = 3;         // C a temp must fall before the curve steps down
        public int RampDownPerSecond = 4;  // max % the fan may slow per second (ramps up instantly)
        public int MinValidTemp = 15, MaxValidTemp = 110; // outside -> treated as sensor error -> 100%
        public List<KeyValuePair<int, int>> CpuCurve = ParseCurve("45:25,50:30,55:35,60:42,63:47,65:52,67:60,69:70,71:79,73:86,75:91,77:95,80:100");
        public List<KeyValuePair<int, int>> GpuCurve = ParseCurve("45:25,50:30,55:35,60:42,63:47,65:52,67:60,69:70,71:79,73:86,75:91,77:95,80:100");

        public static List<KeyValuePair<int, int>> ParseCurve(string s)
        {
            var pts = new List<KeyValuePair<int, int>>();
            foreach (var part in s.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var tp = part.Split(':');
                if (tp.Length != 2) throw new FormatException("Bad curve point '" + part + "' (expected temp:percent)");
                int t = int.Parse(tp[0].Trim(), CultureInfo.InvariantCulture);
                int p = int.Parse(tp[1].Trim().TrimEnd('%'), CultureInfo.InvariantCulture);
                if (p < 0 || p > 100) throw new FormatException("Fan percent must be 0-100 in '" + part + "'");
                pts.Add(new KeyValuePair<int, int>(t, p));
            }
            if (pts.Count < 2) throw new FormatException("A curve needs at least two points.");
            return pts.OrderBy(p => p.Key).ToList();
        }

        public static Config Load()
        {
            var c = new Config();
            string path = Paths.ConfigFile;
            if (!File.Exists(path)) { try { c.SaveTo(path); } catch { } return c; }
            foreach (var raw in File.ReadAllLines(path))
            {
                string line = raw.Split('#', ';')[0].Trim();
                int eq = line.IndexOf('=');
                if (eq < 0) continue;
                string k = line.Substring(0, eq).Trim().ToLowerInvariant(), v = line.Substring(eq + 1).Trim();
                switch (k)
                {
                    case "mode": c.Mode = (Mode)Enum.Parse(typeof(Mode), v, true); break;
                    case "interval_ms": c.IntervalMs = Clamp(int.Parse(v), 250, 10000); break;
                    case "emergency_temp": c.CpuEmergencyTemp = c.GpuEmergencyTemp = Clamp(int.Parse(v), MinEmergency, MaxEmergency); break; // before 1.2.0: one for both
                    case "cpu_emergency_temp": c.CpuEmergencyTemp = Clamp(int.Parse(v), MinEmergency, MaxEmergency); break;
                    case "gpu_emergency_temp": c.GpuEmergencyTemp = Clamp(int.Parse(v), MinEmergency, MaxEmergency); break;
                    case "hysteresis": c.Hysteresis = Clamp(int.Parse(v), 0, 15); break;
                    case "rampdown_per_second": c.RampDownPerSecond = Clamp(int.Parse(v), 1, 100); break;
                    case "cpu_curve": c.CpuCurve = ParseCurve(v); break;
                    case "gpu_curve": c.GpuCurve = ParseCurve(v); break;
                }
            }
            return c;
        }

        public void Save() { SaveTo(Paths.ConfigFile); }

        public void SaveTo(string path)
        {
            File.WriteAllText(path,
"# ClevoFanControl settings. Edit and save; changes apply within a second.\r\n" +
"# mode: curve (this app's fan curve) | auto (Clevo firmware) | half (50%) | max (100%)\r\n" +
"mode = " + Mode.ToString().ToLowerInvariant() + "\r\n" +
"interval_ms = " + IntervalMs + "\r\n" +
"# At or above this temperature (C) that fan goes to 100%, whatever the curve says.\r\n" +
"cpu_emergency_temp = " + CpuEmergencyTemp + "\r\n" +
"gpu_emergency_temp = " + GpuEmergencyTemp + "\r\n" +
"# Degrees a temperature must drop before the fan is allowed to slow down.\r\n" +
"hysteresis = " + Hysteresis + "\r\n" +
"# Maximum fan % the fan may slow per second. Speeding up is always immediate.\r\n" +
"rampdown_per_second = " + RampDownPerSecond + "\r\n" +
"# Curves: temperature_C:fan_percent pairs, linearly interpolated.\r\n" +
"# Below the first point the first % is used; above the last point the last % is used.\r\n" +
"cpu_curve = " + CurveToString(CpuCurve) + "\r\n" +
"gpu_curve = " + CurveToString(GpuCurve) + "\r\n");
        }

        static string CurveToString(List<KeyValuePair<int, int>> c) { return string.Join(", ", c.Select(p => p.Key + ":" + p.Value)); }
        static int Clamp(int v, int lo, int hi) { return Math.Max(lo, Math.Min(hi, v)); }
    }

    // ------------------------------------------------------------------ control logic
    class FanChannel
    {
        double current = -1;   // % currently commanded
        int curveTemp = -1;    // temperature the curve is currently evaluated at (hysteresis)

        public static int Interpolate(List<KeyValuePair<int, int>> pts, int t)
        {
            if (t <= pts[0].Key) return pts[0].Value;
            for (int i = 1; i < pts.Count; i++)
            {
                if (t <= pts[i].Key)
                {
                    var a = pts[i - 1]; var b = pts[i];
                    return (int)Math.Round(a.Value + (b.Value - a.Value) * (double)(t - a.Key) / (b.Key - a.Key));
                }
            }
            return pts[pts.Count - 1].Value;
        }

        public int Next(int temp, List<KeyValuePair<int, int>> curve, int emergencyTemp, Config cfg, double dtSeconds)
        {
            if (temp < cfg.MinValidTemp || temp > cfg.MaxValidTemp || temp >= emergencyTemp)
            {
                current = 100; curveTemp = temp; return 100;
            }
            // Hysteresis: follow rising temps immediately, falling temps only after they drop by N degrees.
            if (curveTemp < 0 || temp > curveTemp || temp <= curveTemp - cfg.Hysteresis) curveTemp = temp;
            int target = Interpolate(curve, curveTemp);
            if (current < 0 || target >= current) current = target;
            else current = Math.Max(target, current - cfg.RampDownPerSecond * dtSeconds);
            return (int)Math.Round(current);
        }

        public void Reset() { current = -1; curveTemp = -1; }
    }

    /// <summary>
    /// The fan loop shared by the service and the tray. Call Tick every GuardMs: the curve is
    /// evaluated every cfg.IntervalMs, and in between the fans are read back and our duty is
    /// re-applied immediately if anything else (Clevo Fan Speed Setting, Fn keys, firmware) changed it.
    /// </summary>
    class FanController
    {
        public const int GuardMs = 250;
        const int GuardTolerance = 2; // raw units (0-255)

        public Config Cfg;
        public Reading Last;
        public int Overrides;
        public DateTime LastOverride = DateTime.MinValue;
        public bool ClevoAppRunning;
        public string ConfigError;

        static readonly List<KeyValuePair<int, int>> HalfSpeed = Config.ParseCurve("0:50,100:50"); // a flat curve, so the safety temperature still applies

        readonly FanChannel cpu = new FanChannel(), gpu = new FanChannel();
        DateTime lastEval = DateTime.MinValue, lastProcCheck = DateTime.MinValue, lastCfgCheck = DateTime.MinValue, cfgStamp;
        bool firmwareAutoApplied, haveSent;
        uint sentCpuRaw, sentGpuRaw;

        public FanController(Config c) { Cfg = c; cfgStamp = Stamp(); }

        static DateTime Stamp() { try { return File.GetLastWriteTimeUtc(Paths.ConfigFile); } catch { return DateTime.MinValue; } }

        /// <summary>Re-reads the settings file if it changed. Returns true when new settings were applied.</summary>
        public bool ReloadIfChanged(DateTime now)
        {
            if ((now - lastCfgCheck).TotalMilliseconds < 1000) return false;
            lastCfgCheck = now;
            DateTime s = Stamp();
            if (s == cfgStamp) return false;
            cfgStamp = s;
            try { Cfg = Config.Load(); ConfigError = null; Reset(); return true; }
            catch (IOException) { cfgStamp = DateTime.MinValue; return false; } // still being written: try again in a second
            catch (Exception ex) { ConfigError = ex.Message; return false; }
        }

        public void MarkConfigSaved() { cfgStamp = Stamp(); }

        public void Reset()
        {
            cpu.Reset(); gpu.Reset();
            lastEval = DateTime.MinValue;
            haveSent = false;
            firmwareAutoApplied = false;
            Overrides = 0;
        }

        public void ReleaseToFirmware()
        {
            Dchu.SetAuto();
            firmwareAutoApplied = true;
            haveSent = false;
        }

        public void ReadOnly() { Last = Dchu.Read(); }

        public void Tick(DateTime now)
        {
            Last = Dchu.Read();
            bool evalDue = (now - lastEval).TotalMilliseconds >= Cfg.IntervalMs - GuardMs / 2;
            if (Cfg.Mode == Mode.Auto)
            {
                haveSent = false;
                if (!firmwareAutoApplied) { Dchu.SetAuto(); firmwareAutoApplied = true; }
            }
            else if (evalDue)
            {
                double dt = lastEval == DateTime.MinValue ? 1 : Math.Max(0.05, Math.Min(5, (now - lastEval).TotalSeconds));
                lastEval = now;
                firmwareAutoApplied = false;
                int c = Cfg.Mode == Mode.Max ? 100 : cpu.Next(Last.CpuTemp, Cfg.Mode == Mode.Half ? HalfSpeed : Cfg.CpuCurve, Cfg.CpuEmergencyTemp, Cfg, dt);
                int g = Cfg.Mode == Mode.Max ? 100 : gpu.Next(Last.GpuTemp, Cfg.Mode == Mode.Half ? HalfSpeed : Cfg.GpuCurve, Cfg.GpuEmergencyTemp, Cfg, dt);
                sentCpuRaw = Dchu.PctToRaw(c); sentGpuRaw = Dchu.PctToRaw(g);
                Dchu.SetDutyRaw(sentCpuRaw, sentGpuRaw); // re-sent every evaluation, so missed changes are corrected too
                haveSent = true;
            }
            else if (haveSent &&
                     (Math.Abs(Last.CpuDuty - (int)sentCpuRaw) > GuardTolerance ||
                      Math.Abs(Last.GpuDuty - (int)sentGpuRaw) > GuardTolerance))
            {
                Dchu.SetDutyRaw(sentCpuRaw, sentGpuRaw); // something else changed the fans: take them back now
                Overrides++;
                LastOverride = now;
                Last.CpuDuty = (int)sentCpuRaw; Last.GpuDuty = (int)sentGpuRaw;
            }

            if ((now - lastProcCheck).TotalMilliseconds >= 1000)
            {
                lastProcCheck = now;
                try { ClevoAppRunning = Diag.Process.GetProcessesByName("FanSpeedSetting").Length > 0; } catch { }
            }
        }
    }

    // ------------------------------------------------------------------ boot service
    class FanService : ServiceBase
    {
        public const string Name = "ClevoFanControl";

        Thread worker;
        readonly ManualResetEvent stopping = new ManualResetEvent(false);
        volatile bool paused, resetRequested;
        readonly CpuServiceLoop cpu = new CpuServiceLoop();

        public FanService()
        {
            ServiceName = Name;
            CanStop = true;
            CanShutdown = true;
            CanHandlePowerEvent = true;
            AutoLog = false;
        }

        protected override void OnStart(string[] args)
        {
            Log.Write("service started (" + (DateTime.Now - Diag.Process.GetCurrentProcess().StartTime).TotalMilliseconds.ToString("0") + " ms after process start, " +
                      (Environment.TickCount / 1000.0).ToString("0.0", CultureInfo.InvariantCulture) + " s after boot)");
            worker = new Thread(Run) { IsBackground = true, Priority = ThreadPriority.AboveNormal, Name = "fan loop" };
            worker.Start();
            cpu.Start(stopping);
        }

        void Run()
        {
            string lastErr = null;
            while (!Dchu.Ready)
            {
                try { Dchu.Init(); }
                catch (Exception ex)
                {
                    if (ex.Message != lastErr) { Log.Write("waiting for Clevo driver: " + ex.Message); lastErr = ex.Message; }
                    if (stopping.WaitOne(500)) return;
                }
            }

            Config cfg;
            try { cfg = Config.Load(); }
            catch (Exception ex) { Log.Write("settings error, using defaults: " + ex.Message); cfg = new Config(); }
            var ctl = new FanController(cfg);
            bool first = true;

            do
            {
                if (paused) continue;
                if (resetRequested) { resetRequested = false; ctl.Reset(); }
                DateTime now = DateTime.UtcNow;
                if (ctl.ReloadIfChanged(now)) Log.Write("settings reloaded, mode = " + ctl.Cfg.Mode);
                else if (ctl.ConfigError != null) { Log.Write("settings error (keeping previous): " + ctl.ConfigError); ctl.ConfigError = null; }
                try
                {
                    ctl.Tick(now);
                    if (first)
                    {
                        first = false;
                        Log.Write(string.Format("controlling fans {0:0.0} s after boot: mode={1}, CPU {2}C fan {3}%, GPU {4}C fan {5}%",
                            Environment.TickCount / 1000.0, ctl.Cfg.Mode, ctl.Last.CpuTemp, Dchu.RawToPct(ctl.Last.CpuDuty), ctl.Last.GpuTemp, Dchu.RawToPct(ctl.Last.GpuDuty)));
                    }
                }
                catch (Exception ex)
                {
                    Log.Write("fan loop error, fans back to firmware auto: " + ex.Message);
                    ctl.ReleaseToFirmware();
                }
            } while (!stopping.WaitOne(FanController.GuardMs));
        }

        protected override void OnStop()
        {
            cpu.OnStop(); // service stopped by hand: CPU back to AMD stock
            StopFans();
        }

        protected override void OnShutdown()
        {
            cpu.OnShutdown(); // clean shutdown: the CPU setting gets no blame; the reboot resets it anyway
            StopFans();
        }

        void StopFans()
        {
            stopping.Set();
            if (worker != null) worker.Join(3000);
            Dchu.SetAuto();
            Log.Write("service stopped, fans back to firmware auto");
        }

        protected override bool OnPowerEvent(PowerBroadcastStatus status)
        {
            if (status == PowerBroadcastStatus.Suspend) { paused = true; Dchu.SetAuto(); cpu.OnSuspend(); }
            else if (status == PowerBroadcastStatus.ResumeSuspend || status == PowerBroadcastStatus.ResumeAutomatic)
            {
                resetRequested = true; paused = false;
                cpu.OnResume(); // the SMU loses manual settings in sleep: re-apply
            }
            return true;
        }
    }

    static class ServiceSetup
    {
        static int Run(string exe, string args, out string output)
        {
            var psi = new Diag.ProcessStartInfo(exe, args)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            using (var p = Diag.Process.Start(psi))
            {
                output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
                p.WaitForExit();
                return p.ExitCode;
            }
        }

        static void Sc(string args)
        {
            string o;
            if (Run("sc.exe", args, out o) != 0) throw new Exception("sc " + args + "\n" + o.Trim());
        }

        public static bool IsInstalled()
        {
            try { return ServiceController.GetServices().Any(s => s.ServiceName == FanService.Name); } catch { return false; }
        }

        public static bool IsRunning()
        {
            try { using (var sc = new ServiceController(FanService.Name)) return sc.Status == ServiceControllerStatus.Running; }
            catch { return false; }
        }

        static void StopAndWait()
        {
            try
            {
                using (var sc = new ServiceController(FanService.Name))
                {
                    if (sc.Status != ServiceControllerStatus.Stopped)
                    {
                        if (sc.Status != ServiceControllerStatus.StopPending) sc.Stop();
                        sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(15));
                    }
                }
            }
            catch (InvalidOperationException) { } // not installed
        }

        /// <summary>Needs admin. Copies the exe to Program Files and (re)installs the boot service.</summary>
        public static void Install(string sourceExe)
        {
            bool existed = IsInstalled();
            if (existed) StopAndWait();

            // Program files: only admins can change the binary the service runs.
            Directory.CreateDirectory(Paths.InstallDir);
            string dest = Paths.InstalledExe;
            if (!Paths.Same(sourceExe, dest))
            {
                try { File.Copy(sourceExe, dest, true); }
                catch (IOException)
                {
                    // the installed copy is running (tray): move it aside, then copy
                    string old = dest + ".old";
                    try { File.Delete(old); } catch { }
                    File.Move(dest, old);
                    File.Copy(sourceExe, dest, true);
                }
            }

            // ProgramData: settings + log, editable by you (Users) and the service (LocalService).
            Directory.CreateDirectory(Paths.DataDir);
            var di = new DirectoryInfo(Paths.DataDir);
            var sec = di.GetAccessControl();
            foreach (var sid in new[] { new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), new SecurityIdentifier(WellKnownSidType.LocalServiceSid, null) })
                sec.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.Modify,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            di.SetAccessControl(sec);
            string sharedCfg = Path.Combine(Paths.DataDir, "fancurve.ini");
            if (!File.Exists(sharedCfg))
            {
                string localCfg = Path.Combine(Path.GetDirectoryName(sourceExe), "fancurve.ini");
                if (File.Exists(localCfg)) File.Copy(localCfg, sharedCfg);
                else new Config().SaveTo(sharedCfg);
            }

            // Pre-compile to native code so the service doesn't spend ~1 s JIT-compiling during boot.
            try
            {
                string ngen = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"Microsoft.NET\Framework64\v4.0.30319\ngen.exe");
                string o;
                if (File.Exists(ngen) && Run(ngen, "install \"" + dest + "\" /nologo", out o) != 0) Log.Write("ngen failed (service still works, just starts slower): " + o.Trim());
            }
            catch (Exception ex) { Log.Write("ngen failed: " + ex.Message); }

            // group "Event Log": start in one of the first service groups instead of after all grouped services.
            string bin = "\"\\\"" + dest + "\\\" --service\"";
            // LocalSystem: the PawnIO driver (CPU clock/voltage) only accepts SYSTEM and Administrators.
            // The binary lives in Program Files, so only admins can change what runs as SYSTEM.
            string common = " binPath= " + bin + " start= auto group= \"Event Log\" obj= LocalSystem";
            if (existed) Sc("config " + FanService.Name + common);
            else Sc("create " + FanService.Name + common + " DisplayName= \"ClevoFanControl\"");
            Sc("description " + FanService.Name + " \"Runs the ClevoFanControl fan curve and CPU clock/voltage settings from boot. Fans return to Clevo firmware auto and the CPU to AMD stock when it stops.\"");
            Sc("failure " + FanService.Name + " reset= 86400 actions= restart/2000/restart/5000/restart/10000");

            using (var sc = new ServiceController(FanService.Name))
            {
                sc.Start();
                sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(15));
            }
            Log.Write("service installed from " + sourceExe);
        }

        /// <summary>Needs admin. Stops and removes the boot service (files are left in place).</summary>
        public static void Uninstall()
        {
            if (!IsInstalled()) return;
            StopAndWait();
            Sc("delete " + FanService.Name);
            Log.Write("service removed");
        }
    }

    // ------------------------------------------------------------------ tray UI
    class TrayApp : ApplicationContext
    {
        /// <summary>True while this tray process (not the service) is driving the fans.</summary>
        public static volatile bool LocalControl;

        FanController ctl;
        CpuTray cpuTray;
        readonly NotifyIcon tray = new NotifyIcon();
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        ToolStripMenuItem miCurve, miAuto, miHalf, miMax, miStartup, miStatus, miService, miServiceAction, miSetup;
        DateTime lastTrayUpdate = DateTime.MinValue, lastSvcCheck = DateTime.MinValue;
        bool suspended, serviceRunning, serviceInstalled, startsWithWindows;
        MainWindow window;
        CpuWindow cpuWindow;
        SettingsWindow settingsWindow;
        int maxCpu, maxGpu;
        readonly UpdateChecker updates = new UpdateChecker();
        IntPtr iconHandle = IntPtr.Zero;

        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string RunName = "ClevoFanControl";

        [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);

        public TrayApp(bool openWindow)
        {
            ctl = new FanController(LoadConfigOrDefault());
            MigrateRunKey();
            startsWithWindows = Startup.Refresh(Application.ExecutablePath);

            var menu = new ContextMenuStrip();
            var miOpen = new ToolStripMenuItem("Open window", null, delegate { OpenWindow(); });
            miOpen.Font = new Font(miOpen.Font, FontStyle.Bold); // what a click on the icon does
            menu.Items.Add(miOpen);
            menu.Items.Add(new ToolStripSeparator());
            miStatus = new ToolStripMenuItem("...") { Enabled = false };
            miService = new ToolStripMenuItem("...") { Enabled = false };
            menu.Items.Add(miStatus);
            menu.Items.Add(miService);
            menu.Items.Add(new ToolStripSeparator());
            miCurve = new ToolStripMenuItem("Custom curve", null, delegate { SetMode(Mode.Curve); });
            miAuto = new ToolStripMenuItem("Clevo default", null, delegate { SetMode(Mode.Auto); });
            miHalf = new ToolStripMenuItem("50% speed", null, delegate { SetMode(Mode.Half); });
            miMax = new ToolStripMenuItem("Maximum", null, delegate { SetMode(Mode.Max); });
            menu.Items.AddRange(new ToolStripItem[] { miCurve, miAuto, miHalf, miMax, new ToolStripSeparator() });
            cpuTray = new CpuTray(() => ctl.Last.CpuTemp,
                msg => tray.ShowBalloonTip(6000, "ClevoFanControl", msg, ToolTipIcon.Warning));
            menu.Items.Add(cpuTray.Build());
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Edit settings file...", null, delegate { EditSettings(); });
            menu.Items.Add("Reload settings", null, delegate { ReloadSettings(); });
            miStartup = new ToolStripMenuItem("Start with Windows", null, delegate { ToggleStartup(); });
            menu.Items.Add(miStartup);
            miServiceAction = new ToolStripMenuItem("...", null, delegate { ToggleService(); });
            menu.Items.Add(miServiceAction);
            miSetup = new ToolStripMenuItem("Install missing parts (admin)...", null, delegate { RunSetup(); });
            menu.Items.Add(miSetup);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Exit", null, delegate { ExitThread(); });

            tray.ContextMenuStrip = menu;
            tray.Visible = true;
            tray.MouseClick += (o, e) => { if (e.Button == MouseButtons.Left) OpenWindow(); };

            SystemEvents.PowerModeChanged += OnPower;
            SystemEvents.SessionEnding += delegate { if (LocalControl) Dchu.SetAuto(); };

            CheckService(true);
            UpdateMenu();
            timer.Tick += delegate
            {
                if (Program.ExitSignal.WaitOne(0)) { ExitThread(); return; }
                if (Program.ShowSignal.WaitOne(0)) OpenWindow();
                Tick();
            };
            timer.Interval = FanController.GuardMs;
            timer.Start();
            Tick();
            if (openWindow) OpenWindow();
        }

        void OpenWindow()
        {
            if (window == null)
            {
                window = new MainWindow(new WindowActions
                {
                    Change = ChangeConfig,
                    ToggleStartup = ToggleStartup,
                    OpenCpu = OpenCpuWindow,
                    OpenSettings = OpenSettingsWindow,
                    Update = InstallUpdate,
                    Exit = ExitThread,
                });
                window.VisibleChanged += delegate
                {
                    if (window.Visible) return;
                    if (cpuWindow != null) cpuWindow.Hide();
                    if (settingsWindow != null) settingsWindow.Hide();
                };
            }
            UpdateMenu();
            UpdateWindow();
            window.Open();
        }

        void OpenCpuWindow()
        {
            if (cpuWindow == null)
            {
                cpuWindow = new CpuWindow(cpuTray.Actions());
                cpuTray.Refreshed += delegate { if (cpuWindow.Visible) cpuWindow.ShowView(cpuTray.View); };
            }
            cpuWindow.ShowView(cpuTray.View);
            cpuWindow.Open(window);
        }

        void OpenSettingsWindow()
        {
            if (settingsWindow == null)
                settingsWindow = new SettingsWindow(new SettingsActions { ToggleService = ToggleService, RunSetup = RunSetup, EditFile = EditSettings, Reload = ReloadSettings, CheckUpdate = updates.Check, Update = InstallUpdate });
            ShowUpdateState();
            UpdateMenu();
            settingsWindow.Open(window);
        }

        void ShowUpdateState()
        {
            if (window != null) window.ShowUpdate(updates.Available);
            if (settingsWindow != null) settingsWindow.ShowUpdate(updates.Text, updates.Available != null);
        }

        void InstallUpdate()
        {
            if (updates.Available == null) return;
            if (MessageBox.Show("Update to version " + updates.Available + "?\n\n" +
                    (serviceInstalled ? "Windows will ask for permission. Until the new version is running, the fans go back to Clevo's own control and the CPU to AMD stock."
                                      : "The app restarts. Until then, the fans go back to Clevo's own control."),
                    "ClevoFanControl", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;

            string exe = serviceInstalled ? Paths.InstalledExe : Application.ExecutablePath;
            if (serviceInstalled)
            {
                try
                {
                    if (LocalControl) ctl.ReleaseToFirmware(); // this thread waits, so don't leave the fans on a fixed speed
                    using (var p = Diag.Process.Start(new Diag.ProcessStartInfo(Application.ExecutablePath, "--update") { UseShellExecute = true, Verb = "runas" }))
                    {
                        p.WaitForExit();
                        if (p.ExitCode != 0) { CheckService(true); ctl.Reset(); return; } // it has already shown why
                    }
                }
                catch (System.ComponentModel.Win32Exception) { ctl.Reset(); return; } // UAC prompt cancelled
                try { if (startsWithWindows) Startup.Enable(exe); } catch { }
            }
            else
            {
                using (var f = new SetupProgress(report => Updater.UpdatePortable(exe, report), "Updating ClevoFanControl", "The update didn't finish"))
                {
                    f.ShowDialog();
                    if (!f.Succeeded) return;
                }
            }
            if (LocalControl) { Dchu.SetAuto(); LocalControl = false; }
            Diag.Process.Start(new Diag.ProcessStartInfo(exe, "--takeover") { UseShellExecute = false });
            ExitThread();
        }

        void EditSettings() { try { Diag.Process.Start("notepad.exe", "\"" + Paths.ConfigFile + "\""); } catch { } }

        void ReloadSettings()
        {
            ctl.Cfg = LoadConfigOrDefault();
            ctl.ConfigError = null;
            ctl.Reset(); ctl.MarkConfigSaved(); UpdateMenu(); Tick();
        }

        void UpdateWindow()
        {
            if (window == null) return;
            window.ShowReading(ctl.Last, maxCpu, maxGpu);
            if (ctl.ConfigError != null) window.ShowStatus("Settings file error, still using the previous settings: " + ctl.ConfigError, true);
            else window.ShowStatus(serviceRunning ? "The boot service controls the fans. They keep running on these settings when you close this window."
                                 : "The tray controls the fans. They keep running on these settings when you close this window, but not after Exit.", false);
        }

        Config LoadConfigOrDefault()
        {
            try { return Config.Load(); }
            catch (Exception ex)
            {
                MessageBox.Show("fancurve.ini has an error, using defaults until it is fixed:\n\n" + ex.Message, "ClevoFanControl", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return new Config();
            }
        }

        void SetMode(Mode m) { ChangeConfig(c => c.Mode = m); }

        void ChangeConfig(Action<Config> change)
        {
            change(ctl.Cfg);
            try { ctl.Cfg.Save(); ctl.MarkConfigSaved(); }
            catch (Exception ex) { MessageBox.Show("Could not save settings:\n\n" + ex.Message, "ClevoFanControl"); }
            ctl.Reset();
            UpdateMenu();
            Tick();
        }

        void UpdateMenu()
        {
            miCurve.Checked = ctl.Cfg.Mode == Mode.Curve;
            miAuto.Checked = ctl.Cfg.Mode == Mode.Auto;
            miHalf.Checked = ctl.Cfg.Mode == Mode.Half;
            miMax.Checked = ctl.Cfg.Mode == Mode.Max;
            miStartup.Checked = startsWithWindows;
            if (window != null) window.ShowConfig(ctl.Cfg, startsWithWindows);
            miService.Text = serviceRunning ? "Boot service: running (fans controlled from boot)"
                           : serviceInstalled ? "Boot service: installed but stopped (tray is controlling)"
                           : "Boot service: not installed (fans controlled only after sign-in)";
            miServiceAction.Text = serviceInstalled ? "Remove boot service (admin)..." : "Install boot service (admin)...";
            bool missing = Setup.AnythingMissing;
            miSetup.Visible = missing;
            if (settingsWindow != null) settingsWindow.ShowState(serviceRunning, serviceInstalled, missing, Paths.ConfigFile);
        }

        void CheckService(bool force)
        {
            DateTime now = DateTime.UtcNow;
            if (!force && (now - lastSvcCheck).TotalMilliseconds < 2000) return;
            lastSvcCheck = now;
            bool running = ServiceSetup.IsRunning(), installed = running || ServiceSetup.IsInstalled();
            if (running != serviceRunning || installed != serviceInstalled)
            {
                serviceRunning = running; serviceInstalled = installed;
                UpdateMenu();
            }
        }

        void Tick()
        {
            if (suspended) return;
            DateTime now = DateTime.UtcNow;
            try
            {
                CheckService(false);
                updates.Tick(now);
                ShowUpdateState();
                if (ctl.ReloadIfChanged(now)) UpdateMenu();
                if (serviceRunning)
                {
                    if (LocalControl) { LocalControl = false; ctl.Reset(); } // the service drives the fans; we only display
                    ctl.ReadOnly();
                }
                else
                {
                    LocalControl = true;
                    ctl.Tick(now);
                }
                maxCpu = Math.Max(maxCpu, ctl.Last.CpuTemp); maxGpu = Math.Max(maxGpu, ctl.Last.GpuTemp);
                if (window != null && window.Visible) UpdateWindow();
                if ((now - lastTrayUpdate).TotalMilliseconds >= 1000)
                {
                    lastTrayUpdate = now;
                    UpdateTray();
                }
            }
            catch (Exception ex)
            {
                tray.Text = Trim63("ClevoFanControl error: " + ex.Message);
                if (window != null) window.ShowStatus("Error: " + ex.Message, true);
                if (LocalControl) ctl.ReleaseToFirmware(); // never leave the fans stuck on a fixed duty
            }
        }

        void UpdateTray()
        {
            var cfg = ctl.Cfg; var last = ctl.Last;
            string modeTxt = cfg.Mode == Mode.Curve ? "curve" : cfg.Mode == Mode.Auto ? "Clevo default" : cfg.Mode == Mode.Half ? "50%" : "max";
            string who = serviceRunning ? "service" : "tray";
            miStatus.Text = string.Format("CPU {0}°C  fan {1}%  |  GPU {2}°C  fan {3}%   [{4}, {5}]",
                last.CpuTemp, Dchu.RawToPct(last.CpuDuty), last.GpuTemp, Dchu.RawToPct(last.GpuDuty), modeTxt, who);
            if (LocalControl && cfg.Mode != Mode.Auto && ctl.ClevoAppRunning)
                miStatus.Text += "\nClevo Fan Speed Setting is open: overridden " + ctl.Overrides + "x";
            if (ctl.ConfigError != null) miStatus.Text += "\nSettings error: " + ctl.ConfigError;
            tray.Text = Trim63(string.Format("CPU {0}°C {1}% | GPU {2}°C {3}% ({4})",
                last.CpuTemp, Dchu.RawToPct(last.CpuDuty), last.GpuTemp, Dchu.RawToPct(last.GpuDuty), modeTxt));
            SetIcon(Math.Max(last.CpuTemp, last.GpuTemp));
            try { cpuTray.Refresh(); } catch { }
        }

        void SetIcon(int temp)
        {
            Color bg = temp >= 85 ? Color.FromArgb(200, 40, 40) : temp >= 70 ? Color.FromArgb(210, 130, 20) : Color.FromArgb(30, 140, 70);
            if (ctl.Cfg.Mode == Mode.Auto) bg = Color.FromArgb(80, 80, 90);
            using (var bmp = new Bitmap(32, 32))
            using (var gfx = Graphics.FromImage(bmp))
            using (var font = new Font("Segoe UI", temp >= 100 ? 13f : 17f, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var brush = new SolidBrush(bg))
            {
                gfx.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                gfx.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                gfx.FillEllipse(brush, 0, 0, 31, 31);
                var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                gfx.DrawString(temp.ToString(), font, Brushes.White, new RectangleF(0, 1, 32, 32), sf);
                IntPtr h = bmp.GetHicon();
                tray.Icon = Icon.FromHandle(h);
                if (iconHandle != IntPtr.Zero) DestroyIcon(iconHandle);
                iconHandle = h;
            }
        }

        void OnPower(object s, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Suspend) { suspended = true; if (LocalControl) ctl.ReleaseToFirmware(); }
            else if (e.Mode == PowerModes.Resume) { suspended = false; ctl.Reset(); Tick(); }
        }

        void ToggleStartup()
        {
            try { if (Startup.IsEnabled()) Startup.Disable(); else Startup.Enable(Application.ExecutablePath); }
            catch (Exception ex) { MessageBox.Show("Could not change startup:\n\n" + ex.Message, "ClevoFanControl", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
            startsWithWindows = Startup.IsEnabled();
            UpdateMenu();
        }

        bool RunElevated(string arg)
        {
            try
            {
                var p = Diag.Process.Start(new Diag.ProcessStartInfo(Application.ExecutablePath, arg) { UseShellExecute = true, Verb = "runas" });
                p.WaitForExit();
                if (p.ExitCode != 0) { MessageBox.Show("That didn't work. Details are in " + Paths.LogFile, "ClevoFanControl", MessageBoxButtons.OK, MessageBoxIcon.Warning); return false; }
                return true;
            }
            catch (System.ComponentModel.Win32Exception) { return false; } // UAC prompt cancelled
        }

        void RunSetup()
        {
            using (var dlg = new SetupDialog(Setup.Describe())) if (dlg.ShowDialog() != DialogResult.OK) return;
            if (LocalControl) ctl.ReleaseToFirmware(); // this thread waits for setup, so don't leave the fans on a fixed speed
            bool handedOver = Setup.RunAndHandOver();
            CheckService(true);
            if (handedOver) { LocalControl = false; ExitThread(); return; }
            ctl.Reset(); UpdateMenu();
        }

        void ToggleService()
        {
            if (serviceInstalled)
            {
                if (RunElevated("--uninstall-service")) { CheckService(true); ctl.Reset(); }
                return;
            }
            if (!RunElevated("--install-service")) return;
            CheckService(true);
            if (!Paths.Same(Application.ExecutablePath, Paths.InstalledExe))
            {
                // Point the tray's logon task at the installed copy and hand over to it.
                try { if (Startup.IsEnabled()) Startup.Enable(Paths.InstalledExe); } catch { }
                LocalControl = false;
                try { Diag.Process.Start(Paths.InstalledExe, "--takeover"); } catch { }
                ExitThread();
            }
        }

        static void MigrateRunKey()
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(RunKey, true))
                {
                    if (k == null || k.GetValue(RunName) == null) return;
                    Startup.Enable(Application.ExecutablePath);
                    k.DeleteValue(RunName);
                }
            }
            catch { }
        }

        static string Trim63(string s) { return s.Length > 63 ? s.Substring(0, 63) : s; }

        protected override void ExitThreadCore()
        {
            timer.Stop();
            if (LocalControl) Dchu.SetAuto();
            if (cpuWindow != null) cpuWindow.Dispose();
            if (settingsWindow != null) settingsWindow.Dispose();
            if (window != null) window.Dispose();
            tray.Visible = false;
            tray.Dispose();
            if (iconHandle != IntPtr.Zero) DestroyIcon(iconHandle);
            base.ExitThreadCore();
        }
    }

    // ------------------------------------------------------------------ tray autostart
    // A Task Scheduler logon task starts the tray the moment you sign in (the registry Run key
    // is started later and with a delay). Runs as you, no admin, no battery stop, no time limit.
    static class Startup
    {
        public const string TaskName = "ClevoFanControl";
        public const string TrayArg = "--tray"; // start in the tray, without opening the window

        static int Schtasks(string args, out string output)
        {
            var psi = new Diag.ProcessStartInfo("schtasks.exe", args)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            using (var p = Diag.Process.Start(psi))
            {
                output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
                p.WaitForExit();
                return p.ExitCode;
            }
        }

        public static bool IsEnabled()
        {
            string o;
            try { return Schtasks("/Query /TN \"" + TaskName + "\"", out o) == 0; } catch { return false; }
        }

        /// <summary>
        /// Tasks made before 1.2.0 start the app without --tray, which would open the window at every sign-in.
        /// Returns whether the task exists.
        /// </summary>
        public static bool Refresh(string exe)
        {
            string xml;
            try { if (Schtasks("/Query /TN \"" + TaskName + "\" /XML", out xml) != 0) return false; } catch { return false; }
            // Only this exe's own task: a second copy must not take over the installed one's.
            string cmd = "<Command>" + System.Security.SecurityElement.Escape(exe) + "</Command>";
            if (xml.IndexOf(cmd, StringComparison.OrdinalIgnoreCase) >= 0 && xml.IndexOf(TrayArg, StringComparison.Ordinal) < 0)
                try { Enable(exe); } catch { }
            return true;
        }

        public static void Enable(string exe)
        {
            string user = WindowsIdentity.GetCurrent().Name;
            Func<string, string> x = s => System.Security.SecurityElement.Escape(s);
            string xml =
"<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n" +
"<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\r\n" +
"  <RegistrationInfo><Description>Starts the ClevoFanControl tray as soon as you sign in.</Description></RegistrationInfo>\r\n" +
"  <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>" + x(user) + "</UserId></LogonTrigger></Triggers>\r\n" +
"  <Principals><Principal id=\"Author\"><UserId>" + x(user) + "</UserId><LogonType>InteractiveToken</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal></Principals>\r\n" +
"  <Settings>\r\n" +
"    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>\r\n" +
"    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>\r\n" +
"    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>\r\n" +
"    <AllowHardTerminate>true</AllowHardTerminate>\r\n" +
"    <StartWhenAvailable>true</StartWhenAvailable>\r\n" +
"    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>\r\n" +
"    <IdleSettings><StopOnIdleEnd>false</StopOnIdleEnd><RestartOnIdle>false</RestartOnIdle></IdleSettings>\r\n" +
"    <AllowStartOnDemand>true</AllowStartOnDemand>\r\n" +
"    <Enabled>true</Enabled>\r\n" +
"    <Hidden>false</Hidden>\r\n" +
"    <RunOnlyIfIdle>false</RunOnlyIfIdle>\r\n" +
"    <WakeToRun>false</WakeToRun>\r\n" +
"    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>\r\n" +
"    <Priority>4</Priority>\r\n" +
"  </Settings>\r\n" +
"  <Actions Context=\"Author\"><Exec><Command>" + x(exe) + "</Command><Arguments>" + TrayArg + "</Arguments><WorkingDirectory>" + x(Path.GetDirectoryName(exe)) + "</WorkingDirectory></Exec></Actions>\r\n" +
"</Task>\r\n";
            string tmp = Path.Combine(Path.GetTempPath(), "ClevoFanControl-task.xml");
            File.WriteAllText(tmp, xml, System.Text.Encoding.Unicode);
            try
            {
                string o;
                if (Schtasks("/Create /TN \"" + TaskName + "\" /XML \"" + tmp + "\" /F", out o) != 0)
                    throw new Exception(o.Trim());
            }
            finally { try { File.Delete(tmp); } catch { } }
        }

        public static void Disable()
        {
            string o;
            if (Schtasks("/Delete /TN \"" + TaskName + "\" /F", out o) != 0) throw new Exception(o.Trim());
        }
    }

    // ------------------------------------------------------------------ entry point
    static class Program
    {
        const string ShowSignalName = @"Local\ClevoFanControl.Show";
        public static EventWaitHandle ExitSignal, ShowSignal;

        [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(int pid);

        static int AdminAction(Action a, string what)
        {
            try { a(); return 0; }
            catch (Exception ex)
            {
                Log.Write(what + " failed: " + ex);
                try { MessageBox.Show(what + " failed:\n\n" + ex.Message, "ClevoFanControl", MessageBoxButtons.OK, MessageBoxIcon.Error); } catch { }
                return 1;
            }
        }

        [STAThread]
        static int Main(string[] args)
        {
            // Keep the boot path lean: the service never touches (or loads) Windows Forms.
            foreach (var a in args)
                if (a.Equals("--service", StringComparison.OrdinalIgnoreCase)) { RunService(); return 0; }
            return RunTool(args);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static void RunService() { ServiceBase.Run(new FanService()); }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static int RunTool(string[] args)
        {
            Func<string, bool> has = a => args.Any(x => x.Equals(a, StringComparison.OrdinalIgnoreCase));

            if (has("--install-service")) return AdminAction(delegate { ServiceSetup.Install(Application.ExecutablePath); }, "Installing the boot service");
            if (has("--setup")) return Setup.RunElevated(); // installs everything that's missing (needs admin)
            if (has("--update")) return Updater.RunElevated(); // downloads and installs the latest release (needs admin)
            if (has("--uninstall-service")) return AdminAction(ServiceSetup.Uninstall, "Removing the boot service");

            ExitSignal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\ClevoFanControl.Exit");
            if (has("--exit")) { ExitSignal.Set(); return 0; } // ask the running tray to quit
            if (has("--install-startup"))
            {
                try
                {
                    Startup.Enable(Application.ExecutablePath);
                    using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
                        if (k != null && k.GetValue("ClevoFanControl") != null) k.DeleteValue("ClevoFanControl");
                    return 0;
                }
                catch { return 1; }
            }

            // Stay responsive while a game is loading the CPU.
            try { Diag.Process.GetCurrentProcess().PriorityClass = Diag.ProcessPriorityClass.AboveNormal; } catch { }

            using (var mutex = new Mutex(false, @"Local\ClevoFanControl.SingleInstance"))
            {
                bool owned;
                try { owned = mutex.WaitOne(has("--takeover") ? 10000 : 0); }
                catch (AbandonedMutexException) { owned = true; }
                if (!owned)
                {
                    // Already running: have it open its window (versions before 1.2.0 don't have one).
                    EventWaitHandle show;
                    if (EventWaitHandle.TryOpenExisting(ShowSignalName, out show)) { AllowSetForegroundWindow(-1); show.Set(); show.Dispose(); }
                    else MessageBox.Show("ClevoFanControl is already running (check the tray).", "ClevoFanControl");
                    return 0;
                }
                ShowSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ShowSignalName);

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                AppDomain.CurrentDomain.UnhandledException += delegate { if (TrayApp.LocalControl) Dchu.SetAuto(); };
                Application.ThreadException += delegate(object s, ThreadExceptionEventArgs e) { if (TrayApp.LocalControl) Dchu.SetAuto(); MessageBox.Show(e.Exception.ToString(), "ClevoFanControl error"); };
                AppDomain.CurrentDomain.ProcessExit += delegate { if (TrayApp.LocalControl) Dchu.SetAuto(); };
                if (Setup.ShouldOffer)
                {
                    bool yes;
                    using (var dlg = new SetupDialog(Setup.Describe())) yes = dlg.ShowDialog() == DialogResult.OK;
                    if (yes && Setup.RunAndHandOver()) { try { mutex.ReleaseMutex(); } catch { } return 0; } // the installed copy takes over
                }
                try { Dchu.Init(); }
                catch (Exception ex) { MessageBox.Show(ex.Message, "ClevoFanControl", MessageBoxButtons.OK, MessageBoxIcon.Error); return 1; }
                Application.Run(new TrayApp(!has(Startup.TrayArg)));
                if (TrayApp.LocalControl) Dchu.SetAuto();
                try { mutex.ReleaseMutex(); } catch { }
            }
            return 0;
        }
    }
}
