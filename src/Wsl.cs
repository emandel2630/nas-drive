using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using Microsoft.Win32;

namespace NasDrive
{
    /// <summary>Linux distributions under WSL: their folders as sync sources, and NAS drives mounted inside them.</summary>
    public static class Wsl
    {
        const string Share = "\\\\wsl.localhost\\";
        const string Key = @"Software\Microsoft\Windows\CurrentVersion\Lxss";

        /// <summary>Installed distributions and their default user ids, the default one first.</summary>
        public static List<KeyValuePair<string, int>> Distros()
        {
            List<KeyValuePair<string, int>> r = new List<KeyValuePair<string, int>>();
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(Key))
            {
                if (k == null) return r;
                string first = k.GetValue("DefaultDistribution") as string;
                foreach (string id in k.GetSubKeyNames())
                    using (RegistryKey d = k.OpenSubKey(id))
                    {
                        string name = d.GetValue("DistributionName") as string;
                        if (name == null || name.StartsWith("docker-desktop")) continue;
                        object uid = d.GetValue("DefaultUid");
                        r.Insert(id == first ? 0 : r.Count, new KeyValuePair<string, int>(name, uid is int ? (int)uid : 0));
                    }
            }
            return r;
        }

        static string Run(string args)
        {
            ProcessStartInfo i = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "wsl.exe"), args);
            i.UseShellExecute = false;
            i.CreateNoWindow = true;
            i.RedirectStandardOutput = true;
            i.StandardOutputEncoding = Encoding.UTF8;
            i.EnvironmentVariables["WSL_UTF8"] = "1";
            using (Process p = Process.Start(i))
            {
                System.Threading.Tasks.Task<string> text = p.StandardOutput.ReadToEndAsync();
                if (!p.WaitForExit(20000)) { try { p.Kill(); } catch (Exception) { } throw new IOException("WSL did not answer."); }
                return p.ExitCode == 0 ? text.Result.Replace("\0", "") : null;
            }
        }

        public static bool IsRunning(string distro)
        {
            string s = Run("-l --running -q") ?? "";
            return Array.Exists(s.Split('\n'), delegate(string l) { return string.Equals(l.Trim(), distro, StringComparison.OrdinalIgnoreCase); });
        }

        public static bool IsWslPath(string path) { return Distro(path) != null; }

        /// <summary>The distribution a \\wsl.localhost path belongs to, or null.</summary>
        public static string Distro(string path)
        {
            if (!path.StartsWith(Share, StringComparison.OrdinalIgnoreCase)) return null;
            string d = path.Substring(Share.Length).Split('\\')[0];
            return d.Length == 0 ? null : d;
        }

        /// <summary>Accepts "/home/me/x", "~/x" and "\\wsl$\..." and returns the Windows spelling. Other paths are unchanged.</summary>
        public static string ToWindows(string path)
        {
            const string OldShare = "\\\\wsl$\\";
            if (path.StartsWith(OldShare, StringComparison.OrdinalIgnoreCase)) return Share + path.Substring(OldShare.Length);
            if (!path.StartsWith("/") && !path.StartsWith("~")) return path;
            List<KeyValuePair<string, int>> d = Distros();
            if (d.Count == 0) return path;
            if (path[0] == '~') return Home(d[0].Key) + path.Substring(1).Replace('/', '\\');
            if (path.Length >= 6 && path.StartsWith("/mnt/") && (path.Length == 6 || path[6] == '/'))
                return char.ToUpperInvariant(path[5]) + ":" + path.Substring(6).Replace('/', '\\');
            return Share + d[0].Key + path.Replace('/', '\\');
        }

        /// <summary>The default user's home folder. Starts the distribution if needed.</summary>
        public static string Home(string distro)
        {
            string h = Run("-d \"" + distro + "\" -e sh -c \"printf %s $HOME\"");
            if (string.IsNullOrEmpty(h) || h[0] != '/') throw new IOException("Could not find the home folder in " + distro + ".");
            return Share + distro + h.Trim().Replace('/', '\\');
        }

        // ---- the NAS inside WSL ---------------------------------------------

        static string Point(string letter) { return "/mnt/" + letter.ToLowerInvariant(); }

        /// <summary>Makes a connected drive visible at /mnt/z in every running distribution that does not have it yet.</summary>
        public static void Mount(string letter)
        {
            string m = Point(letter);
            foreach (KeyValuePair<string, int> d in Distros())
                if (IsRunning(d.Key))
                    // The folder belongs to root, so nothing can be written into it by mistake while the NAS is away.
                    Run("-d \"" + d.Key + "\" -u root -e sh -c \"mountpoint -q " + m + " || { mkdir -p " + m + " && mount -t drvfs " +
                        letter + ": " + m + " -o metadata,uid=" + d.Value + ",gid=" + d.Value + "; }\"");
        }

        public static void Unmount(string letter)
        {
            string m = Point(letter);
            foreach (KeyValuePair<string, int> d in Distros())
                if (IsRunning(d.Key))
                    Run("-d \"" + d.Key + "\" -u root -e sh -c \"mountpoint -q " + m + " && umount -l " + m + " && rmdir " + m + "\"");
        }
    }
}
