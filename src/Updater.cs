// Updates from this project's GitHub releases.
//
// The app only asks GitHub which release is the latest; nothing is downloaded until you click Update.
// A download is refused unless it matches the SHA-256 GitHub lists for it and has the expected version.
// With the boot service, the part with admin rights does the download itself and keeps the file in
// Program Files, so a program without admin rights can't swap it.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.ServiceProcess;
using System.Threading;
using System.Windows.Forms;

namespace ClevoFanControl
{
    class Release
    {
        public Version Version;
        public string Url, Sha256;
    }

    static class Updater
    {
        const string Repo = "ladishash/clevo-nh58af1-fan-control", FileName = "ClevoFanControl.exe";
        const int MaxBytes = 50 * 1024 * 1024;

        public static Version Current = Short(Assembly.GetExecutingAssembly().GetName().Version);

        static Version Short(Version v) { return new Version(v.Major, v.Minor, Math.Max(0, v.Build)); }

        // -------------------------------------------------------------- GitHub
        static HttpWebRequest Request(string url)
        {
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.UserAgent = "ClevoFanControl"; // GitHub refuses requests without one
            req.Timeout = req.ReadWriteTimeout = 20000;
            return req;
        }

        static WebResponse Send(HttpWebRequest req)
        {
            try { return req.GetResponse(); }
            catch (WebException ex)
            {
                var r = ex.Response as HttpWebResponse;
                if (r == null || r.Headers["X-RateLimit-Remaining"] != "0") throw;
                long reset;
                double min = 60;
                if (long.TryParse(r.Headers["X-RateLimit-Reset"], out reset))
                    min = (new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(reset) - DateTime.UtcNow).TotalMinutes;
                throw new Exception("GitHub only allows a limited number of lookups per hour from one internet connection, and they are used up. Try again in about " +
                                    Math.Max(1, (int)Math.Ceiling(min)) + " min.");
            }
        }

        static byte[] Download(string url)
        {
            using (var resp = Send(Request(url)))
            using (var from = resp.GetResponseStream())
            using (var to = new MemoryStream())
            {
                var buf = new byte[81920];
                for (int n; (n = from.Read(buf, 0, buf.Length)) > 0; )
                {
                    to.Write(buf, 0, n);
                    if (to.Length > MaxBytes) throw new Exception("The download is larger than expected.");
                }
                return to.ToArray();
            }
        }

        /// <summary>
        /// Only the version of the latest release, from where GitHub's "latest" link points (.../releases/tag/v1.2.0).
        /// Unlike the API this isn't limited to 60 lookups per hour, which everyone behind the same address shares.
        /// </summary>
        public static Version LatestVersion()
        {
            var req = Request("https://github.com/" + Repo + "/releases/latest");
            req.Method = "HEAD";
            req.AllowAutoRedirect = false;
            using (var resp = Send(req)) return VersionFromLink(resp.Headers["Location"]);
        }

        public static Version VersionFromLink(string link)
        {
            const string tag = "/releases/tag/";
            int at = (link ?? "").IndexOf(tag, StringComparison.OrdinalIgnoreCase);
            Version v;
            if (at < 0 || !Version.TryParse(link.Substring(at + tag.Length).TrimStart('v', 'V'), out v)) throw new Exception("GitHub didn't say which release is the latest.");
            return Short(v);
        }

        /// <summary>The latest published release (no drafts or pre-releases), with its download and SHA-256.</summary>
        public static Release Latest()
        {
            return Parse(System.Text.Encoding.UTF8.GetString(Download("https://api.github.com/repos/" + Repo + "/releases/latest")));
        }

        public static Release Parse(string json)
        {
            var r = (Dictionary<string, object>)new System.Web.Script.Serialization.JavaScriptSerializer().DeserializeObject(json);
            Version v;
            if (!Version.TryParse(((string)r["tag_name"]).TrimStart('v', 'V'), out v)) throw new Exception("The latest release has no version number.");
            var release = new Release { Version = Short(v) };
            foreach (Dictionary<string, object> a in (IEnumerable)r["assets"])
            {
                if ((string)a["name"] != FileName) continue;
                object digest;
                a.TryGetValue("digest", out digest);
                string url = (string)a["browser_download_url"], sha = digest as string ?? "";
                if (!url.StartsWith("https://github.com/" + Repo + "/releases/download/", StringComparison.OrdinalIgnoreCase) || !sha.StartsWith("sha256:")) continue;
                release.Url = url;
                release.Sha256 = sha.Substring(7).ToLowerInvariant();
            }
            if (release.Url == null) throw new Exception("The latest release has no " + FileName + " yet.");
            return release;
        }

        /// <summary>Downloads the release to a file, after checking that it's the right one.</summary>
        public static void Fetch(Release r, string path)
        {
            byte[] data = Download(r.Url);
            string hash;
            using (var sha = SHA256.Create()) hash = BitConverter.ToString(sha.ComputeHash(data)).Replace("-", "").ToLowerInvariant();
            if (hash != r.Sha256) throw new Exception("The downloaded file isn't the one GitHub lists, so it wasn't installed.");
            File.WriteAllBytes(path, data);
            if (Short(AssemblyName.GetAssemblyName(path).Version) != r.Version)
            {
                File.Delete(path);
                throw new Exception("The downloaded file isn't version " + r.Version + ", so it wasn't installed.");
            }
        }

        static Release Newer(Action<string> report)
        {
            report("Looking up the latest version...");
            var r = Latest();
            if (r.Version <= Current) throw new Exception("You already have the latest version (" + Current + ").");
            report("Downloading version " + r.Version + "...");
            return r;
        }

        // -------------------------------------------------------------- with the boot service (needs admin)
        public static int RunElevated()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            using (var f = new SetupProgress(UpdateService, "Updating ClevoFanControl", "The update didn't finish"))
            {
                f.ShowDialog();
                return f.Succeeded ? 0 : 1;
            }
        }

        static string UpdateService(Action<string> report)
        {
            string dir = Path.Combine(Paths.InstallDir, "update"), exe = Path.Combine(dir, FileName);
            try
            {
                Directory.CreateDirectory(dir);
                var r = Newer(report);
                Fetch(r, exe);
                report("Installing version " + r.Version + "...");
                // The new version installs itself, in case it does that differently.
                using (var p = Process.Start(new ProcessStartInfo(exe, "--install-service") { UseShellExecute = false }))
                {
                    p.WaitForExit();
                    if (p.ExitCode != 0) throw new Exception("The new version couldn't be installed. Details are in " + Paths.LogFile);
                }
                Log.Write("updated from " + Current + " to " + r.Version);
                return null;
            }
            catch
            {
                StartService(); // never leave the boot service stopped
                throw;
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        static void StartService()
        {
            try
            {
                using (var sc = new ServiceController(FanService.Name))
                    if (sc.Status == ServiceControllerStatus.Stopped) sc.Start();
            }
            catch (Exception ex) { Log.Write("could not start the service again: " + ex.Message); }
        }

        // -------------------------------------------------------------- without it: replace this exe
        /// <summary>A running exe can't be overwritten, but it can be renamed.</summary>
        public static string UpdatePortable(string exe, Action<string> report)
        {
            string fresh = exe + ".new", old = exe + ".old";
            try
            {
                Fetch(Newer(report), fresh);
                File.Delete(old);
                File.Move(exe, old);
                try { File.Move(fresh, exe); }
                catch { File.Move(old, exe); throw; }
                return null;
            }
            finally { try { File.Delete(fresh); } catch { } }
        }
    }

    /// <summary>Checks in the background, a few times a day. Read the results from the UI thread.</summary>
    class UpdateChecker
    {
        static readonly TimeSpan Every = TimeSpan.FromHours(6), RetryAfter = TimeSpan.FromMinutes(30);

        class Result { public Version Latest; public string Error; }

        volatile Result result;
        volatile bool busy;
        DateTime next;

        /// <summary>The first check waits a little, because the network often isn't up yet at sign-in.</summary>
        public UpdateChecker() { next = DateTime.UtcNow.AddSeconds(15); }

        public Version Available
        {
            get { var r = result; return r != null && r.Latest != null && r.Latest > Updater.Current ? r.Latest : null; }
        }

        public string Text
        {
            get
            {
                var r = result;
                string v = "Version " + Updater.Current;
                if (Available != null) return v + "  ·  " + Available + " is available";
                if (busy) return v + "  ·  checking...";
                if (r == null) return v;
                return v + "  ·  " + (r.Error != null ? "couldn't check for updates" : "up to date");
            }
        }

        public void Tick(DateTime now) { if (now >= next) Check(); }

        public void Check()
        {
            if (busy) return;
            busy = true;
            next = DateTime.UtcNow + Every;
            new Thread(() =>
            {
                try { result = new Result { Latest = Updater.LatestVersion() }; }
                catch (Exception ex)
                {
                    var last = result;
                    result = new Result { Latest = last == null ? null : last.Latest, Error = ex.Message }; // offline: still remember a known update
                    next = DateTime.UtcNow + RetryAfter;
                }
                busy = false;
            }) { IsBackground = true, Name = "update check" }.Start();
        }
    }
}
