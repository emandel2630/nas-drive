using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;

namespace NasDrive
{
    public class FileEntry
    {
        public string Name;
        public long Size;
        /// <summary>Last write time, UTC ticks.</summary>
        public long Time;
        public uint Attributes;
        public uint ReparseTag;

        public bool IsDir { get { return (Attributes & 0x10) != 0; } }
        /// <summary>Symbolic link, junction, or a Linux link, socket or device. Cloud placeholders are not links.</summary>
        public bool IsLink
        {
            get
            {
                return (Attributes & 0x400) != 0 && (ReparseTag == 0xA000000C || ReparseTag == 0xA0000003 ||
                    ReparseTag == 0xA000001D || ReparseTag >= 0x80000023 && ReparseTag <= 0x80000026);
            }
        }
        /// <summary>OneDrive and similar: reading the file would download it.</summary>
        public bool IsCloudOnly { get { return (Attributes & (0x400000 | 0x1000)) != 0; } }

        public bool SameAs(FileEntry o)
        {
            // Two seconds of slack: some servers store coarser times than NTFS.
            return o != null && Size == o.Size && Math.Abs(Time - o.Time) <= 2 * TimeSpan.TicksPerSecond;
        }
    }

    /// <summary>File calls that work past 260 characters and report every failure, including a listing cut short.</summary>
    public static class Fs
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct FindData
        {
            public uint Attributes;
            public uint CreateLow, CreateHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
            public uint SizeHigh, SizeLow;
            public uint Reserved0, Reserved1;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Name;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string ShortName;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct AttributeData
        {
            public uint Attributes;
            public uint CreateLow, CreateHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
            public uint SizeHigh, SizeLow;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr FindFirstFileEx(string path, int level, out FindData data, int op, IntPtr filter, int flags);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool FindNextFile(IntPtr h, out FindData data);
        [DllImport("kernel32.dll")]
        static extern bool FindClose(IntPtr h);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool GetFileAttributesEx(string path, int level, out AttributeData data);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool SetFileAttributes(string path, uint attributes);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool CopyFileEx(string from, string to, IntPtr progress, IntPtr data, ref int cancel, int flags);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool MoveFileEx(string from, string to, int flags);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool CreateDirectory(string path, IntPtr security);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool RemoveDirectory(string path);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool DeleteFile(string path);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool GetDiskFreeSpaceEx(string path, out ulong available, out ulong total, out ulong free);

        public static string Long(string p)
        {
            if (p.StartsWith(@"\\?\")) return p;
            return p.StartsWith(@"\\") ? @"\\?\UNC\" + p.Substring(2) : @"\\?\" + p;
        }

        public static string Join(string root, string rel)
        {
            if (string.IsNullOrEmpty(rel)) return root;
            return root.EndsWith("\\") ? root + rel : root + "\\" + rel;
        }

        public static string Parent(string p)
        {
            int i = p.LastIndexOf('\\');
            return i < 0 ? "" : p.Substring(0, i);
        }

        static Exception Error(string path)
        {
            return new IOException(new Win32Exception(Marshal.GetLastWin32Error()).Message);
        }

        static long Ticks(uint high, uint low)
        {
            long t = ((long)high << 32) | low;
            try { return DateTime.FromFileTimeUtc(t).Ticks; } catch (ArgumentOutOfRangeException) { return 0; }
        }

        /// <summary>Lists one folder. Throws if any part of the listing fails, so a partial list is never trusted.</summary>
        public static List<FileEntry> List(string dir)
        {
            List<FileEntry> r = new List<FileEntry>();
            FindData d;
            IntPtr h = FindFirstFileEx(Long(Join(dir, "*")), 1, out d, 0, IntPtr.Zero, 2);
            if (h == new IntPtr(-1))
            {
                if (Marshal.GetLastWin32Error() == 2) return r; // empty drive root
                throw Error(dir);
            }
            try
            {
                while (true)
                {
                    if (d.Name != "." && d.Name != "..")
                    {
                        FileEntry e = new FileEntry();
                        e.Name = d.Name;
                        e.Attributes = d.Attributes;
                        e.ReparseTag = d.Reserved0;
                        e.Size = ((long)d.SizeHigh << 32) | d.SizeLow;
                        e.Time = Ticks(d.WriteHigh, d.WriteLow);
                        r.Add(e);
                    }
                    if (FindNextFile(h, out d)) continue;
                    if (Marshal.GetLastWin32Error() != 18) throw Error(dir);
                    return r;
                }
            }
            finally { FindClose(h); }
        }

        /// <summary>Null when nothing exists there; throws when that cannot be determined.</summary>
        public static FileEntry Stat(string path)
        {
            AttributeData d;
            if (!GetFileAttributesEx(Long(path), 0, out d))
            {
                int code = Marshal.GetLastWin32Error();
                if (code == 2 || code == 3) return null;
                throw Error(path);
            }
            FileEntry e = new FileEntry();
            e.Attributes = d.Attributes;
            e.Size = ((long)d.SizeHigh << 32) | d.SizeLow;
            e.Time = Ticks(d.WriteHigh, d.WriteLow);
            return e;
        }

        public static bool DirExists(string path)
        {
            FileEntry e = Stat(path);
            return e != null && e.IsDir;
        }

        public static void MakeDir(string path)
        {
            if (CreateDirectory(Long(path), IntPtr.Zero)) return;
            int code = Marshal.GetLastWin32Error();
            if (code == 183 && DirExists(path)) return;
            string parent = Parent(path);
            if (code != 3 || parent.Length < 3) throw new IOException(new Win32Exception(code).Message);
            MakeDir(parent);
            if (!CreateDirectory(Long(path), IntPtr.Zero) && !DirExists(path)) throw Error(path);
        }

        public static void Copy(string from, string to, ref int cancel)
        {
            // 1: never overwrite; 8: allow encrypted files to be copied to a disk without encryption.
            if (!CopyFileEx(Long(from), Long(to), IntPtr.Zero, IntPtr.Zero, ref cancel, 1 | 8)) throw Error(from);
        }

        public static void Move(string from, string to, bool replace)
        {
            if (replace) ClearReadOnly(to);
            if (!MoveFileEx(Long(from), Long(to), (replace ? 1 : 0) | 2 | 8)) throw Error(from);
        }

        static void ClearReadOnly(string path)
        {
            FileEntry e = Stat(path);
            if (e != null && (e.Attributes & 1) != 0) SetFileAttributes(Long(path), 0x80);
        }

        public static void Delete(string file)
        {
            ClearReadOnly(file);
            if (!DeleteFile(Long(file))) throw Error(file);
        }

        /// <summary>Removes a folder only if it is empty.</summary>
        public static bool RemoveEmptyDir(string dir)
        {
            return RemoveDirectory(Long(dir));
        }

        /// <summary>Permanently deletes a folder. Links are removed, never followed.</summary>
        public static void DeleteTree(string dir)
        {
            foreach (FileEntry e in List(dir))
            {
                string p = Join(dir, e.Name);
                if (e.IsDir && !e.IsLink) DeleteTree(p);
                else if (e.IsDir) RemoveDirectory(Long(p));
                else Delete(p);
            }
            if (!RemoveDirectory(Long(dir))) throw Error(dir);
        }

        public static long FreeSpace(string dir)
        {
            ulong a, t, f;
            return GetDiskFreeSpaceEx(Long(dir) + "\\", out a, out t, out f) ? (long)Math.Min(a, long.MaxValue) : long.MaxValue;
        }

        public static string ReadText(string path)
        {
            // Only used for git's tiny marker files.
            if (path.Length < 250) return File.ReadAllText(path);
            string tmp = Path.GetTempFileName();
            try
            {
                int cancel = 0;
                File.Delete(tmp);
                Copy(path, tmp, ref cancel);
                return File.ReadAllText(tmp);
            }
            finally { try { File.Delete(tmp); } catch (Exception) { } }
        }

        public static string SizeText(long n)
        {
            if (n < 1024) return n + " B";
            string[] u = { "KB", "MB", "GB", "TB" };
            double v = n / 1024.0;
            int i = 0;
            while (v >= 1024 && i < u.Length - 1) { v /= 1024; i++; }
            return v.ToString(v < 10 ? "0.0" : "0") + " " + u[i];
        }
    }

    /// <summary>
    /// Where removed files wait for 30 days: "_Removed by NasDrive\2026-01-31\name\..." on the same drive,
    /// so that setting something aside is an instant rename.
    /// </summary>
    public static class Holding
    {
        public const string FolderName = "_Removed by NasDrive";
        public const int KeepDays = 30;

        public static string LocalRoot { get { return Path.Combine(Paths.Root, "removed"); } }

        public static void SetAside(string path, string holdingRoot, string label, string rel)
        {
            string target = Fs.Join(Fs.Join(Fs.Join(holdingRoot, DateTime.Now.ToString("yyyy-MM-dd")), label), rel);
            Fs.MakeDir(Fs.Parent(target));
            string free = target;
            for (int i = 2; Fs.Stat(free) != null; i++) free = target + " (" + i + ")";
            Fs.Move(path, free, false);
        }

        public static void Purge(string holdingRoot)
        {
            if (!Fs.DirExists(holdingRoot)) return;
            foreach (FileEntry e in Fs.List(holdingRoot))
            {
                DateTime day;
                if (!e.IsDir || e.IsLink || !DateTime.TryParseExact(e.Name, "yyyy-MM-dd", null,
                    System.Globalization.DateTimeStyles.None, out day)) continue;
                if ((DateTime.Now.Date - day).TotalDays > KeepDays) Fs.DeleteTree(Fs.Join(holdingRoot, e.Name));
            }
        }
    }
}
