using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace NasDrive
{
    public class DriveConfig
    {
        public string Id { get; set; }
        public string Name { get; set; }
        /// <summary>smb | webdav | sftp | ftp</summary>
        public string Protocol { get; set; }
        /// <summary>smb: \\host\share[\folder]; webdav: full URL; sftp/ftp: host name or IP.</summary>
        public string Address { get; set; }
        public int Port { get; set; }
        public string RemotePath { get; set; }
        public string User { get; set; }
        public string PasswordEnc { get; set; }
        public string KeyFile { get; set; }
        public string Vendor { get; set; }
        /// <summary>none | explicit | implicit</summary>
        public string FtpTls { get; set; }
        public bool AllowSelfSigned { get; set; }
        public string Letter { get; set; }
        public bool AutoConnect { get; set; }
        public bool ReadOnly { get; set; }
        public int CacheGb { get; set; }
        /// <summary>Also mount the drive inside running WSL distributions.</summary>
        public bool InWsl { get; set; }

        public DriveConfig()
        {
            Id = Guid.NewGuid().ToString("N");
            Protocol = "smb";
            Vendor = "other";
            FtpTls = "none";
            AutoConnect = true;
            CacheGb = 10;
            InWsl = true;
        }

        public bool IsNative { get { return Protocol == "smb"; } }

        /// <summary>rclone remote name; unique per drive so VFS caches never mix.</summary>
        public string RemoteName { get { return "nd" + Id.Substring(0, 8); } }

        public string ProtocolLabel
        {
            get
            {
                switch (Protocol)
                {
                    case "smb": return "SMB";
                    case "webdav": return "WebDAV";
                    case "sftp": return "SFTP";
                    case "ftp": return "FTP";
                    default: return Protocol;
                }
            }
        }

        public string DisplayAddress
        {
            get
            {
                if (Protocol == "sftp" || Protocol == "ftp")
                {
                    string a = Address + (Port > 0 ? ":" + Port : "");
                    string p = (RemotePath ?? "").Trim();
                    if (p.Length > 0) a += (p.StartsWith("/") ? "" : "/") + p;
                    return a;
                }
                return Address;
            }
        }
    }

    public class AppConfig
    {
        public List<DriveConfig> Drives { get; set; }
        public List<SyncJob> Syncs { get; set; }
        /// <summary>The top-level folders to sort things into; null for the built-in set.</summary>
        public List<string> NasFolders { get; set; }
        public AppConfig() { Drives = new List<DriveConfig>(); Syncs = new List<SyncJob>(); }
    }

    public static class Paths
    {
        /// <summary>For testing: a second copy with its own settings, apart from the installed one.</summary>
        static readonly string TestHome = Environment.GetEnvironmentVariable("NASDRIVE_HOME");
        public static readonly string Root = string.IsNullOrEmpty(TestHome) ? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NasDrive") : TestHome;
        /// <summary>Added to system-wide names so that such a copy does not talk to the installed one.</summary>
        public static readonly string Instance = string.IsNullOrEmpty(TestHome) ? "" : "." + (uint)TestHome.ToLowerInvariant().GetHashCode();
        public static readonly string Bin = Path.Combine(Root, "bin");
        public static readonly string Cache = Path.Combine(Root, "cache");
        public static readonly string Logs = Path.Combine(Root, "logs");
        public static readonly string ConfigFile = Path.Combine(Root, "drives.json");
        public static readonly string RcloneConf = Path.Combine(Root, "rclone.conf");

        public static void Ensure()
        {
            Directory.CreateDirectory(Root);
            Directory.CreateDirectory(Bin);
            Directory.CreateDirectory(Cache);
            Directory.CreateDirectory(Logs);
            // rclone is pointed at this (empty) file so it never touches the user's own rclone config.
            if (!File.Exists(RcloneConf)) File.WriteAllText(RcloneConf, "");
        }
    }

    public static class Store
    {
        public static AppConfig Load()
        {
            try
            {
                if (File.Exists(Paths.ConfigFile))
                {
                    AppConfig c = new JavaScriptSerializer().Deserialize<AppConfig>(File.ReadAllText(Paths.ConfigFile));
                    if (c != null)
                    {
                        if (c.Drives == null) c.Drives = new List<DriveConfig>();
                        if (c.Syncs == null) c.Syncs = new List<SyncJob>();
                        Organizer.Use(c.NasFolders);
                        return c;
                    }
                }
            }
            catch (Exception)
            {
                // Keep the unreadable file around rather than silently overwriting it.
                try { File.Copy(Paths.ConfigFile, Paths.ConfigFile + ".bad", true); } catch (Exception) { }
            }
            return new AppConfig();
        }

        public static void Save(AppConfig c)
        {
            Paths.Ensure();
            string tmp = Paths.ConfigFile + ".tmp";
            File.WriteAllText(tmp, new JavaScriptSerializer().Serialize(c));
            if (File.Exists(Paths.ConfigFile)) File.Replace(tmp, Paths.ConfigFile, null);
            else File.Move(tmp, Paths.ConfigFile);
        }
    }

    /// <summary>Passwords are stored encrypted with Windows DPAPI (current user only).</summary>
    public static class Secret
    {
        public static string Protect(string plain)
        {
            if (string.IsNullOrEmpty(plain)) return "";
            return Convert.ToBase64String(ProtectedData.Protect(
                Encoding.UTF8.GetBytes(plain), null, DataProtectionScope.CurrentUser));
        }

        public static string Unprotect(string enc)
        {
            if (string.IsNullOrEmpty(enc)) return "";
            try
            {
                return Encoding.UTF8.GetString(ProtectedData.Unprotect(
                    Convert.FromBase64String(enc), null, DataProtectionScope.CurrentUser));
            }
            catch (Exception) { return ""; }
        }
    }

    /// <summary>Job object that kills child rclone processes if this app dies, so no orphaned mounts.</summary>
    public static class Job
    {
        [StructLayout(LayoutKind.Sequential)]
        struct BasicLimits
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct IoCounters
        {
            public ulong A, B, C, D, E, F;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct ExtendedLimits
        {
            public BasicLimits Basic;
            public IoCounters Io;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr CreateJobObject(IntPtr attrs, string name);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint len);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

        static IntPtr handle = IntPtr.Zero;
        static readonly object gate = new object();

        public static void Add(Process p)
        {
            try
            {
                lock (gate)
                {
                    if (handle == IntPtr.Zero)
                    {
                        handle = CreateJobObject(IntPtr.Zero, null);
                        ExtendedLimits info = new ExtendedLimits();
                        info.Basic.LimitFlags = 0x2000; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                        int len = Marshal.SizeOf(typeof(ExtendedLimits));
                        IntPtr mem = Marshal.AllocHGlobal(len);
                        try
                        {
                            Marshal.StructureToPtr(info, mem, false);
                            SetInformationJobObject(handle, 9, mem, (uint)len);
                        }
                        finally { Marshal.FreeHGlobal(mem); }
                    }
                }
                AssignProcessToJobObject(handle, p.Handle);
            }
            catch (Exception) { }
        }
    }

    /// <summary>Windows' own SMB client: the fastest way to reach a NAS share on the local network.</summary>
    public static class SmbNative
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        class NetResource
        {
            public int Scope;
            public int Type;
            public int DisplayType;
            public int Usage;
            public string LocalName;
            public string RemoteName;
            public string Comment;
            public string Provider;
        }

        [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
        static extern int WNetAddConnection2(NetResource res, string password, string user, int flags);
        [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
        static extern int WNetCancelConnection2(string name, int flags, bool force);
        [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
        static extern int WNetGetConnection(string localName, StringBuilder remoteName, ref int length);

        /// <summary>Turns "nas/share", "smb://nas/share" or "\\nas\share" into "\\nas\share". Null if invalid.</summary>
        public static string Normalize(string address)
        {
            string a = (address ?? "").Trim();
            if (a.StartsWith("smb:", StringComparison.OrdinalIgnoreCase)) a = a.Substring(4);
            a = a.Replace('/', '\\').Trim('\\');
            string[] parts = a.Split(new char[] { '\\' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) return null;
            return "\\\\" + string.Join("\\", parts);
        }

        public static string CurrentRemote(string letter)
        {
            StringBuilder sb = new StringBuilder(1024);
            int len = sb.Capacity;
            return WNetGetConnection(letter + ":", sb, ref len) == 0 ? sb.ToString() : null;
        }

        static string Describe(int code)
        {
            string msg = new Win32Exception(code).Message;
            if (code == 1219)
                msg += " (Windows is already connected to this NAS with a different user name. " +
                       "Disconnect the other connection, or use the same account.)";
            if (code == 53 || code == 67) msg += " (Check the NAS name/IP and share name.)";
            return msg;
        }

        static int Add(string local, string unc, string user, string password)
        {
            NetResource r = new NetResource();
            r.Type = 1; // RESOURCETYPE_DISK
            r.LocalName = local;
            r.RemoteName = unc;
            bool creds = !string.IsNullOrEmpty(user);
            return WNetAddConnection2(r, creds ? password : null, creds ? user : null, 0);
        }

        public static void Connect(DriveConfig d)
        {
            string unc = Normalize(d.Address);
            if (unc == null) throw new Exception("The address must look like \\\\nas\\share.");
            string existing = CurrentRemote(d.Letter);
            if (existing != null)
            {
                if (string.Equals(existing.TrimEnd('\\'), unc, StringComparison.OrdinalIgnoreCase)) return;
                throw new Exception("Drive letter " + d.Letter + ": is already in use.");
            }
            int rc = Add(d.Letter + ":", unc, d.User, Secret.Unprotect(d.PasswordEnc));
            if (rc != 0) throw new Exception(Describe(rc));
        }

        public static void Disconnect(DriveConfig d)
        {
            WNetCancelConnection2(d.Letter + ":", 0, true);
        }

        /// <summary>Returns null when the share is reachable with these credentials, else an error message.</summary>
        public static string Test(DriveConfig d)
        {
            string unc = Normalize(d.Address);
            if (unc == null) return "The address must look like \\\\nas\\share.";
            int rc = Add(null, unc, d.User, Secret.Unprotect(d.PasswordEnc));
            // 487: this kind of share cannot be connected without a drive letter; just try to open it.
            if (rc != 0 && rc != 487) return Describe(rc);
            bool ok = Directory.Exists(unc);
            if (rc == 0) WNetCancelConnection2(unc, 0, false); // only drops the letter-less connection made above
            return ok ? null : "Connected, but the folder could not be opened.";
        }
    }
}
