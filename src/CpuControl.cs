// CPU clock + voltage control for the Ryzen 9 3900 (Zen 2 "Matisse") in the Clevo NH58AF1.
//
// Talks to the CPU's SMU (System Management Unit) through the signed PawnIO driver and its
// RyzenSMU module (embedded in this exe), using the same mailbox commands as ZenStates-Core:
//   RSMU 0x5A / MP1 0x24  EnableOcMode           (arg 0)
//   RSMU 0x5B / MP1 0x25  DisableOcMode          (arg 0)  -> back to AMD stock behaviour
//   RSMU 0x5C / MP1 0x26  SetOverclockFrequencyAllCores (MHz)
//   RSMU 0x61 / MP1 0x28  SetOverclockCpuVid     (SVI2 VID: V = 1.55 - 0.00625 * vid)
//
// Safety design:
//   * hard limits: 2000-4200 MHz, 900-1300 mV; battery setting max 3000 MHz;
//     refuses to run on anything but Matisse
//   * the boot service owns the hardware; the tray only writes requests to cpu.ini
//   * "clean" flag written to disk BEFORE a custom setting is applied, cleared on a clean
//     shutdown; if Windows crashed / was forced off while a custom setting was active,
//     that setting is marked failed and is not used again until you choose it again
//   * a setting is applied at boot right away only after it survived 10 min of use or a stress
//     test; untested settings wait 60 s after boot (time to escape a crash loop)
//   * separate plugged-in and battery settings; each setting's stable/failed record is kept

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace ClevoFanControl
{
    // ------------------------------------------------------------------ PawnIO driver access
    class PawnException : Exception
    {
        public readonly int Hr;
        public PawnException(string msg, int hr) : base(msg) { Hr = hr; }
    }

    sealed class PawnModule : IDisposable
    {
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int OpenFn(out IntPtr handle);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int LoadFn(IntPtr handle, byte[] blob, UIntPtr size);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        delegate int ExecFn(IntPtr handle, [MarshalAs(UnmanagedType.LPStr)] string name, ulong[] input, UIntPtr inSize,
                            [Out] ulong[] output, UIntPtr outSize, out UIntPtr returnSize);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int CloseFn(IntPtr handle);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr LoadLibraryW(string path);
        [DllImport("kernel32.dll", CharSet = CharSet.Ansi)] static extern IntPtr GetProcAddress(IntPtr module, string name);

        static OpenFn open; static LoadFn load; static ExecFn exec; static CloseFn close;
        static readonly object initGate = new object();
        public static string LibPath { get; private set; }

        public static string FindLib()
        {
            var c = new List<string>();
            try
            {
                using (var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PawnIO"))
                {
                    var loc = k == null ? null : k.GetValue("InstallLocation") as string;
                    if (!string.IsNullOrEmpty(loc)) c.Add(Path.Combine(loc, "PawnIOLib.dll"));
                }
            }
            catch { }
            c.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"PawnIO\PawnIOLib.dll"));
            return c.FirstOrDefault(File.Exists);
        }

        static void InitLib()
        {
            lock (initGate)
            {
                if (exec != null) return;
                string p = FindLib();
                if (p == null) throw new Exception("PawnIO is not installed (PawnIOLib.dll not found).");
                IntPtr h = LoadLibraryW(p);
                if (h == IntPtr.Zero) throw new Exception("Could not load " + p + " (error " + Marshal.GetLastWin32Error() + ")");
                open = Get<OpenFn>(h, "pawnio_open");
                load = Get<LoadFn>(h, "pawnio_load");
                close = Get<CloseFn>(h, "pawnio_close");
                exec = Get<ExecFn>(h, "pawnio_execute");
                LibPath = p;
            }
        }

        static T Get<T>(IntPtr module, string name) where T : class
        {
            IntPtr f = GetProcAddress(module, name);
            if (f == IntPtr.Zero) throw new Exception("PawnIOLib.dll has no export " + name);
            return (T)(object)Marshal.GetDelegateForFunctionPointer(f, typeof(T));
        }

        IntPtr handle;

        public PawnModule(string resourceName)
        {
            InitLib();
            byte[] blob;
            using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName))
            {
                if (s == null) throw new Exception("Embedded PawnIO module missing: " + resourceName);
                blob = new byte[s.Length];
                int read = 0;
                while (read < blob.Length) { int n = s.Read(blob, read, blob.Length - read); if (n <= 0) break; read += n; }
            }
            Check(open(out handle), "pawnio_open (needs administrator / SYSTEM)");
            int hr = load(handle, blob, (UIntPtr)blob.Length);
            if (hr < 0) { close(handle); handle = IntPtr.Zero; Check(hr, "pawnio_load " + resourceName); }
        }

        public ulong[] Exec(string function, ulong[] input, int outCount)
        {
            var output = outCount > 0 ? new ulong[outCount] : null;
            UIntPtr ret;
            Check(exec(handle, function, input, (UIntPtr)(input == null ? 0 : input.Length), output, (UIntPtr)outCount, out ret), function);
            return output ?? new ulong[0];
        }

        static void Check(int hr, string what)
        {
            if (hr < 0) throw new PawnException(what + " failed (HRESULT 0x" + hr.ToString("X8") + ")", hr);
        }

        public void Dispose()
        {
            if (handle != IntPtr.Zero) { close(handle); handle = IntPtr.Zero; }
        }
    }

    // ------------------------------------------------------------------ SMU commands
    static class Ryzen
    {
        public const int MinMhz = 2000, MaxMhz = 4200;
        public const double MinMv = 900, MaxMv = 1300;
        public const int CodeNameMatisse = 3;

        // MP1 mailbox (fallback if the RSMU command is rejected)
        const uint MP1_MSG = 0x3B10530, MP1_RSP = 0x3B1057C, MP1_ARG = 0x3B109C4;
        const uint R_ENABLE_OC = 0x5A, R_DISABLE_OC = 0x5B, R_FREQ_ALL = 0x5C, R_VID = 0x61;
        const uint M_ENABLE_OC = 0x24, M_DISABLE_OC = 0x25, M_FREQ_ALL = 0x26, M_VID = 0x28;
        // SVI2 telemetry: on this CPU plane1 is the core rail, plane0 the SoC rail (measured)
        public const uint SVI_PLANE0 = 0x5A00C, SVI_PLANE1 = 0x5A010;

        static PawnModule smu, fam17;
        static Mutex pciMutex;
        public static int CodeName = -1;
        public static uint SmuVersion;
        public static bool Ready { get { return smu != null; } }
        public static string SmuVersionText
        {
            get { return string.Format("{0}.{1}.{2}", (SmuVersion >> 16) & 0xFF, (SmuVersion >> 8) & 0xFF, SmuVersion & 0xFF); }
        }

        public static void Init()
        {
            if (smu != null) return;
            if (pciMutex == null)
            {
                try { pciMutex = new Mutex(false, @"Global\Access_PCI"); }
                catch (UnauthorizedAccessException) { pciMutex = Mutex.OpenExisting(@"Global\Access_PCI"); }
            }

            var s = new PawnModule("ClevoFanControl.RyzenSMU.bin");
            try
            {
                using (Lock())
                {
                    CodeName = (int)s.Exec("ioctl_get_code_name", null, 1)[0];
                    SmuVersion = (uint)s.Exec("ioctl_get_smu_version", null, 1)[0];
                }
                if (CodeName != CodeNameMatisse)
                    throw new Exception("CPU code name " + CodeName + " is not Zen 2 Matisse; CPU control disabled for safety.");
            }
            catch { s.Dispose(); throw; }
            smu = s;
            try { fam17 = new PawnModule("ClevoFanControl.AMDFamily17.bin"); }
            catch (Exception ex) { Log.Write("CPU: voltage readout unavailable: " + ex.Message); }
        }

        sealed class Releaser : IDisposable
        {
            readonly Mutex m;
            public Releaser(Mutex m) { this.m = m; }
            public void Dispose() { try { m.ReleaseMutex(); } catch { } }
        }

        static IDisposable Lock()
        {
            try { if (!pciMutex.WaitOne(5000)) throw new Exception("timed out waiting for the PCI bus mutex"); }
            catch (AbandonedMutexException) { }
            return new Releaser(pciMutex);
        }

        static uint ReadReg(uint addr) { return (uint)smu.Exec("ioctl_read_smu_register", new ulong[] { addr }, 1)[0]; }
        static void WriteReg(uint addr, uint value) { smu.Exec("ioctl_write_smu_register", new ulong[] { addr, value }, 0); }

        static void Mp1(uint msg, uint arg)
        {
            var sw = Stopwatch.StartNew();
            while (ReadReg(MP1_RSP) == 0) if (sw.ElapsedMilliseconds > 500) throw new Exception("MP1 mailbox not ready");
            WriteReg(MP1_RSP, 0);
            WriteReg(MP1_ARG, arg);
            WriteReg(MP1_MSG, msg);
            uint r; sw.Restart();
            while ((r = ReadReg(MP1_RSP)) == 0) if (sw.ElapsedMilliseconds > 500) throw new Exception("MP1 mailbox timeout");
            if (r != 1) throw new Exception("MP1 status 0x" + r.ToString("X2"));
        }

        static void Send(uint rsmuMsg, uint mp1Msg, uint arg, string what)
        {
            Exception rsmuErr;
            try
            {
                using (Lock()) smu.Exec("ioctl_send_smu_command", new ulong[] { rsmuMsg, arg, 0, 0, 0, 0, 0 }, 6);
                return;
            }
            catch (Exception ex) { rsmuErr = ex; }
            try
            {
                using (Lock()) Mp1(mp1Msg, arg);
                Log.Write("CPU: " + what + " via RSMU failed (" + rsmuErr.Message + "), MP1 fallback OK");
            }
            catch (Exception ex2) { throw new Exception(what + " failed. RSMU: " + rsmuErr.Message + "; MP1: " + ex2.Message); }
        }

        public static uint MvToVid(double mv)
        {
            mv = Math.Max(MinMv, Math.Min(MaxMv, mv));
            double vid = Math.Round((1.55 - mv / 1000.0) / 0.00625);
            return (uint)Math.Max(0, Math.Min(255, vid));
        }

        public static double VidToMv(uint vid) { return (1.55 - vid * 0.00625) * 1000.0; }

        /// <summary>Clamps to the safe range and snaps to a real VID step (6.25 mV).</summary>
        public static double SnapMv(double mv) { return Math.Round(VidToMv(MvToVid(mv)), 2); }

        public static void EnableOc() { Send(R_ENABLE_OC, M_ENABLE_OC, 0, "EnableOcMode"); }
        public static void DisableOc() { Send(R_DISABLE_OC, M_DISABLE_OC, 0, "DisableOcMode"); }

        public static void SetAllCoreMhz(int mhz)
        {
            mhz = Math.Max(MinMhz, Math.Min(MaxMhz, mhz));
            Send(R_FREQ_ALL, M_FREQ_ALL, (uint)mhz & 0xFFFFF, "SetFrequencyAllCores " + mhz + " MHz");
        }

        public static void SetCoreMv(double mv)
        {
            uint vid = MvToVid(mv);
            Send(R_VID, M_VID, vid, "SetCpuVid " + VidToMv(vid).ToString("0.##", CultureInfo.InvariantCulture) + " mV (VID " + vid + ")");
        }

        /// <summary>
        /// Order matters: when the voltage goes down, lower the clock first; when it goes up,
        /// raise the voltage first. That way the CPU never runs a clock at too little voltage.
        /// </summary>
        public static void ApplyManual(int mhz, double mv, double previousMv)
        {
            EnableOc();
            if (mv >= previousMv) { SetCoreMv(mv); SetAllCoreMhz(mhz); }
            else { SetAllCoreMhz(mhz); SetCoreMv(mv); }
        }

        public static uint? ReadSmn(uint addr)
        {
            if (fam17 == null) return null;
            try { using (Lock()) return (uint)fam17.Exec("ioctl_read_smn", new ulong[] { addr }, 1)[0]; }
            catch { return null; }
        }

        public static double? ReadPlaneMv(uint addr)
        {
            uint? v = ReadSmn(addr);
            if (v == null) return null;
            return VidToMv((v.Value >> 16) & 0xFF);
        }
    }

    // ------------------------------------------------------------------ small ini helpers
    static class Ini
    {
        /// <summary>
        /// Reads while allowing the other process to write/replace the file at the same time
        /// (the tray and the service share these files). Retries briefly on a sharing violation.
        /// </summary>
        public static Dictionary<string, string> Read(string path)
        {
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!File.Exists(path)) return d;
            string text = null;
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var sr = new StreamReader(fs, Encoding.UTF8))
                        text = sr.ReadToEnd();
                    break;
                }
                catch (FileNotFoundException) { return d; }
                catch (IOException) { if (attempt >= 10) throw; Thread.Sleep(50); }
            }
            foreach (var raw in text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line[0] == '#') continue;
                int eq = line.IndexOf('=');
                if (eq > 0) d[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
            }
            return d;
        }

        /// <summary>Writes and flushes to disk before returning (the crash flag must survive a hard reset).</summary>
        public static void WriteDurable(string path, string content)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string tmp = path + "." + Process.GetCurrentProcess().Id + ".tmp"; // tray and service never share a temp file
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        var bytes = Encoding.UTF8.GetBytes(content);
                        fs.Write(bytes, 0, bytes.Length);
                        fs.Flush(true);
                    }
                    if (File.Exists(path)) File.Replace(tmp, path, null);
                    else File.Move(tmp, path);
                    return;
                }
                catch (IOException)
                {
                    if (attempt >= 10) { try { File.Delete(tmp); } catch { } throw; }
                    Thread.Sleep(50);
                }
            }
        }

        public static string Get(Dictionary<string, string> d, string k, string def)
        {
            string v; return d.TryGetValue(k, out v) ? v : def;
        }

        public static bool Has(Dictionary<string, string> d, string k) { return d.ContainsKey(k); }

        public static DateTime Stamp(string path)
        {
            try { return File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue; } catch { return DateTime.MinValue; }
        }

        public static string F(double v) { return v.ToString("0.##", CultureInfo.InvariantCulture); }

        public static List<string> SplitList(string s)
        {
            return (s ?? "").Split(';').Select(x => x.Trim()).Where(x => x.Length > 0).Distinct().ToList();
        }
    }

    // ------------------------------------------------------------------ settings / state files
    enum CpuMode { Stock, Custom }

    /// <summary>What you asked for (written by the tray, read by the service). C:\ProgramData\ClevoFanControl\cpu.ini</summary>
    class CpuSettings
    {
        public const int BatteryMaxMhz = 3000;

        // plugged in
        public CpuMode Mode = CpuMode.Stock;
        public int Mhz = 3100;
        public double Mv = 1000;
        public bool ApplyAtBoot = true;
        public long RequestId;
        // on battery (never above BatteryMaxMhz)
        public CpuMode BatteryMode = CpuMode.Stock;
        public int BatteryMhz = 3000;
        public double BatteryMv = 1050;
        public long BatteryRequestId;
        // temperature guard: custom settings bypass AMD's own heat/power limits
        public int GuardTripC = 92, GuardResumeC = 75;

        public static string FilePath { get { return Path.Combine(Paths.DataDir, "cpu.ini"); } }
        public string Key { get { return Mode == CpuMode.Stock ? "stock" : ProfileKey(Mhz, Mv); } }
        public string BatteryKey { get { return BatteryMode == CpuMode.Stock ? "stock" : ProfileKey(BatteryMhz, BatteryMv); } }

        public static string ProfileKey(int mhz, double mv) { return mhz + " MHz @ " + Ini.F(mv) + " mV"; }

        /// <summary>"3700 MHz @ 1012.5 mV" -> 3700, 1012.5 (false if it isn't a custom-setting key).</summary>
        public static bool TryParseKey(string key, out int mhz, out double mv)
        {
            mhz = 0; mv = 0;
            var m = System.Text.RegularExpressions.Regex.Match(key ?? "", @"^\s*(\d+)\s*MHz\s*@\s*([0-9.]+)\s*mV\s*$");
            return m.Success
                && int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out mhz)
                && double.TryParse(m.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out mv)
                && mhz >= Ryzen.MinMhz && mhz <= Ryzen.MaxMhz && mv >= Ryzen.MinMv && mv <= Ryzen.MaxMv;
        }

        static CpuMode ParseMode(string s) { return s.Equals("custom", StringComparison.OrdinalIgnoreCase) ? CpuMode.Custom : CpuMode.Stock; }

        public static CpuSettings Load()
        {
            var c = new CpuSettings();
            var d = Ini.Read(FilePath);
            c.Mode = ParseMode(Ini.Get(d, "mode", "stock"));
            c.Mhz = Math.Max(Ryzen.MinMhz, Math.Min(Ryzen.MaxMhz, int.Parse(Ini.Get(d, "mhz", "3100"), CultureInfo.InvariantCulture)));
            c.Mv = Ryzen.SnapMv(double.Parse(Ini.Get(d, "mv", "1000"), CultureInfo.InvariantCulture));
            c.ApplyAtBoot = !Ini.Get(d, "apply_at_boot", "true").Equals("false", StringComparison.OrdinalIgnoreCase);
            long.TryParse(Ini.Get(d, "request_id", "0"), out c.RequestId);

            c.BatteryMode = ParseMode(Ini.Get(d, "battery_mode", "stock"));
            c.BatteryMhz = Math.Max(Ryzen.MinMhz, Math.Min(BatteryMaxMhz, int.Parse(Ini.Get(d, "battery_mhz", "3000"), CultureInfo.InvariantCulture)));
            c.BatteryMv = Ryzen.SnapMv(double.Parse(Ini.Get(d, "battery_mv", "1050"), CultureInfo.InvariantCulture));
            long.TryParse(Ini.Get(d, "battery_request_id", "0"), out c.BatteryRequestId);

            // never above 95 °C; lower is only more cautious
            c.GuardTripC = Math.Max(60, Math.Min(95, int.Parse(Ini.Get(d, "guard_trip_c", "92"), CultureInfo.InvariantCulture)));
            c.GuardResumeC = Math.Max(40, Math.Min(c.GuardTripC - 5, int.Parse(Ini.Get(d, "guard_resume_c", "75"), CultureInfo.InvariantCulture)));
            return c;
        }

        public void Save()
        {
            Ini.WriteDurable(FilePath,
"# ClevoFanControl CPU settings (use the app; manual edits apply within a second).\r\n" +
"# mode: stock (AMD default) | custom (fixed all-core clock + voltage)\r\n" +
"# clocks in MHz (" + Ryzen.MinMhz + "-" + Ryzen.MaxMhz + "), voltages in mV (" + Ryzen.MinMv + "-" + Ryzen.MaxMv + ", 6.25 mV steps)\r\n" +
"\r\n# Plugged in\r\n" +
"mode = " + (Mode == CpuMode.Custom ? "custom" : "stock") + "\r\n" +
"mhz = " + Mhz + "\r\n" +
"mv = " + Ini.F(Mv) + "\r\n" +
"apply_at_boot = " + (ApplyAtBoot ? "true" : "false") + "\r\n" +
"request_id = " + RequestId + "\r\n" +
"\r\n# On battery (battery_mhz is capped at " + BatteryMaxMhz + ")\r\n" +
"battery_mode = " + (BatteryMode == CpuMode.Custom ? "custom" : "stock") + "\r\n" +
"battery_mhz = " + BatteryMhz + "\r\n" +
"battery_mv = " + Ini.F(BatteryMv) + "\r\n" +
"battery_request_id = " + BatteryRequestId + "\r\n" +
"\r\n# Temperature guard (custom settings switch off AMD's own heat limits):\r\n" +
"# at or above guard_trip_c for 5 s (or 97 C at once) -> AMD stock, until the CPU stays at or below guard_resume_c.\r\n" +
"# guard_trip_c: 60-95, guard_resume_c: at least 5 below it.\r\n" +
"guard_trip_c = " + GuardTripC + "\r\n" +
"guard_resume_c = " + GuardResumeC + "\r\n");
        }
    }

    /// <summary>What the service actually did (written by the service). C:\ProgramData\ClevoFanControl\cpu-state.ini</summary>
    class CpuState
    {
        public string Active = "stock", Status = "", Error = "", Smu = "", LastFailed = "";
        public List<string> Verified = new List<string>(), Failed = new List<string>();
        public bool Clean = true, Available, OnBattery, GuardActive;
        public int GuardTrips, CpuTempC = -1;
        public double? Plane0Mv, Plane1Mv;
        public DateTime Updated;

        public static string FilePath { get { return Path.Combine(Paths.DataDir, "cpu-state.ini"); } }

        public bool IsVerified(string k) { return Verified.Contains(k); }
        public bool IsFailed(string k) { return Failed.Contains(k); }

        public void AddVerified(string k)
        {
            if (!Verified.Contains(k)) Verified.Add(k);
            while (Verified.Count > 12) Verified.RemoveAt(0);
        }

        public void MarkFailed(string k)
        {
            Verified.Remove(k);
            if (!Failed.Contains(k)) Failed.Add(k);
            while (Failed.Count > 12) Failed.RemoveAt(0);
            LastFailed = k;
        }

        public void ClearFailed(string k)
        {
            Failed.Remove(k);
            if (LastFailed == k) LastFailed = "";
        }

        public static CpuState Load() { return TryLoad() ?? new CpuState(); }

        /// <summary>Null if the file couldn't be read (caller should keep its last good copy).</summary>
        public static CpuState TryLoad()
        {
            var s = new CpuState();
            try
            {
                var d = Ini.Read(FilePath);
                if (d.Count == 0) return null;
                s.Active = Ini.Get(d, "active", "stock");
                s.Verified = Ini.SplitList(Ini.Get(d, "verified", ""));
                s.Failed = Ini.SplitList(Ini.Get(d, "failed", ""));
                s.LastFailed = Ini.Get(d, "last_failed", s.Failed.LastOrDefault() ?? "");
                s.Status = Ini.Get(d, "status", "");
                s.Error = Ini.Get(d, "error", "");
                s.Smu = Ini.Get(d, "smu", "");
                s.Clean = !Ini.Get(d, "clean", "true").Equals("false", StringComparison.OrdinalIgnoreCase);
                s.Available = Ini.Get(d, "available", "false").Equals("true", StringComparison.OrdinalIgnoreCase);
                s.OnBattery = Ini.Get(d, "on_battery", "false").Equals("true", StringComparison.OrdinalIgnoreCase);
                s.GuardActive = Ini.Get(d, "guard_active", "false").Equals("true", StringComparison.OrdinalIgnoreCase);
                int.TryParse(Ini.Get(d, "guard_trips", "0"), out s.GuardTrips);
                if (!int.TryParse(Ini.Get(d, "cpu_temp_c", "-1"), out s.CpuTempC)) s.CpuTempC = -1;
                double v;
                if (double.TryParse(Ini.Get(d, "plane0_mv", ""), NumberStyles.Float, CultureInfo.InvariantCulture, out v)) s.Plane0Mv = v;
                if (double.TryParse(Ini.Get(d, "plane1_mv", ""), NumberStyles.Float, CultureInfo.InvariantCulture, out v)) s.Plane1Mv = v;
                long t; if (long.TryParse(Ini.Get(d, "updated_utc_ticks", "0"), out t) && t > 0) s.Updated = new DateTime(t, DateTimeKind.Utc);
            }
            catch { return null; }
            return s;
        }

        public void Save()
        {
            Ini.WriteDurable(FilePath,
"# Written by the ClevoFanControl service. Do not edit.\r\n" +
"available = " + (Available ? "true" : "false") + "\r\n" +
"active = " + Active + "\r\n" +
"clean = " + (Clean ? "true" : "false") + "\r\n" +
"on_battery = " + (OnBattery ? "true" : "false") + "\r\n" +
"guard_active = " + (GuardActive ? "true" : "false") + "\r\n" +
"guard_trips = " + GuardTrips + "\r\n" +
"cpu_temp_c = " + CpuTempC + "\r\n" +
"verified = " + string.Join("; ", Verified) + "\r\n" +
"failed = " + string.Join("; ", Failed) + "\r\n" +
"last_failed = " + LastFailed + "\r\n" +
"status = " + (Status ?? "") + "\r\n" +
"error = " + (Error ?? "").Replace("\r", " ").Replace("\n", " ") + "\r\n" +
"smu = " + Smu + "\r\n" +
"plane0_mv = " + (Plane0Mv.HasValue ? Ini.F(Plane0Mv.Value) : "") + "\r\n" +
"plane1_mv = " + (Plane1Mv.HasValue ? Ini.F(Plane1Mv.Value) : "") + "\r\n" +
"updated_utc_ticks = " + DateTime.UtcNow.Ticks + "\r\n");
        }
    }

    /// <summary>Stress-test result (written by the tray, read by the service). C:\ProgramData\ClevoFanControl\cpu-test.ini</summary>
    class CpuTestResult
    {
        public string Profile = "", Reason = "";
        public bool Passed;
        public bool TooHot; // inconclusive: stopped for heat, says nothing about stability
        public static string FilePath { get { return Path.Combine(Paths.DataDir, "cpu-test.ini"); } }

        public static CpuTestResult Load()
        {
            try
            {
                var d = Ini.Read(FilePath);
                if (d.Count == 0) return null;
                return new CpuTestResult
                {
                    Profile = Ini.Get(d, "profile", ""),
                    Passed = Ini.Get(d, "result", "").Equals("passed", StringComparison.OrdinalIgnoreCase),
                    TooHot = Ini.Get(d, "result", "").Equals("too_hot", StringComparison.OrdinalIgnoreCase),
                    Reason = Ini.Get(d, "reason", ""),
                };
            }
            catch { return null; }
        }

        public void Save()
        {
            Ini.WriteDurable(FilePath,
"profile = " + Profile + "\r\n" +
"result = " + (Passed ? "passed" : TooHot ? "too_hot" : "failed") + "\r\n" +
"reason = " + Reason.Replace("\r", " ").Replace("\n", " ") + "\r\n" +
"time = " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + "\r\n");
        }
    }

    static class Power
    {
        [StructLayout(LayoutKind.Sequential)]
        struct SYSTEM_POWER_STATUS { public byte ACLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag; public int BatteryLifeTime, BatteryFullLifeTime; }
        [DllImport("kernel32.dll")] static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS s);

        public static bool OnBattery()
        {
            SYSTEM_POWER_STATUS s;
            return GetSystemPowerStatus(out s) && s.ACLineStatus == 0;
        }
    }

    // ------------------------------------------------------------------ service side
    class CpuServiceLoop
    {
        const int VerifyAfterMinutes = 10;
        const int UnverifiedBootDelaySeconds = 60;

        readonly object gate = new object();
        ManualResetEvent stopping;
        Thread thread;
        CpuState st;
        CpuSettings cfg;
        DateTime cfgStamp, testStamp, appliedAt, lastSave;
        readonly DateTime started = DateTime.UtcNow;
        long lastRequestId, lastBatteryRequestId;
        bool userActivated;
        double activeMv = 1450; // voltage of the active custom setting (stock may boost up to ~1.45 V)
        volatile bool paused, forceReapply;

        public void Start(ManualResetEvent stop)
        {
            stopping = stop;
            thread = new Thread(Run) { IsBackground = true, Name = "cpu loop" };
            thread.Start();
        }

        void Run()
        {
            lock (gate)
            {
                st = CpuState.Load();
                if (!st.Clean && st.Active != "stock" && st.Active != "")
                {
                    Log.Write("CPU: the last session did not shut down cleanly while running " + st.Active + ". Marking it failed; it won't be used until you choose it again.");
                    st.MarkFailed(st.Active);
                }
                st.Active = "stock"; // hardware is back to stock after a reboot
                st.Clean = true;
                st.Error = ""; st.Status = "";
                try
                {
                    // At early boot the PawnIO driver may not be up yet: retry for up to 2 minutes.
                    var sw = Stopwatch.StartNew();
                    while (true)
                    {
                        try { Ryzen.Init(); break; }
                        catch (PawnException) { if (sw.Elapsed.TotalSeconds > 120 || stopping.WaitOne(2000)) throw; }
                    }
                    st.Available = true;
                    st.Smu = Ryzen.SmuVersionText;
                    Log.Write("CPU: control ready (Matisse, SMU " + st.Smu + ", PawnIO " + PawnModule.LibPath + ")");
                }
                catch (Exception ex)
                {
                    st.Available = false;
                    st.Error = ex.Message;
                    st.Save();
                    Log.Write("CPU: control unavailable: " + ex.Message);
                    return;
                }
                try { cfg = CpuSettings.Load(); } catch (Exception ex) { cfg = new CpuSettings(); st.Error = "cpu.ini: " + ex.Message; }
                cfgStamp = Ini.Stamp(CpuSettings.FilePath);
                testStamp = Ini.Stamp(CpuTestResult.FilePath);
                lastRequestId = cfg.RequestId;
                lastBatteryRequestId = cfg.BatteryRequestId;
                ReadVoltages();
                Log.Write("CPU: core " + Fmt(st.Plane1Mv) + " mV, SoC " + Fmt(st.Plane0Mv) + " mV");
                st.Save();
            }

            do
            {
                lock (gate)
                {
                    try { Tick(); }
                    catch (IOException ex) { FileTrouble(ex); }
                    catch (UnauthorizedAccessException ex) { FileTrouble(ex); }
                    catch (Exception ex)
                    {
                        // Only a CPU/SMU error gets here: revert and blame the active setting.
                        Log.Write("CPU: hardware error, going back to stock: " + ex.Message);
                        st.Error = ex.Message;
                        try { Ryzen.DisableOc(); } catch { }
                        if (st.Active != "stock") st.MarkFailed(st.Active);
                        st.Active = "stock"; st.Clean = true; activeMv = 1450;
                        try { st.Save(); } catch (Exception sx) { FileTrouble(sx); }
                    }
                }
            } while (!stopping.WaitOne(1000));
        }

        static string Fmt(double? v) { return v.HasValue ? Ini.F(v.Value) : "?"; }

        DateTime lastFileTroubleLog = DateTime.MinValue;

        // temperature guard state
        const int GuardTripSeconds = 5, GuardHardC = 97, NoTempSeconds = 30;
        bool guardActive;
        int guardCooldown = 60;
        DateTime hotSince = DateTime.MinValue, coolSince = DateTime.MinValue, lastValidTemp = DateTime.UtcNow;
        readonly List<DateTime> recentTrips = new List<DateTime>();

        /// <summary>CPU temperature from the Clevo firmware (same reading as the fan curve), or -1 if unavailable/invalid.</summary>
        static int ReadCpuTemp()
        {
            if (!Dchu.Ready) return -1;
            try { int t = Dchu.Read().CpuTemp; return t > 0 && t < 120 ? t : -1; }
            catch { return -1; }
        }

        /// <summary>A settings/status file was busy: never a reason to touch the CPU. Retry next tick.</summary>
        void FileTrouble(Exception ex)
        {
            if ((DateTime.UtcNow - lastFileTroubleLog).TotalSeconds < 60) return;
            lastFileTroubleLog = DateTime.UtcNow;
            Log.Write("CPU: settings file busy (" + ex.Message + "); CPU setting left as is, retrying");
        }

        class Candidate { public string Key; public int Mhz; public double Mv; }

        /// <summary>
        /// The proven setting to run while the one you asked for can't be used yet (60 s boot wait)
        /// or is blocked (it crashed). Same clock with the lowest proven voltage at or above yours
        /// first, else your most recently proven setting at a lower clock. Never a failed one.
        /// </summary>
        string PickProvenFallback(int reqMhz, double reqMv, int maxMhz, out int mhz, out double mv)
        {
            mhz = 0; mv = 0;
            var c = new List<Candidate>();
            foreach (var k in st.Verified)
            {
                int m; double v;
                if (st.IsFailed(k) || !CpuSettings.TryParseKey(k, out m, out v) || m > maxMhz) continue;
                c.Add(new Candidate { Key = k, Mhz = m, Mv = v });
            }
            var pick = c.Where(x => x.Mhz == reqMhz && x.Mv >= reqMv - 0.01).OrderBy(x => x.Mv).FirstOrDefault()
                    ?? c.Where(x => x.Mhz <= reqMhz).LastOrDefault();
            if (pick == null) return null;
            mhz = pick.Mhz; mv = pick.Mv;
            return pick.Key;
        }

        void ReadVoltages()
        {
            st.Plane0Mv = Ryzen.ReadPlaneMv(Ryzen.SVI_PLANE0);
            st.Plane1Mv = Ryzen.ReadPlaneMv(Ryzen.SVI_PLANE1);
        }

        void Tick()
        {
            if (paused) return;
            DateTime now = DateTime.UtcNow;
            bool dirty = false;

            DateTime s = Ini.Stamp(CpuSettings.FilePath);
            if (s != cfgStamp)
            {
                cfgStamp = s;
                try
                {
                    var n = CpuSettings.Load();
                    if (n.RequestId != lastRequestId)
                    {
                        lastRequestId = n.RequestId;
                        userActivated = true;
                        if (st.IsFailed(n.Key)) { st.ClearFailed(n.Key); Log.Write("CPU: retrying " + n.Key + " at your request"); }
                    }
                    if (n.BatteryRequestId != lastBatteryRequestId)
                    {
                        lastBatteryRequestId = n.BatteryRequestId;
                        userActivated = true;
                        if (st.IsFailed(n.BatteryKey)) { st.ClearFailed(n.BatteryKey); Log.Write("CPU: retrying battery setting " + n.BatteryKey + " at your request"); }
                    }
                    cfg = n;
                    st.Error = "";
                }
                catch (Exception ex) { st.Error = "cpu.ini: " + ex.Message; }
                dirty = true;
            }

            DateTime ts = Ini.Stamp(CpuTestResult.FilePath);
            if (ts != testStamp)
            {
                testStamp = ts;
                var r = CpuTestResult.Load();
                if (r != null && r.TooHot)
                {
                    Log.Write("CPU: stress test of " + r.Profile + " stopped for heat (" + r.Reason + "): inconclusive, setting not marked");
                }
                else if (r != null && r.Profile == st.Active && st.Active != "stock")
                {
                    if (r.Passed) { st.AddVerified(r.Profile); Log.Write("CPU: " + r.Profile + " passed the stress test"); }
                    else
                    {
                        Log.Write("CPU: " + r.Profile + " FAILED the stress test (" + r.Reason + "); back to stock");
                        st.MarkFailed(r.Profile);
                    }
                    dirty = true;
                }
            }

            bool onBattery = Power.OnBattery();
            if (onBattery != st.OnBattery) { st.OnBattery = onBattery; dirty = true; Log.Write(onBattery ? "CPU: switched to battery" : "CPU: plugged in"); }

            string desired = onBattery ? cfg.BatteryKey : cfg.Key;
            int mhz = onBattery ? Math.Min(cfg.BatteryMhz, CpuSettings.BatteryMaxMhz) : cfg.Mhz;
            double mv = onBattery ? cfg.BatteryMv : cfg.Mv;
            string why = onBattery ? (desired == "stock" ? "on battery: AMD stock" : "on battery: using your battery setting") : "";
            if (desired != "stock")
            {
                string blocked = null;
                if (st.IsFailed(desired)) blocked = "your setting crashed or failed its test (choose it again to retry)";
                else if (!userActivated)
                {
                    if (!cfg.ApplyAtBoot) { desired = "stock"; why = "apply at boot is off"; }
                    else if (!st.IsVerified(desired) && (now - started).TotalSeconds < UnverifiedBootDelaySeconds)
                        blocked = "your setting isn't proven yet, so it starts 60 s after boot";
                }
                if (blocked != null)
                {
                    int fm; double fv;
                    string fk = PickProvenFallback(mhz, mv, onBattery ? CpuSettings.BatteryMaxMhz : Ryzen.MaxMhz, out fm, out fv);
                    if (fk != null) { desired = fk; mhz = fm; mv = fv; why = blocked + "; meanwhile: proven " + fk; }
                    else { desired = "stock"; why = blocked + "; no proven setting yet, so AMD stock meanwhile"; }
                }
            }
            // ---- temperature guard: evaluated LAST, so nothing (menu choice, fallback, battery) overrides it ----
            int temp = ReadCpuTemp();
            st.CpuTempC = temp;
            if (temp > 0) lastValidTemp = now;
            bool customRunning = st.Active != "stock";
            if (!guardActive)
            {
                string trip = null;
                if (customRunning && temp >= cfg.GuardTripC)
                {
                    if (hotSince == DateTime.MinValue) hotSince = now;
                    if (temp >= GuardHardC || (now - hotSince).TotalSeconds >= GuardTripSeconds)
                        trip = temp + " °C (limit " + cfg.GuardTripC + " °C)";
                }
                else hotSince = DateTime.MinValue;
                if (customRunning && temp <= 0 && (now - lastValidTemp).TotalSeconds >= NoTempSeconds)
                    trip = "no CPU temperature reading for " + NoTempSeconds + " s";
                if (trip != null)
                {
                    guardActive = true;
                    hotSince = DateTime.MinValue; coolSince = DateTime.MinValue;
                    recentTrips.Add(now);
                    recentTrips.RemoveAll(t => (now - t).TotalMinutes > 15);
                    guardCooldown = Math.Min(600, 60 << Math.Min(4, recentTrips.Count - 1)); // 60, 120, 240, 480, 600 s
                    st.GuardTrips++;
                    Log.Write("CPU: thermal guard tripped: " + trip + " while running " + st.Active +
                              " -> AMD stock until at or below " + cfg.GuardResumeC + " °C for " + guardCooldown + " s");
                }
            }
            else
            {
                if (temp > 0 && temp <= cfg.GuardResumeC)
                {
                    if (coolSince == DateTime.MinValue) coolSince = now;
                    if ((now - coolSince).TotalSeconds >= guardCooldown)
                    {
                        guardActive = false;
                        Log.Write("CPU: thermal guard released: " + temp + " °C for " + guardCooldown + " s, your setting comes back");
                    }
                }
                else coolSince = DateTime.MinValue;
            }
            if (guardActive && desired != "stock")
            {
                desired = "stock";
                why = "thermal guard: AMD stock until the CPU stays at or below " + cfg.GuardResumeC + " °C for " + guardCooldown + " s";
            }
            if (st.GuardActive != guardActive) { st.GuardActive = guardActive; dirty = true; }

            if (why != st.Status) { st.Status = why; dirty = true; }

            if (desired != st.Active || forceReapply)
            {
                forceReapply = false;
                Apply(desired, mhz, mv);
                dirty = true;
            }

            if (st.Active != "stock" && !st.IsVerified(st.Active) && (now - appliedAt).TotalMinutes >= VerifyAfterMinutes)
            {
                st.AddVerified(st.Active);
                Log.Write("CPU: " + st.Active + " ran " + VerifyAfterMinutes + " min without problems; it is now applied right away at boot");
                dirty = true;
            }

            if (dirty || (now - lastSave).TotalSeconds >= 2)
            {
                ReadVoltages();
                st.Save();
                lastSave = now;
            }
        }

        void Apply(string key, int mhz, double mv)
        {
            if (key == "stock")
            {
                Ryzen.DisableOc();
                st.Active = "stock";
                st.Clean = true;
                activeMv = 1450;
                st.Save();
                Log.Write("CPU: stock (AMD default)");
                return;
            }
            string prevActive = st.Active; bool prevClean = st.Clean;
            st.Active = key;
            st.Clean = false;   // on disk BEFORE the hardware changes: a crash from here on blames this setting
            try { st.Save(); }
            catch { st.Active = prevActive; st.Clean = prevClean; throw; } // file busy: leave the CPU alone this tick
            Ryzen.ApplyManual(mhz, mv, activeMv);
            activeMv = mv;
            appliedAt = DateTime.UtcNow;
            ReadVoltages();
            Log.Write("CPU: applied " + key + (st.OnBattery ? " (battery)" : "") + " (core now " + Fmt(st.Plane1Mv) + " mV)");
        }

        public void OnShutdown()
        {
            lock (gate) { if (st != null) { st.Clean = true; try { st.Save(); } catch { } } }
        }

        public void OnStop()
        {
            lock (gate)
            {
                if (st == null) return;
                try { if (Ryzen.Ready && st.Active != "stock") Ryzen.DisableOc(); } catch { }
                st.Active = "stock"; st.Clean = true; activeMv = 1450;
                try { st.Save(); } catch { }
                Log.Write("CPU: service stopping, back to stock");
            }
        }

        public void OnSuspend()
        {
            paused = true;
            lock (gate) { if (st != null) { st.Clean = true; try { st.Save(); } catch { } } }
        }

        public void OnResume()
        {
            forceReapply = true;
            paused = false;
        }
    }

    // ------------------------------------------------------------------ stress test (tray side)
    static class CpuStress
    {
        public static volatile bool Cancel;

        /// <summary>Returns null when the CPU stayed stable, else the reason it failed.</summary>
        /// <param name="abortCheck">Returns a reason when the service is no longer running the tested setting (e.g. thermal guard).</param>
        /// <param name="tooHot">True when the test stopped for heat: inconclusive, not a stability failure.</param>
        public static string Run(TimeSpan duration, Func<int> cpuTemp, Action<string> progress, Func<string> abortCheck, out bool tooHot)
        {
            Cancel = false;
            tooHot = false;
            string failure = null;
            object failGate = new object();
            DateTime startUtc = DateTime.UtcNow;
            DateTime startLocal = DateTime.Now;
            int n = Environment.ProcessorCount;
            var threads = new List<Thread>();
            var stop = new ManualResetEvent(false);

            for (int i = 0; i < n; i++)
            {
                int seed = i;
                var t = new Thread(() =>
                {
                    try
                    {
                        string err = Worker(seed, stop);
                        if (err != null) lock (failGate) if (failure == null) failure = err;
                    }
                    catch (Exception ex) { lock (failGate) if (failure == null) failure = "worker crashed: " + ex.Message; }
                }) { IsBackground = true, Priority = ThreadPriority.BelowNormal };
                threads.Add(t);
                t.Start();
            }

            try
            {
                while (true)
                {
                    Thread.Sleep(1000);
                    TimeSpan el = DateTime.UtcNow - startUtc;
                    lock (failGate) if (failure != null) break;
                    if (Cancel) { failure = "cancelled"; break; }
                    int temp = 0;
                    try { temp = cpuTemp(); } catch { }
                    if (temp >= 95) { failure = "CPU reached " + temp + " °C"; tooHot = true; break; }
                    string left = null;
                    try { left = abortCheck(); } catch { }
                    if (left != null) { failure = left; tooHot = true; break; }
                    if (el >= duration) break;
                    progress(string.Format("Testing: {0:mm\\:ss} / {1:mm\\:ss}, CPU {2} °C", el, duration, temp));
                }
            }
            finally
            {
                stop.Set();
                foreach (var t in threads) t.Join(5000);
            }

            if (failure == null || tooHot)
            {
                // a hardware error is a real failure even if the test also stopped for heat
                int whea = CountWheaSince(startLocal);
                if (whea > 0) { failure = whea + " hardware error(s) (WHEA) logged during the test"; tooHot = false; }
            }
            return failure;
        }

        static string Worker(int seed, ManualResetEvent stop)
        {
            var rnd = new Random(1234 + seed);
            var buf = new byte[512 * 1024];
            rnd.NextBytes(buf);
            var a = new double[48 * 48]; var b = new double[48 * 48]; var c = new double[48 * 48];
            for (int i = 0; i < a.Length; i++) { a[i] = rnd.NextDouble() - 0.5; b[i] = rnd.NextDouble() - 0.5; }

            byte[] refHash = null;
            double refFp = 0;
            using (var sha = SHA256.Create())
            {
                while (!stop.WaitOne(0))
                {
                    byte[] h = sha.ComputeHash(buf);
                    double fp = MatMul(a, b, c, 48);
                    if (refHash == null) { refHash = h; refFp = fp; continue; }
                    if (!h.SequenceEqual(refHash)) return "integer calculation error on thread " + seed;
                    if (BitConverter.DoubleToInt64Bits(fp) != BitConverter.DoubleToInt64Bits(refFp)) return "floating-point calculation error on thread " + seed;
                }
            }
            return null;
        }

        static double MatMul(double[] a, double[] b, double[] c, int n)
        {
            for (int r = 0; r < 6; r++)
                for (int i = 0; i < n; i++)
                    for (int j = 0; j < n; j++)
                    {
                        double s = 0;
                        for (int k = 0; k < n; k++) s += a[i * n + k] * b[k * n + j];
                        c[i * n + j] = s;
                    }
            double sum = 0;
            for (int i = 0; i < c.Length; i++) sum += c[i] * (i % 7 + 1);
            return sum;
        }

        static int CountWheaSince(DateTime sinceLocal)
        {
            try
            {
                string ms = ((long)(DateTime.Now - sinceLocal).TotalMilliseconds + 5000).ToString(CultureInfo.InvariantCulture);
                var q = new EventLogQuery("System", PathType.LogName,
                    "*[System[Provider[@Name='Microsoft-Windows-WHEA-Logger'] and TimeCreated[timediff(@SystemTime) <= " + ms + "]]]");
                int count = 0;
                using (var r = new EventLogReader(q)) { EventRecord e; while ((e = r.ReadEvent()) != null) { count++; e.Dispose(); } }
                return count;
            }
            catch { return 0; }
        }
    }

    // ------------------------------------------------------------------ tray side
    class CpuTray
    {
        public class Preset { public string Name; public int Mhz; public double Mv; }
        public static readonly Preset[] Presets =
        {
            new Preset { Name = "Cool", Mhz = 3100, Mv = 1000 },
            new Preset { Name = "Balanced", Mhz = 3600, Mv = 1125 },
        };
        public static readonly Preset BatterySaver = new Preset { Name = "Battery saver", Mhz = 3000, Mv = 1050 };

        readonly Func<int> cpuTemp;
        ToolStripMenuItem root, miStatus, miDetail, miStock, miCustom, miTest, miBoot;
        ToolStripMenuItem miBattery, miBatStock, miBatSaver, miBatCustom;
        readonly List<KeyValuePair<Preset, ToolStripMenuItem>> presetItems = new List<KeyValuePair<Preset, ToolStripMenuItem>>();
        PerformanceCounter perfPct, perfFreq;
        volatile string testProgress;
        Thread testThread;

        readonly Action<string> notify;
        bool? lastGuard;

        /// <summary>The same information as the menu, for the CPU window. Renewed by every Refresh.</summary>
        public CpuView View = new CpuView();
        public event Action Refreshed;

        public CpuTray(Func<int> cpuTemp, Action<string> notify) { this.cpuTemp = cpuTemp; this.notify = notify; }

        public static string Ghz(int mhz) { return (mhz / 1000.0).ToString("0.0#", CultureInfo.InvariantCulture) + " GHz"; }
        public static string Volts(double mv) { return (mv / 1000.0).ToString("0.000", CultureInfo.InvariantCulture) + " V"; }

        public ToolStripMenuItem Build()
        {
            root = new ToolStripMenuItem("CPU clock && voltage");
            miStatus = new ToolStripMenuItem("...") { Enabled = false };
            miDetail = new ToolStripMenuItem("") { Enabled = false };
            root.DropDownItems.Add(miStatus);
            root.DropDownItems.Add(miDetail);
            root.DropDownItems.Add(new ToolStripSeparator());

            root.DropDownItems.Add(new ToolStripMenuItem("Plugged in:") { Enabled = false });
            miStock = new ToolStripMenuItem("Stock (AMD default)", null, delegate { Choose(CpuMode.Stock, 0, 0); });
            root.DropDownItems.Add(miStock);
            foreach (var p in Presets)
            {
                var pp = p;
                var mi = new ToolStripMenuItem(p.Name + ": " + Ghz(p.Mhz) + " @ " + Volts(p.Mv), null, delegate { Choose(CpuMode.Custom, pp.Mhz, pp.Mv); });
                presetItems.Add(new KeyValuePair<Preset, ToolStripMenuItem>(p, mi));
                root.DropDownItems.Add(mi);
            }
            miCustom = new ToolStripMenuItem("Custom...", null, delegate { ShowCustom(); });
            root.DropDownItems.Add(miCustom);
            root.DropDownItems.Add(new ToolStripSeparator());

            miBattery = new ToolStripMenuItem("On battery (max " + Ghz(CpuSettings.BatteryMaxMhz) + ")");
            miBatStock = new ToolStripMenuItem("AMD stock", null, delegate { ChooseBattery(CpuMode.Stock, 0, 0); });
            miBatSaver = new ToolStripMenuItem(BatterySaver.Name + ": " + Ghz(BatterySaver.Mhz) + " @ " + Volts(BatterySaver.Mv), null,
                delegate { ChooseBattery(CpuMode.Custom, BatterySaver.Mhz, BatterySaver.Mv); });
            miBatCustom = new ToolStripMenuItem("Custom battery setting...", null, delegate { ShowBatteryCustom(); });
            miBattery.DropDownItems.AddRange(new ToolStripItem[] { miBatStock, miBatSaver, miBatCustom });
            root.DropDownItems.Add(miBattery);
            root.DropDownItems.Add(new ToolStripSeparator());

            miTest = new ToolStripMenuItem("Stress-test current setting (10 min)", null, delegate { ToggleTest(); });
            root.DropDownItems.Add(miTest);
            miBoot = new ToolStripMenuItem("Apply at boot", null, delegate { Toggle(s => s.ApplyAtBoot = !s.ApplyAtBoot); });
            root.DropDownItems.Add(miBoot);
            return root;
        }

        public CpuActions Actions()
        {
            return new CpuActions
            {
                Choose = Choose, ChooseBattery = ChooseBattery, ToggleTest = ToggleTest,
                ToggleBoot = () => Toggle(s => s.ApplyAtBoot = !s.ApplyAtBoot),
            };
        }

        void Publish(CpuSettings s, CpuState st, double? ghz, bool canControl)
        {
            View = new CpuView { Settings = s, State = st, NowGhz = ghz, CanControl = canControl, Detail = miDetail.Text, Testing = testThread != null && testThread.IsAlive };
            if (Refreshed != null) Refreshed();
        }

        CpuSettings lastSettings;
        CpuState lastState;

        // Keep the last good copy if a read fails, so a busy file never shows "stock" or saves defaults over your settings.
        CpuSettings LoadSettings()
        {
            try { lastSettings = CpuSettings.Load(); } catch { }
            return lastSettings ?? new CpuSettings();
        }

        void Save(CpuSettings s)
        {
            try { s.Save(); }
            catch (Exception ex) { MessageBox.Show("Could not save CPU settings:\n\n" + ex.Message, "ClevoFanControl"); }
            Refresh();
        }

        void Choose(CpuMode mode, int mhz, double mv)
        {
            var s = LoadSettings();
            s.Mode = mode;
            if (mode == CpuMode.Custom) { s.Mhz = mhz; s.Mv = Ryzen.SnapMv(mv); }
            s.RequestId = DateTime.UtcNow.Ticks; // an explicit choice: apply now, even if it failed before
            Save(s);
        }

        void ChooseBattery(CpuMode mode, int mhz, double mv)
        {
            var s = LoadSettings();
            s.BatteryMode = mode;
            if (mode == CpuMode.Custom) { s.BatteryMhz = Math.Min(mhz, CpuSettings.BatteryMaxMhz); s.BatteryMv = Ryzen.SnapMv(mv); }
            s.BatteryRequestId = DateTime.UtcNow.Ticks;
            Save(s);
        }

        void Toggle(Action<CpuSettings> change)
        {
            var s = LoadSettings();
            change(s);
            Save(s);
        }

        void ShowCustom()
        {
            var s = LoadSettings();
            using (var dlg = new CpuCustomDialog("Custom CPU clock and voltage (plugged in)",
                       s.Mode == CpuMode.Custom ? s.Mhz : 3300, s.Mode == CpuMode.Custom ? s.Mv : 1050, Ryzen.MaxMhz))
                if (dlg.ShowDialog() == DialogResult.OK) Choose(CpuMode.Custom, dlg.Mhz, dlg.Mv);
        }

        void ShowBatteryCustom()
        {
            var s = LoadSettings();
            using (var dlg = new CpuCustomDialog("Custom CPU setting on battery", s.BatteryMhz, s.BatteryMv, CpuSettings.BatteryMaxMhz))
                if (dlg.ShowDialog() == DialogResult.OK) ChooseBattery(CpuMode.Custom, dlg.Mhz, dlg.Mv);
        }

        void ToggleTest()
        {
            if (testThread != null && testThread.IsAlive) { CpuStress.Cancel = true; return; }
            var st = CpuState.Load();
            if (st.Active == "stock")
            {
                MessageBox.Show("The CPU is on stock settings right now; choose a preset or a custom setting first.", "ClevoFanControl");
                return;
            }
            if (MessageBox.Show("Run a 10-minute full-load stress test of:\n\n" + st.Active +
                    "\n\nAll cores run at 100%, so the PC will be slow and the fans loud. If the PC freezes or restarts, " +
                    "the setting is marked failed automatically and the next boot uses stock.\n\nStart the test?",
                    "ClevoFanControl", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;

            string profile = st.Active;
            testProgress = "Testing: starting...";
            testThread = new Thread(() =>
            {
                bool tooHot;
                string fail = CpuStress.Run(TimeSpan.FromMinutes(10), cpuTemp, p => testProgress = p, () =>
                {
                    var cs = CpuState.TryLoad();
                    if (cs == null) return null;
                    if (cs.GuardActive) return "the thermal guard switched the CPU to stock";
                    if (cs.Active != profile) return "the CPU left this setting during the test";
                    return null;
                }, out tooHot);
                testProgress = null;
                if (fail == "cancelled") return;
                try { new CpuTestResult { Profile = profile, Passed = fail == null, TooHot = tooHot, Reason = fail ?? "" }.Save(); } catch { }
                string msg;
                MessageBoxIcon icon = MessageBoxIcon.Warning;
                if (fail == null)
                {
                    msg = profile + " passed the 10-minute stress test.\nIt is now applied right away at boot (if 'Apply at boot' is on).";
                    icon = MessageBoxIcon.Information;
                }
                else if (tooHot)
                    msg = "Test stopped: " + fail + ".\n\nThis is about heat, not stability, so " + profile + " is NOT marked failed. " +
                          "A full load on all 24 threads is more than this laptop can cool at this setting. Everyday use and games " +
                          "may still be fine, and the thermal guard protects you. For a setting that can pass, try a lower voltage or clock.";
                else
                    msg = profile + " FAILED: " + fail + ".\nIt won't be used again until you choose it; meanwhile your closest proven setting (or stock) runs. " +
                          "Try a higher voltage or a lower clock.";
                MessageBox.Show(msg, "ClevoFanControl", MessageBoxButtons.OK, icon);
            }) { IsBackground = true };
            testThread.Start();
        }

        double? EffectiveGhz()
        {
            try
            {
                if (perfPct == null)
                {
                    perfPct = new PerformanceCounter("Processor Information", "% Processor Performance", "_Total");
                    perfFreq = new PerformanceCounter("Processor Information", "Processor Frequency", "_Total");
                    perfPct.NextValue();
                    return null;
                }
                return perfFreq.NextValue() * perfPct.NextValue() / 100.0 / 1000.0;
            }
            catch { return null; }
        }

        public void Refresh()
        {
            if (root == null) return;
            var s = LoadSettings();
            var fresh = CpuState.TryLoad();
            if (fresh != null) lastState = fresh;
            var st = lastState ?? new CpuState();
            double? ghz = EffectiveGhz();
            string now = ghz.HasValue ? ghz.Value.ToString("0.00", CultureInfo.InvariantCulture) + " GHz now" : "";

            bool serviceFresh = st.Updated > DateTime.UtcNow.AddSeconds(-10);
            if (!st.Available || !serviceFresh)
            {
                miStatus.Text = "CPU control unavailable" + (now != "" ? " (" + now + ")" : "");
                miDetail.Text = !serviceFresh ? "The ClevoFanControl boot service isn't running" : (st.Error ?? "");
                SetEnabled(false);
                Publish(s, st, ghz, false);
                return;
            }
            SetEnabled(true);

            string active = st.Active == "stock" ? "stock (AMD default)" : st.Active;
            string tag = st.Active == "stock" ? "" : st.IsVerified(st.Active) ? "  [proven stable]" : "  [not yet proven]";
            // SVI2 plane1 is the core rail on this CPU (plane0 = SoC, fixed ~1.09 V); measured, so it includes load droop.
            string volts = st.Plane1Mv.HasValue ? "core " + Volts(st.Plane1Mv.Value) : "";
            miStatus.Text = (st.GuardActive ? "THERMAL GUARD · " : "") + (st.OnBattery ? "On battery: " : "Running: ") + active + tag +
                            (now != "" ? "  ·  " + now : "") + (volts != "" ? "  ·  " + volts : "");

            if (lastGuard.HasValue && lastGuard.Value != st.GuardActive && notify != null)
                notify(st.GuardActive
                    ? "CPU too hot (" + st.CpuTempC + " °C): switched to AMD stock until it cools down."
                    : "CPU cooled down: your CPU setting is back.");
            lastGuard = st.GuardActive;
            string detail = testProgress ?? (!string.IsNullOrEmpty(st.Error) ? "Error: " + st.Error : st.Status);
            if (string.IsNullOrEmpty(detail) && !string.IsNullOrEmpty(st.LastFailed)) detail = "Last failed setting: " + st.LastFailed;
            miDetail.Text = string.IsNullOrEmpty(detail) ? "SMU " + st.Smu : detail;

            miStock.Checked = s.Mode == CpuMode.Stock;
            bool presetHit = false;
            foreach (var kv in presetItems)
            {
                bool hit = s.Mode == CpuMode.Custom && s.Mhz == kv.Key.Mhz && Math.Abs(s.Mv - kv.Key.Mv) < 0.01;
                kv.Value.Checked = hit; presetHit |= hit;
            }
            miCustom.Checked = s.Mode == CpuMode.Custom && !presetHit;
            miCustom.Text = miCustom.Checked ? "Custom: " + s.Key + "..." : "Custom...";

            bool batSaver = s.BatteryMode == CpuMode.Custom && s.BatteryMhz == BatterySaver.Mhz && Math.Abs(s.BatteryMv - BatterySaver.Mv) < 0.01;
            miBatStock.Checked = s.BatteryMode == CpuMode.Stock;
            miBatSaver.Checked = batSaver;
            miBatCustom.Checked = s.BatteryMode == CpuMode.Custom && !batSaver;
            miBatCustom.Text = miBatCustom.Checked ? "Custom: " + s.BatteryKey + "..." : "Custom battery setting...";
            miBattery.Text = "On battery: " + (s.BatteryMode == CpuMode.Stock ? "AMD stock" : s.BatteryKey);

            miBoot.Checked = s.ApplyAtBoot;
            miTest.Text = testThread != null && testThread.IsAlive ? "Cancel stress test" : "Stress-test current setting (10 min)";
            Publish(s, st, ghz, true);
        }

        void SetEnabled(bool on)
        {
            miStock.Enabled = on; miCustom.Enabled = on; miTest.Enabled = on; miBoot.Enabled = on; miBattery.Enabled = on;
            foreach (var kv in presetItems) kv.Value.Enabled = on;
        }
    }

    class CpuCustomDialog : Form
    {
        readonly NumericUpDown nMhz, nMv;
        readonly Label lblInfo;
        readonly int maxMhz;
        public int Mhz { get { return (int)nMhz.Value; } }
        public double Mv { get { return Ryzen.SnapMv((double)nMv.Value); } }

        public CpuCustomDialog(string title, int mhz, double mv, int maxMhz)
        {
            this.maxMhz = maxMhz;
            Text = title;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            AutoScaleMode = AutoScaleMode.Font;
            ClientSize = new Size(380, 210);

            var l1 = new Label { Text = "All-core clock (MHz):", Left = 16, Top = 20, Width = 170 };
            nMhz = new NumericUpDown { Left = 200, Top = 16, Width = 150, Minimum = Ryzen.MinMhz, Maximum = maxMhz, Increment = 25, Value = Math.Max(Ryzen.MinMhz, Math.Min(maxMhz, mhz)) };
            var l2 = new Label { Text = "Core voltage (mV):", Left = 16, Top = 56, Width = 170 };
            nMv = new NumericUpDown { Left = 200, Top = 52, Width = 150, Minimum = (decimal)Ryzen.MinMv, Maximum = (decimal)Ryzen.MaxMv, Increment = 6.25m, DecimalPlaces = 2, Value = (decimal)Math.Max(Ryzen.MinMv, Math.Min(Ryzen.MaxMv, mv)) };
            lblInfo = new Label { Left = 16, Top = 90, Width = 350, Height = 64 };
            var ok = new Button { Text = "Apply", Left = 184, Top = 166, Width = 80, DialogResult = DialogResult.OK };
            var cancel = new Button { Text = "Cancel", Left = 272, Top = 166, Width = 80, DialogResult = DialogResult.Cancel };
            AcceptButton = ok; CancelButton = cancel;
            Controls.AddRange(new Control[] { l1, nMhz, l2, nMv, lblInfo, ok, cancel });
            nMhz.ValueChanged += delegate { UpdateInfo(); };
            nMv.ValueChanged += delegate { UpdateInfo(); };
            UpdateInfo();
        }

        void UpdateInfo()
        {
            lblInfo.Text = "Will apply: " + Mhz + " MHz @ " + Ini.F(Mv) + " mV (" + (Mv / 1000.0).ToString("0.000", CultureInfo.InvariantCulture) + " V). " +
                           "Voltage is in millivolts: type 1250 for 1.25 V. " +
                           "Limits: " + Ryzen.MinMhz + "–" + maxMhz + " MHz, " + Ryzen.MinMv + "–" + Ryzen.MaxMv + " mV.";
        }
    }
}
