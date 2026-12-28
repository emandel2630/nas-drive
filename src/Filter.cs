using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace NasDrive
{
    /// <summary>Knows what is clutter: caches, dependencies, build output, system files and extra git checkouts.</summary>
    public static class Junk
    {
        static HashSet<string> Set(string words)
        {
            return new HashSet<string>(words.Split(' '), StringComparer.OrdinalIgnoreCase);
        }

        static readonly HashSet<string> GitDirs = Set(".git .hg .svn");
        static readonly HashSet<string> DevDirs = Set(
            "node_modules bower_components __pycache__ .venv .tox .nox .mypy_cache .pytest_cache .ruff_cache " +
            ".ipynb_checkpoints .gradle .next .nuxt .turbo .parcel-cache .svelte-kit .angular .vs .terraform " +
            ".cache .dart_tool .nyc_output");
        static readonly HashSet<string> SystemDirs = Set(
            "$RECYCLE.BIN #recycle @eaDir .Spotlight-V100 .fseventsd .Trashes .TemporaryItems");
        static readonly HashSet<string> SystemFiles = Set("Thumbs.db ehthumbs.db desktop.ini .DS_Store");
        static readonly HashSet<string> SystemTypes = Set(".tmp .temp .crdownload .partial");

        public static bool IsVersionControl(string name) { return GitDirs.Contains(name); }

        public static bool IsSystemDir(string name)
        {
            return SystemDirs.Contains(name) || name == "System Volume Information" || name == Holding.FolderName;
        }

        public static bool IsSystemFile(string name)
        {
            return SystemFiles.Contains(name) || SystemTypes.Contains(Extension(name)) ||
                name.StartsWith("~$") || name.StartsWith("._");
        }

        /// <summary>
        /// Folders that tools recreate on demand. Everyday names such as "build" or "bin" only count next to
        /// the project file that produces them, so a personal folder called "build" is kept.
        /// </summary>
        public static bool IsDevDir(string name, List<FileEntry> siblings)
        {
            if (DevDirs.Contains(name)) return true;
            switch (name.ToLowerInvariant())
            {
                case "target": return Has(siblings, "Cargo.toml", "pom.xml");
                case "bin":
                case "obj": return Has(siblings, "*.csproj", "*.vbproj", "*.fsproj");
                case "pods": return Has(siblings, "Podfile");
                case "dist":
                case "build":
                case "out":
                case "coverage":
                    return Has(siblings, "package.json", "pyproject.toml", "setup.py", "build.gradle", "build.gradle.kts");
                default: return false;
            }
        }

        public static bool Has(List<FileEntry> entries, params string[] names)
        {
            foreach (FileEntry e in entries)
                foreach (string n in names)
                    if (n[0] == '*' ? e.Name.EndsWith(n.Substring(1), StringComparison.OrdinalIgnoreCase)
                                    : string.Equals(e.Name, n, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        public static string Extension(string name)
        {
            int i = name.LastIndexOf('.');
            return i <= 0 ? "" : name.Substring(i).ToLowerInvariant();
        }

        public enum Git { None, Worktree, Bare, Main, OtherBranch }

        /// <summary>Looks at a folder's listing and git's own marker files; git itself is not needed.</summary>
        public static Git Inspect(string dir, List<FileEntry> entries, out string branch)
        {
            branch = null;
            FileEntry git = entries.Find(delegate(FileEntry e) { return e.Name == ".git"; });
            if (git == null)
            {
                bool bare = entries.Exists(delegate(FileEntry e) { return e.Name == "HEAD" && !e.IsDir; }) &&
                    entries.Exists(delegate(FileEntry e) { return e.Name == "objects" && e.IsDir; }) &&
                    entries.Exists(delegate(FileEntry e) { return e.Name == "refs" && e.IsDir; });
                return bare ? Git.Bare : Git.None;
            }
            string g = Fs.Join(dir, ".git");
            if (!git.IsDir)
            {
                // A submodule also has a .git file, but it points into "modules", not "worktrees".
                return Fs.ReadText(g).Replace('\\', '/').Contains("/worktrees/") ? Git.Worktree : Git.None;
            }
            if (Fs.Stat(Fs.Join(g, "HEAD")) == null) return Git.None;
            const string Prefix = "ref: refs/heads/";
            string head = Fs.ReadText(Fs.Join(g, "HEAD")).Trim();
            branch = head.StartsWith(Prefix) ? head.Substring(Prefix.Length) : "no branch";
            string origin = Fs.Join(g, "refs\\remotes\\origin\\HEAD");
            const string Remote = "ref: refs/remotes/origin/";
            if (Fs.Stat(origin) != null)
            {
                string main = Fs.ReadText(origin).Trim();
                if (main.StartsWith(Remote)) return branch == main.Substring(Remote.Length) ? Git.Main : Git.OtherBranch;
            }
            return branch == "main" || branch == "master" || branch == "trunk" ? Git.Main : Git.OtherBranch;
        }
    }

    /// <summary>The user's own "do not copy" lines.</summary>
    public class Patterns
    {
        class Rule { public Regex Match; public bool Dir; public bool FullPath; public string Text; }
        readonly List<Rule> rules = new List<Rule>();

        /// <summary>
        /// *.iso = files by name anywhere; Old\ = folders by name anywhere; Photos\Raw\ = that one folder,
        /// counted from the top of the synced folder; \Raw\ = a top-level folder only.
        /// </summary>
        public Patterns(IEnumerable<string> lines)
        {
            if (lines == null) return;
            foreach (string line in lines)
            {
                string t = (line ?? "").Trim().Replace('/', '\\');
                if (t.Trim('\\').Length == 0) continue;
                Rule r = new Rule();
                r.Text = t;
                r.Dir = t.EndsWith("\\");
                r.FullPath = t.TrimEnd('\\').Contains("\\");
                r.Match = new Regex("^" + Regex.Escape(t.Trim('\\')).Replace("\\*", "[^\\\\]*").Replace("\\?", "[^\\\\]") + "$",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                rules.Add(r);
            }
        }

        public string Find(string rel, string name, bool dir)
        {
            foreach (Rule r in rules)
                if (r.Dir == dir && r.Match.IsMatch(r.FullPath ? rel : name)) return r.Text;
            return null;
        }
    }

    public class Skipped
    {
        public string Rel;
        public bool IsDir;
        public string Reason;
    }

    public class ScanResult
    {
        public readonly Dictionary<string, FileEntry> Files = new Dictionary<string, FileEntry>(StringComparer.OrdinalIgnoreCase);
        public readonly List<string> Dirs = new List<string>();
        public readonly List<Skipped> Skipped = new List<Skipped>();
        /// <summary>
        /// Paths that are neither copied nor removed on the other side: unreadable folders, projects that are
        /// on a side branch, files over the size limit.
        /// </summary>
        public readonly HashSet<string> Held = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public readonly List<string> Errors = new List<string>();

        internal void Skip(string rel, bool dir, string reason, bool hold)
        {
            Skipped s = new Skipped();
            s.Rel = rel; s.IsDir = dir; s.Reason = reason;
            Skipped.Add(s);
            if (hold) Held.Add(rel);
        }
    }

    public static class Scanner
    {
        /// <summary>Folders listed at once on the NAS. Mostly waiting, so far more than there are processor cores.</summary>
        public const int Remote = 32;

        static Scanner()
        {
            // Without this .NET adds waiting threads only about once a second.
            int a, b;
            ThreadPool.GetMinThreads(out a, out b);
            ThreadPool.SetMinThreads(Math.Max(a, Remote * 2), b);
        }

        /// <param name="job">Rules to apply, or null to list everything except the NAS's own system folders.</param>
        /// <param name="local">True for the PC side, where git branches and cloud-only files are checked.</param>
        public static ScanResult Scan(string root, SyncJob job, bool local, CancellationToken cancel, Action<int> progress)
        {
            ScanResult r = new ScanResult();
            Patterns patterns = new Patterns(job == null ? null : job.Exclude);
            List<string> level = new List<string>();
            level.Add("");
            // Breadth first, several folders at once: listing a NAS over the internet is mostly waiting.
            while (level.Count > 0)
            {
                List<string> next = new List<string>();
                ParallelOptions po = new ParallelOptions();
                po.MaxDegreeOfParallelism = local ? 8 : Remote;
                po.CancellationToken = cancel;
                Parallel.ForEach(level, po, delegate(string rel)
                {
                    string dir = Fs.Join(root, rel);
                    List<FileEntry> entries;
                    Junk.Git git = Junk.Git.None;
                    string branch = null;
                    try
                    {
                        entries = Fs.List(dir);
                        if (job != null) git = Junk.Inspect(dir, entries, out branch);
                    }
                    catch (Exception ex)
                    {
                        if (rel.Length == 0) throw new IOException("Could not read " + root + ": " + ex.Message);
                        lock (r)
                        {
                            r.Errors.Add(rel + ": " + ex.Message);
                            r.Held.Add(rel);
                        }
                        return;
                    }
                    lock (r)
                    {
                        if (job != null && !Enter(r, job, rel, entries, git, branch, local)) return;
                        if (rel.Length > 0) r.Dirs.Add(rel);
                        HashSet<string> clash = local ? Clashes(entries) : null;
                        foreach (FileEntry e in entries)
                            if (clash != null && clash.Contains(e.Name))
                            {
                                string c = rel.Length == 0 ? e.Name : rel + "\\" + e.Name;
                                r.Errors.Add(c + ": another name here differs only in capital letters, which the NAS cannot keep apart");
                                r.Held.Add(c);
                            }
                            else Add(r, job, patterns, rel, e, entries, local, next);
                        if (progress != null) progress(r.Files.Count);
                    }
                });
                level = next;
            }
            return r;
        }

        /// <summary>Linux folders may hold both "Foo" and "foo"; copying either would overwrite the other.</summary>
        static HashSet<string> Clashes(List<FileEntry> entries)
        {
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase), twice = null;
            foreach (FileEntry e in entries)
                if (!seen.Add(e.Name)) (twice = twice ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase)).Add(e.Name);
            return twice;
        }

        static bool Enter(ScanResult r, SyncJob job, string rel, List<FileEntry> entries, Junk.Git git, string branch, bool local)
        {
            if (git == Junk.Git.Worktree) { r.Skip(rel, true, "extra git checkout (worktree)", false); return false; }
            if (git == Junk.Git.Bare) { r.Skip(rel, true, "git storage (all branches)", false); return false; }
            if (git != Junk.Git.None && job.GitMode == "skip")
            {
                r.Skip(rel, true, "code project", false);
                return false;
            }
            if (local && git == Junk.Git.OtherBranch && job.GitMode == "main")
            {
                r.Skip(rel, true, "code project is on \"" + branch + "\", not its main branch", true);
                return false;
            }
            if (job.SkipDev && rel.Length > 0 && Junk.Has(entries, "pyvenv.cfg"))
            {
                r.Skip(rel, true, "Python environment", false);
                return false;
            }
            return true;
        }

        static void Add(ScanResult r, SyncJob job, Patterns patterns, string parent, FileEntry e,
            List<FileEntry> siblings, bool local, List<string> next)
        {
            string rel = Fs.Join(parent, e.Name);
            if (parent.Length == 0) rel = e.Name;
            if (e.IsLink) { r.Skip(rel, e.IsDir, "link or special file", true); return; }
            if (e.IsDir)
            {
                if (Junk.IsSystemDir(e.Name)) { r.Skip(rel, true, "system folder", true); return; }
                if (job != null)
                {
                    if (Junk.IsVersionControl(e.Name)) { r.Skip(rel, true, "git history and branches", false); return; }
                    if (job.SkipDev && Junk.IsDevDir(e.Name, siblings)) { r.Skip(rel, true, "can be recreated by its tool", false); return; }
                    string rule = patterns.Find(rel, e.Name, true);
                    if (rule != null) { r.Skip(rel, true, "your rule: " + rule, false); return; }
                }
                next.Add(rel);
                return;
            }
            if (e.Name.StartsWith(SyncEngine.TempPrefix)) return;
            if (job != null)
            {
                if (e.Name == ".git") { r.Skip(rel, false, "git link", false); return; }
                if (job.SkipSystem && Junk.IsSystemFile(e.Name)) { r.Skip(rel, false, "system or temporary file", false); return; }
                string rule = patterns.Find(rel, e.Name, false);
                if (rule != null) { r.Skip(rel, false, "your rule: " + rule, false); return; }
                if (job.MaxFileMb > 0 && e.Size > job.MaxFileMb * 1048576L) { r.Skip(rel, false, "larger than " + job.MaxFileMb + " MB", true); return; }
                if (local && e.IsCloudOnly) { r.Skip(rel, false, "only in the cloud, not downloaded to this PC", true); return; }
            }
            r.Files[rel] = e;
        }
    }
}
