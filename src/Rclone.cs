using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace NasDrive
{
    /// <summary>The two helpers needed for non-SMB drives: rclone (portable) and WinFsp (driver).</summary>
    public static class Deps
    {
        const string RcloneZipUrl = "https://downloads.rclone.org/rclone-current-windows-amd64.zip";

        public static string FindRclone()
        {
            string local = Path.Combine(Paths.Bin, "rclone.exe");
            if (File.Exists(local)) return local;
            string path = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (string dir in path.Split(';'))
            {
                try
                {
                    if (dir.Trim().Length == 0) continue;
                    string p = Path.Combine(dir.Trim(), "rclone.exe");
                    if (File.Exists(p)) return p;
                }
                catch (Exception) { }
            }
            return null;
        }

        public static bool HasWinFsp()
        {
            try
            {
                using (RegistryKey hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32))
                using (RegistryKey k = hklm.OpenSubKey(@"SOFTWARE\WinFsp"))
                {
                    if (k != null)
                    {
                        string dir = k.GetValue("InstallDir") as string;
                        if (!string.IsNullOrEmpty(dir) && File.Exists(Path.Combine(dir, "bin", "winfsp-x64.dll")))
                            return true;
                    }
                }
            }
            catch (Exception) { }
            return false;
        }

        /// <summary>Downloads the official portable rclone into the app folder. No admin rights needed.</summary>
        public static void DownloadRclone()
        {
            Paths.Ensure();
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            string zip = Path.Combine(Paths.Bin, "rclone.zip");
            string tmp = Path.Combine(Paths.Bin, "rclone.exe.tmp");
            try
            {
                using (WebClient wc = new WebClient()) wc.DownloadFile(RcloneZipUrl, zip);
                bool found = false;
                using (ZipArchive archive = ZipFile.OpenRead(zip))
                {
                    foreach (ZipArchiveEntry e in archive.Entries)
                    {
                        if (!string.Equals(e.Name, "rclone.exe", StringComparison.OrdinalIgnoreCase)) continue;
                        e.ExtractToFile(tmp, true);
                        found = true;
                        break;
                    }
                }
                if (!found) throw new Exception("rclone.exe was not found in the downloaded archive.");
                string dest = Path.Combine(Paths.Bin, "rclone.exe");
                if (File.Exists(dest)) File.Delete(dest);
                File.Move(tmp, dest);
            }
            finally
            {
                try { File.Delete(zip); } catch (Exception) { }
                try { File.Delete(tmp); } catch (Exception) { }
            }
        }

        /// <summary>Runs the WinFsp installer through winget (shows a UAC prompt). False if winget is unavailable.</summary>
        public static bool InstallWinFsp()
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo("winget",
                    "install -e --id WinFsp.WinFsp --accept-source-agreements --accept-package-agreements");
                psi.UseShellExecute = true;
                using (Process p = Process.Start(psi)) p.WaitForExit();
                return true;
            }
            catch (Exception) { return false; }
        }
    }

    public class RunResult
    {
        public int ExitCode;
        public string Out;
        public string Err;
    }

    public static class Rclone
    {
        public static string Quote(string arg)
        {
            if (arg.Length > 0 && arg.IndexOfAny(new char[] { ' ', '\t', '"' }) < 0) return arg;
            StringBuilder sb = new StringBuilder("\"");
            int slashes = 0;
            foreach (char c in arg)
            {
                if (c == '\\') { slashes++; continue; }
                if (c == '"') { sb.Append('\\', slashes * 2 + 1); sb.Append('"'); }
                else { sb.Append('\\', slashes); sb.Append(c); }
                slashes = 0;
            }
            sb.Append('\\', slashes * 2);
            sb.Append('"');
            return sb.ToString();
        }

        public static string Join(IEnumerable<string> args)
        {
            StringBuilder sb = new StringBuilder();
            foreach (string a in args)
            {
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(Quote(a));
            }
            return sb.ToString();
        }

        public static ProcessStartInfo Psi(string exe, IEnumerable<string> args, IDictionary<string, string> env)
        {
            ProcessStartInfo psi = new ProcessStartInfo(exe, Join(args));
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.EnvironmentVariables["RCLONE_CONFIG"] = Paths.RcloneConf;
            if (env != null)
                foreach (KeyValuePair<string, string> kv in env) psi.EnvironmentVariables[kv.Key] = kv.Value;
            return psi;
        }

        public static RunResult Run(string exe, IEnumerable<string> args, IDictionary<string, string> env,
            string stdin, int timeoutMs)
        {
            ProcessStartInfo psi = Psi(exe, args, env);
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.RedirectStandardInput = true;
            psi.StandardOutputEncoding = Encoding.UTF8;
            psi.StandardErrorEncoding = Encoding.UTF8;
            StringBuilder so = new StringBuilder(), se = new StringBuilder();
            using (Process p = new Process())
            {
                p.StartInfo = psi;
                p.OutputDataReceived += delegate(object s, DataReceivedEventArgs e) { if (e.Data != null) lock (so) so.AppendLine(e.Data); };
                p.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e) { if (e.Data != null) lock (se) se.AppendLine(e.Data); };
                p.Start();
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                if (stdin != null)
                {
                    // Raw UTF-8 bytes: the default stdin encoding would mangle non-ASCII passwords.
                    byte[] b = Encoding.UTF8.GetBytes(stdin);
                    p.StandardInput.BaseStream.Write(b, 0, b.Length);
                }
                p.StandardInput.Close();
                RunResult r = new RunResult();
                if (!p.WaitForExit(timeoutMs))
                {
                    try { p.Kill(); } catch (Exception) { }
                    r.ExitCode = -1;
                    r.Out = "";
                    r.Err = "Timed out.";
                    return r;
                }
                p.WaitForExit(); // flush async readers
                r.ExitCode = p.ExitCode;
                lock (so) r.Out = so.ToString();
                lock (se) r.Err = se.ToString();
                return r;
            }
        }

        /// <summary>rclone wants passwords in its reversible "obscured" form.</summary>
        public static string Obscure(string exe, string password)
        {
            RunResult r = Run(exe, new string[] { "obscure", "-" }, null, password + "\n", 15000);
            string o = r.Out.Trim();
            if (r.ExitCode != 0 || o.Length == 0) throw new Exception("Could not prepare the password: " + r.Err.Trim());
            return o;
        }

        /// <summary>Describes the remote entirely through environment variables: nothing secret on the command line or on disk.</summary>
        public static Dictionary<string, string> RemoteEnv(DriveConfig d, string exe)
        {
            Dictionary<string, string> env = new Dictionary<string, string>();
            string p = "RCLONE_CONFIG_" + d.RemoteName.ToUpperInvariant() + "_";
            string password = Secret.Unprotect(d.PasswordEnc);
            string user = (d.User ?? "").Trim();
            string host = (d.Address ?? "").Trim();
            env[p + "TYPE"] = d.Protocol;
            switch (d.Protocol)
            {
                case "webdav":
                    env[p + "URL"] = host;
                    env[p + "VENDOR"] = string.IsNullOrEmpty(d.Vendor) ? "other" : d.Vendor;
                    break;
                case "sftp":
                    env[p + "HOST"] = host;
                    if (d.Port > 0) env[p + "PORT"] = d.Port.ToString();
                    if (!string.IsNullOrEmpty(d.KeyFile)) env[p + "KEY_FILE"] = d.KeyFile;
                    break;
                case "ftp":
                    env[p + "HOST"] = host;
                    if (d.Port > 0) env[p + "PORT"] = d.Port.ToString();
                    if (d.FtpTls == "explicit") env[p + "EXPLICIT_TLS"] = "true";
                    if (d.FtpTls == "implicit") env[p + "TLS"] = "true";
                    break;
                default:
                    throw new Exception("Unsupported connection type: " + d.Protocol);
            }
            if (user.Length > 0) env[p + "USER"] = user;
            if (password.Length > 0) env[p + "PASS"] = Obscure(exe, password);
            return env;
        }

        public static string RemoteSpec(DriveConfig d)
        {
            string path = d.Protocol == "webdav" ? "" : (d.RemotePath ?? "").Trim();
            return d.RemoteName + ":" + path;
        }

        /// <summary>Reduces rclone's log output to the part a person wants to read.</summary>
        public static string Friendly(string text)
        {
            string last = null;
            foreach (string raw in (text ?? "").Split('\n'))
            {
                string line = raw.Trim();
                if (line.Length == 0) continue;
                last = line;
            }
            if (last == null) return "Unknown error.";
            // Drop the "2026/01/01 10:00:00 LEVEL : " prefix of rclone log lines.
            last = System.Text.RegularExpressions.Regex.Replace(
                last, @"^\d{4}/\d\d/\d\d \d\d:\d\d:\d\d\s+[A-Z]+\s*:\s*", "");
            string low = last.ToLowerInvariant();
            if (low.Contains("cgofuse: cannot find winfsp") || low.Contains("cannot find winfsp"))
                return "WinFsp is not installed.";
            if (low.Contains("401") || low.Contains("unable to authenticate") || low.Contains("530 ") || low.Contains("login incorrect"))
                return "Wrong user name or password. (" + last + ")";
            if (low.Contains("x509") || low.Contains("certificate"))
                return "The NAS certificate is not trusted. Tick \"Allow self-signed certificate\" if this is your own NAS. (" + last + ")";
            if (low.Contains("no such host") || low.Contains("connection refused") || low.Contains("i/o timeout") || low.Contains("actively refused"))
                return "Could not reach the NAS. Check the address and port. (" + last + ")";
            return last;
        }

        static void AddCommon(List<string> args, DriveConfig d)
        {
            if (d.AllowSelfSigned && (d.Protocol == "webdav" || d.Protocol == "ftp")) args.Add("--no-check-certificate");
        }

        /// <summary>Lists the top folder once. Returns null on success, else an error message.</summary>
        public static string Test(DriveConfig d)
        {
            string exe = Deps.FindRclone();
            if (exe == null) return "rclone is not installed yet.";
            List<string> args = new List<string>(new string[] {
                "lsf", RemoteSpec(d), "--max-depth", "1",
                "--contimeout", "8s", "--timeout", "15s", "--retries", "1", "--low-level-retries", "1" });
            AddCommon(args, d);
            RunResult r = Run(exe, args, RemoteEnv(d, exe), null, 40000);
            return r.ExitCode == 0 ? null : Friendly(r.Err);
        }

        public static List<string> MountArgs(DriveConfig d, int rcPort, string logFile)
        {
            StringBuilder label = new StringBuilder();
            foreach (char c in d.Name ?? "")
                label.Append(char.IsLetterOrDigit(c) || c == '-' || c == '.' ? c : '_');
            if (label.Length == 0) label.Append("drive");

            List<string> a = new List<string>();
            a.Add("mount");
            a.Add(RemoteSpec(d));
            a.Add(d.Letter + ":");
            // Appears in Explorer as a network drive named after the connection.
            a.Add("--volname"); a.Add("\\\\NasDrive-" + d.Letter + "\\" + label);
            // Speed: files and folder listings are cached locally, reads are buffered ahead.
            a.Add("--vfs-cache-mode"); a.Add("full");
            a.Add("--vfs-cache-max-size"); a.Add(Math.Max(1, d.CacheGb) + "G");
            a.Add("--vfs-cache-max-age"); a.Add("72h");
            a.Add("--vfs-read-ahead"); a.Add("128M");
            a.Add("--buffer-size"); a.Add("32M");
            a.Add("--dir-cache-time"); a.Add("5m");
            a.Add("--vfs-fast-fingerprint");
            a.Add("--cache-dir"); a.Add(Path.Combine(Paths.Cache, d.Id));
            a.Add("--log-file"); a.Add(logFile);
            a.Add("--log-level"); a.Add("NOTICE");
            // Local-only control port (password protected) for clean shutdown, refresh and upload status.
            a.Add("--rc");
            a.Add("--rc-addr"); a.Add("127.0.0.1:" + rcPort);
            if (d.ReadOnly) a.Add("--read-only");
            AddCommon(a, d);
            return a;
        }
    }

    public enum DriveStatus { Disconnected, Connecting, Connected, Error }

    public class MountState
    {
        public DriveStatus Status;
        public string Error;
        public Process Proc;
        public int RcPort;
        public string RcUser;
        public string RcPass;
        /// <summary>The user wants this drive up; used for automatic reconnects.</summary>
        public bool Want;
        public bool EverConnected;
        public int Failures;
        public DateTime NextRetry;
    }

    public class MountManager
    {
        readonly Dictionary<string, MountState> states = new Dictionary<string, MountState>();

        /// <summary>Raised on arbitrary threads whenever any drive changes state.</summary>
        public event Action Changed;

        void Raise()
        {
            Action h = Changed;
            if (h != null) h();
        }

        public MountState Get(string id)
        {
            lock (states)
            {
                MountState s;
                if (!states.TryGetValue(id, out s))
                {
                    s = new MountState();
                    states[id] = s;
                }
                return s;
            }
        }

        public void Forget(string id)
        {
            lock (states) states.Remove(id);
        }

        public static bool LetterInUse(string letter)
        {
            foreach (string l in Environment.GetLogicalDrives())
                if (l.StartsWith(letter, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        /// <summary>Blocking; call from a background thread.</summary>
        public void Connect(DriveConfig d, bool manual)
        {
            MountState s = Get(d.Id);
            lock (s)
            {
                if (s.Status == DriveStatus.Connecting || s.Status == DriveStatus.Connected) return;
                s.Status = DriveStatus.Connecting;
                s.Error = null;
                s.Want = true;
                if (manual) s.Failures = 0;
            }
            Raise();

            string err = null;
            try
            {
                if (d.IsNative) SmbNative.Connect(d);
                else ConnectRclone(d, s);
            }
            catch (Exception ex) { err = ex.Message; }

            bool cancelled;
            lock (s)
            {
                cancelled = !s.Want;
                if (cancelled)
                {
                    s.Status = DriveStatus.Disconnected;
                    s.Error = null;
                }
                else if (err == null)
                {
                    s.Status = DriveStatus.Connected;
                    s.Failures = 0;
                    s.EverConnected = true;
                }
                else
                {
                    s.Status = DriveStatus.Error;
                    s.Error = err;
                    s.Failures++;
                    // A failed first attempt made by hand is reported, not retried behind the user's back.
                    if (manual && !s.EverConnected) s.Want = false;
                    s.NextRetry = DateTime.UtcNow.AddSeconds(Math.Min(300, 30 * Math.Pow(2, s.Failures - 1)));
                }
            }
            if (cancelled && err == null) Teardown(d, s); // disconnected while we were still connecting
            Raise();
        }

        void ConnectRclone(DriveConfig d, MountState s)
        {
            string exe = Deps.FindRclone();
            if (exe == null) throw new Exception("rclone is not installed yet.");
            if (!Deps.HasWinFsp()) throw new Exception("WinFsp is not installed.");
            if (LetterInUse(d.Letter)) throw new Exception("Drive letter " + d.Letter + ": is already in use.");

            Paths.Ensure();
            string log = Path.Combine(Paths.Logs, d.Id + ".log");
            try { File.Delete(log); } catch (Exception) { }

            TcpListener probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            int port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();

            Dictionary<string, string> env = Rclone.RemoteEnv(d, exe);
            string rcUser = "nasdrive";
            string rcPass = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
            env["RCLONE_RC_USER"] = rcUser;
            env["RCLONE_RC_PASS"] = rcPass;

            Process p = Process.Start(Rclone.Psi(exe, Rclone.MountArgs(d, port, log), env));
            Job.Add(p);
            lock (s)
            {
                s.Proc = p;
                s.RcPort = port;
                s.RcUser = rcUser;
                s.RcPass = rcPass;
            }

            string root = d.Letter + ":\\";
            for (int i = 0; i < 120; i++)
            {
                if (p.HasExited) throw new Exception(Rclone.Friendly(ReadTail(log)));
                if (Directory.Exists(root))
                {
                    try
                    {
                        // Some servers only reject bad credentials on the first listing.
                        Directory.GetFileSystemEntries(root);
                        return;
                    }
                    catch (Exception)
                    {
                        string tail = ReadTail(log);
                        Kill(p);
                        throw new Exception(Rclone.Friendly(tail));
                    }
                }
                Thread.Sleep(250);
            }
            Kill(p);
            throw new Exception("Timed out waiting for the drive to appear.");
        }

        static void Kill(Process p)
        {
            try { if (!p.HasExited) p.Kill(); } catch (Exception) { }
        }

        static string ReadTail(string file)
        {
            try
            {
                using (FileStream fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    if (fs.Length > 8192) fs.Seek(-8192, SeekOrigin.End);
                    using (StreamReader sr = new StreamReader(fs, Encoding.UTF8)) return sr.ReadToEnd();
                }
            }
            catch (Exception) { return ""; }
        }

        string Rc(MountState s, string path, int timeoutMs)
        {
            int port; string user, pass;
            lock (s) { port = s.RcPort; user = s.RcUser; pass = s.RcPass; }
            HttpWebRequest r = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:" + port + "/" + path);
            r.Method = "POST";
            r.Proxy = null;
            r.Timeout = timeoutMs;
            r.ReadWriteTimeout = timeoutMs;
            r.ContentType = "application/json";
            r.Headers["Authorization"] = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(user + ":" + pass));
            byte[] body = Encoding.UTF8.GetBytes("{}");
            r.ContentLength = body.Length;
            using (Stream st = r.GetRequestStream()) st.Write(body, 0, body.Length);
            using (WebResponse resp = r.GetResponse())
            using (StreamReader sr = new StreamReader(resp.GetResponseStream()))
                return sr.ReadToEnd();
        }

        /// <summary>Files written to the drive that have not finished uploading to the NAS. -1 if unknown.</summary>
        public int PendingUploads(DriveConfig d)
        {
            if (d.IsNative) return 0;
            MountState s = Get(d.Id);
            if (s.Status != DriveStatus.Connected) return 0;
            try
            {
                Dictionary<string, object> o = new JavaScriptSerializer().DeserializeObject(Rc(s, "vfs/stats", 3000)) as Dictionary<string, object>;
                Dictionary<string, object> dc = o["diskCache"] as Dictionary<string, object>;
                return Convert.ToInt32(dc["uploadsInProgress"]) + Convert.ToInt32(dc["uploadsQueued"]);
            }
            catch (Exception) { return -1; }
        }

        /// <summary>Drops cached folder listings so changes made elsewhere show up immediately.</summary>
        public void Refresh(DriveConfig d)
        {
            if (d.IsNative) return;
            MountState s = Get(d.Id);
            if (s.Status != DriveStatus.Connected) return;
            try { Rc(s, "vfs/forget", 5000); } catch (Exception) { }
        }

        void Teardown(DriveConfig d, MountState s)
        {
            if (d.IsNative)
            {
                SmbNative.Disconnect(d);
                return;
            }
            Process p;
            lock (s) { p = s.Proc; s.Proc = null; }
            if (p == null) return;
            try
            {
                if (!p.HasExited)
                {
                    // Ask rclone to unmount cleanly; fall back to killing it.
                    try { Rc(s, "core/quit", 3000); } catch (Exception) { }
                    if (!p.WaitForExit(8000)) Kill(p);
                }
            }
            catch (Exception) { }
            try { p.Dispose(); } catch (Exception) { }
        }

        /// <summary>Blocking; call from a background thread.</summary>
        public void Disconnect(DriveConfig d)
        {
            MountState s = Get(d.Id);
            bool connecting;
            lock (s)
            {
                s.Want = false;
                connecting = s.Status == DriveStatus.Connecting;
            }
            if (connecting)
            {
                // Connect() notices Want == false and cleans up; just stop the helper so it returns promptly.
                Process p;
                lock (s) p = s.Proc;
                if (p != null) Kill(p);
                return;
            }
            Teardown(d, s);
            lock (s)
            {
                s.Status = DriveStatus.Disconnected;
                s.Error = null;
            }
            Raise();
        }

        /// <summary>Cheap periodic check: notices dropped mounts and returns drives that are due for a reconnect.</summary>
        public List<DriveConfig> Tick(List<DriveConfig> drives)
        {
            List<DriveConfig> retry = new List<DriveConfig>();
            bool changed = false;
            foreach (DriveConfig d in drives)
            {
                MountState s = Get(d.Id);
                lock (s)
                {
                    if (s.Status == DriveStatus.Connected && !d.IsNative && s.Proc != null && s.Proc.HasExited)
                    {
                        s.Status = DriveStatus.Error;
                        s.Error = "Connection lost. Reconnecting...";
                        s.Failures = 1;
                        s.NextRetry = DateTime.UtcNow.AddSeconds(10);
                        changed = true;
                    }
                    // Retry forever after a drop, but only a few times if it never worked
                    // (a wrong password must not hammer the NAS and lock the account).
                    if (s.Want && s.Status == DriveStatus.Error && DateTime.UtcNow >= s.NextRetry &&
                        (s.EverConnected || s.Failures <= 3))
                        retry.Add(d);
                }
            }
            if (changed) Raise();
            return retry;
        }
    }
}
