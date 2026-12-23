// Engine smoke test (no UI). Serves a temp folder over WebDAV/SFTP/FTP with rclone itself and
// exercises the same code paths the app uses. Run with tests\smoke.cmd.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using NasDrive;

static class Smoke
{
    static int failed;

    static void Check(string what, bool ok, string detail)
    {
        if (!ok) failed++;
        Console.WriteLine((ok ? "PASS  " : "FAIL  ") + what + (string.IsNullOrEmpty(detail) ? "" : "  -> " + detail));
    }

    static int FreePort()
    {
        TcpListener l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int p = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return p;
    }

    static void WaitPort(int port)
    {
        for (int i = 0; i < 100; i++)
        {
            try { using (TcpClient c = new TcpClient()) { c.Connect(IPAddress.Loopback, port); return; } }
            catch (Exception) { Thread.Sleep(100); }
        }
    }

    static Process Serve(string exe, string kind, string dir, int port, string user, string pass, params string[] extra)
    {
        List<string> a = new List<string>(new string[] { "serve", kind, dir, "--addr", "127.0.0.1:" + port, "--user", user, "--pass", pass });
        a.AddRange(extra);
        Process p = Process.Start(Rclone.Psi(exe, a, null));
        Job.Add(p);
        WaitPort(port);
        return p;
    }

    static DriveConfig Drive(string proto, string address, int port, string user, string pass)
    {
        DriveConfig d = new DriveConfig();
        d.Name = "Test " + proto;
        d.Protocol = proto;
        d.Address = address;
        d.Port = port;
        d.User = user;
        d.PasswordEnc = Secret.Protect(pass);
        d.Letter = "Q";
        return d;
    }

    static int Main(string[] argv)
    {
        Paths.Ensure();
        if (Deps.FindRclone() == null)
        {
            Console.WriteLine("Downloading rclone...");
            Deps.DownloadRclone();
        }
        string exe = Deps.FindRclone();
        Check("rclone available", exe != null, exe);
        Console.WriteLine("INFO  WinFsp installed: " + Deps.HasWinFsp());

        const string Pass = "p\u00e4ss \"w\u00f6rd\" 1";
        Check("password encrypt/decrypt round trip", Secret.Unprotect(Secret.Protect(Pass)) == Pass, null);

        string obscured = Rclone.Obscure(exe, Pass);
        RunResult rev = Rclone.Run(exe, new string[] { "reveal", obscured }, null, null, 15000);
        Check("obscure keeps non-ASCII passwords intact", rev.Out.Trim() == Pass, rev.Out.Trim());

        string dir = Path.Combine(Path.GetTempPath(), "nasdrive-smoke-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "sub"));
        File.WriteAllText(Path.Combine(dir, "hello.txt"), "hi");
        List<Process> servers = new List<Process>();
        try
        {
            int wp = FreePort(), sp = FreePort(), fp = FreePort();
            servers.Add(Serve(exe, "webdav", dir, wp, "user", Pass));
            servers.Add(Serve(exe, "sftp", dir, sp, "user", Pass));
            servers.Add(Serve(exe, "ftp", dir, fp, "user", Pass));

            DriveConfig web = Drive("webdav", "http://127.0.0.1:" + wp + "/", 0, "user", Pass);
            DriveConfig sftp = Drive("sftp", "127.0.0.1", sp, "user", Pass);
            DriveConfig ftp = Drive("ftp", "127.0.0.1", fp, "user", Pass);
            string r;
            r = Rclone.Test(web); Check("webdav: good credentials", r == null, r);
            r = Rclone.Test(sftp); Check("sftp: good credentials", r == null, r);
            r = Rclone.Test(ftp); Check("ftp: good credentials", r == null, r);

            web.PasswordEnc = Secret.Protect("wrong");
            sftp.PasswordEnc = Secret.Protect("wrong");
            ftp.PasswordEnc = Secret.Protect("wrong");
            r = Rclone.Test(web); Check("webdav: wrong password is reported", r != null, r);
            r = Rclone.Test(sftp); Check("sftp: wrong password is reported", r != null, r);
            r = Rclone.Test(ftp); Check("ftp: wrong password is reported", r != null, r);
            web.PasswordEnc = Secret.Protect(Pass);

            DriveConfig dead = Drive("webdav", "http://127.0.0.1:" + FreePort() + "/", 0, "user", Pass);
            r = Rclone.Test(dead); Check("unreachable server is reported", r != null, r);

            // Every mount flag must be accepted by this rclone version.
            string log = Path.Combine(dir, "mount.log");
            RunResult m = Rclone.Run(exe, Rclone.MountArgs(web, FreePort(), log), Rclone.RemoteEnv(web, exe), null, 20000);
            string mlog = (File.Exists(log) ? File.ReadAllText(log) : "") + m.Err;
            if (Deps.HasWinFsp())
                Console.WriteLine("INFO  mount flag check skipped (WinFsp present; covered by the real mount test)");
            else
                Check("mount flags accepted (stops only at missing WinFsp)",
                    mlog.ToLowerInvariant().Contains("winfsp") && !mlog.Contains("unknown flag"), Rclone.Friendly(mlog));

            // Control channel: upload counter and clean shutdown, against a VFS-backed serve of the remote.
            MountManager mgr = new MountManager();
            int rcPort = FreePort();
            Dictionary<string, string> env = Rclone.RemoteEnv(web, exe);
            env["RCLONE_RC_USER"] = "nasdrive";
            env["RCLONE_RC_PASS"] = "secret";
            Process vfs = Process.Start(Rclone.Psi(exe, new string[] {
                "serve", "http", Rclone.RemoteSpec(web), "--addr", "127.0.0.1:" + FreePort(),
                "--vfs-cache-mode", "full", "--cache-dir", Path.Combine(dir, "cache"),
                "--rc", "--rc-addr", "127.0.0.1:" + rcPort }, env));
            Job.Add(vfs);
            WaitPort(rcPort);
            MountState s = mgr.Get(web.Id);
            s.Proc = vfs; s.RcPort = rcPort; s.RcUser = "nasdrive"; s.RcPass = "secret";
            s.Status = DriveStatus.Connected;
            int pending = mgr.PendingUploads(web);
            Check("control channel: pending upload count", pending == 0, pending.ToString());
            mgr.Refresh(web);
            Stopwatch sw = Stopwatch.StartNew();
            int vfsPid = vfs.Id;
            mgr.Disconnect(web);
            bool gone;
            try { gone = Process.GetProcessById(vfsPid).HasExited; } catch (ArgumentException) { gone = true; }
            Check("control channel: clean shutdown", gone && sw.ElapsedMilliseconds < 7000, sw.ElapsedMilliseconds + " ms");

            if (Deps.HasWinFsp())
            {
                web.Letter = FreeLetter();
                mgr.Connect(web, true);
                MountState ms = mgr.Get(web.Id);
                bool ok = ms.Status == DriveStatus.Connected && File.Exists(web.Letter + ":\\hello.txt");
                Check("real mount on " + web.Letter + ":", ok, ms.Error);
                if (ok)
                {
                    File.WriteAllText(web.Letter + ":\\written.txt", "from the drive");
                    for (int i = 0; i < 100 && !File.Exists(Path.Combine(dir, "written.txt")); i++) Thread.Sleep(200);
                    Check("write through the drive reaches the server", File.Exists(Path.Combine(dir, "written.txt")), null);
                }
                mgr.Disconnect(web);
                Check("unmount", !Directory.Exists(web.Letter + ":\\"), null);
            }
        }
        finally
        {
            foreach (Process p in servers) { try { p.Kill(); } catch (Exception) { } }
            Thread.Sleep(300);
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }

        // Windows-native path, if a network share was given: smoke.exe \\server\share
        if (argv.Length > 0)
        {
            DriveConfig smb = Drive("smb", argv[0], 0, "", "");
            smb.Letter = FreeLetter();
            string t = SmbNative.Test(smb);
            Check("native: test " + argv[0], t == null, t);
            MountManager mgr = new MountManager();
            mgr.Connect(smb, true);
            Check("native: map " + smb.Letter + ":", mgr.Get(smb.Id).Status == DriveStatus.Connected && Directory.Exists(smb.Letter + ":\\"), mgr.Get(smb.Id).Error);
            mgr.Disconnect(smb);
            Check("native: unmap", SmbNative.CurrentRemote(smb.Letter) == null, null);
        }

        Console.WriteLine(failed == 0 ? "ALL PASSED" : failed + " FAILED");
        return failed == 0 ? 0 : 1;
    }

    static string FreeLetter()
    {
        for (char c = 'Q'; c <= 'Y'; c++)
            if (!MountManager.LetterInUse(c.ToString())) return c.ToString();
        throw new Exception("no free drive letter");
    }
}
