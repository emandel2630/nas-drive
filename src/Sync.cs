using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace NasDrive
{
    public class SyncJob
    {
        public string Id { get; set; }
        public string Name { get; set; }
        /// <summary>Folder on this PC.</summary>
        public string Local { get; set; }
        public string DriveId { get; set; }
        /// <summary>Folder on the NAS drive, relative to its root. Never empty.</summary>
        public string Remote { get; set; }
        /// <summary>copy | mirror | twoway</summary>
        public string Mode { get; set; }
        /// <summary>main = only projects on their main branch; skip = no code projects; any = whatever is checked out.</summary>
        public string GitMode { get; set; }
        public bool SkipDev { get; set; }
        public bool SkipSystem { get; set; }
        public List<string> Exclude { get; set; }
        /// <summary>0 = no limit</summary>
        public int MaxFileMb { get; set; }
        /// <summary>0 = only when asked</summary>
        public int EveryMinutes { get; set; }
        /// <summary>Set once a preview was accepted; scheduled runs wait for it.</summary>
        public bool Approved { get; set; }
        public long LastRun { get; set; }
        public string LastResult { get; set; }

        public SyncJob()
        {
            Id = Guid.NewGuid().ToString("N");
            Mode = "copy";
            GitMode = "main";
            SkipDev = true;
            SkipSystem = true;
            Exclude = new List<string>();
        }

        public object Copy() { return MemberwiseClone(); }

        public string ModeLabel
        {
            get { return Mode == "mirror" ? "Mirror" : Mode == "twoway" ? "Two-way" : "Copy"; }
        }
    }

    public enum OpKind { ToNas, ToPc, RemoveNas, RemovePc, Conflict }

    public class SyncOp
    {
        public OpKind Kind;
        public string Rel;
        public bool IsDir;
        public int Count = 1;
        public long Size;
        /// <summary>What the scan saw on each side; checked again right before acting.</summary>
        public FileEntry Pc, Nas;
        /// <summary>The copy being replaced did not come from this sync, so set it aside first.</summary>
        public bool KeepOld;
        /// <summary>The user clicked this one away in the comparison.</summary>
        public bool Skip;

        public string Label
        {
            get
            {
                switch (Kind)
                {
                    case OpKind.ToNas: return Nas == null ? "Add to NAS" : "Update on NAS";
                    case OpKind.ToPc: return Pc == null ? "Add to PC" : "Update on PC";
                    case OpKind.RemoveNas: return "Remove from NAS";
                    case OpKind.RemovePc: return "Remove from PC";
                    default: return "Changed on both: keep both";
                }
            }
        }
    }

    public class SyncPlan
    {
        public string PcRoot, NasRoot;
        public readonly List<SyncOp> Ops = new List<SyncOp>();
        public List<Skipped> Skipped = new List<Skipped>();
        public List<string> Errors = new List<string>();
        public int Unchanged, Removals;
        public long BytesToNas, BytesToPc;
        /// <summary>Non-null when an unattended run must stop and ask.</summary>
        public string Warning;
        internal Dictionary<string, Pair> State;
        internal List<string> EmptyCandidates = new List<string>();

        public string Summary()
        {
            int add = 0, both = 0;
            foreach (SyncOp o in Ops)
                if (o.Kind == OpKind.Conflict) both++;
                else if (o.Kind == OpKind.ToNas || o.Kind == OpKind.ToPc) add++;
            StringBuilder s = new StringBuilder();
            s.Append(add + " to copy (" + Fs.SizeText(BytesToNas + BytesToPc) + "), " + Removals + " to remove");
            if (both > 0) s.Append(", " + both + " changed on both sides");
            s.Append(", " + Unchanged + " already up to date");
            return s.ToString();
        }
    }

    /// <summary>Checks and applies the settings of a sync, whether they come from a form or from a command.</summary>
    public static class SyncRules
    {
        public static readonly string[] Modes = { "copy", "mirror", "twoway" };
        public static readonly string[] Gits = { "main", "skip", "any" };

        public static SyncJob Clone(SyncJob j)
        {
            SyncJob c = (SyncJob)j.Copy();
            c.Exclude = new List<string>(j.Exclude);
            return c;
        }

        /// <summary>Tidies the values in place. Returns what is wrong, or null.</summary>
        public static string Check(SyncJob j, AppConfig config)
        {
            j.Local = (j.Local ?? "").Trim().TrimEnd('\\');
            j.Name = (j.Name ?? "").Trim();
            j.Remote = (j.Remote ?? "").Trim().Replace('/', '\\').Trim('\\');
            bool wsl = Wsl.IsWslPath(j.Local);
            if (j.Local.Length < 4 || j.Local[1] != ':' && !wsl || wsl && j.Local.Split('\\').Length < 6 || !Directory.Exists(j.Local))
                return "Choose an existing folder on this PC or in WSL (not a whole disk).";
            j.Local = Path.GetFullPath(j.Local);
            if (j.Name.Length == 0) return "Give this sync a name.";
            if (config.Syncs.Exists(delegate(SyncJob o) { return o.Id != j.Id && string.Equals(o.Name, j.Name, StringComparison.OrdinalIgnoreCase); }))
                return "Another sync already uses the name \"" + j.Name + "\".";
            if (!config.Drives.Exists(delegate(DriveConfig d) { return d.Id == j.DriveId; })) return "Choose a NAS drive.";
            if (j.Remote.Length == 0) return "Enter a folder on the NAS. Syncing into the top of the drive would mix everything together.";
            foreach (string part in j.Remote.Split('\\'))
                if (part.Trim().Length == 0 || part != part.Trim() || part.EndsWith(".") || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || Junk.IsSystemDir(part))
                    return "\"" + part + "\" cannot be used as a folder name on the NAS.";
            foreach (DriveConfig x in config.Drives)
                if (!wsl && string.Equals(j.Local.Substring(0, 1), x.Letter, StringComparison.OrdinalIgnoreCase))
                    return "That folder is on the NAS already. Choose a folder on this PC.";
            foreach (SyncJob o in config.Syncs)
                if (o.Id != j.Id && o.DriveId == j.DriveId && (Advisor.Inside(o.Remote, j.Remote) || Advisor.Inside(j.Remote, o.Remote)))
                    return "\"" + o.Name + "\" already uses that place on the NAS. Two syncs in one folder would undo each other.";
            if (Array.IndexOf(Modes, j.Mode) < 0) return "The mode must be copy, mirror or twoway.";
            if (Array.IndexOf(Gits, j.GitMode) < 0) return "The rule for code projects must be main, skip or any.";
            if (j.EveryMinutes < 0 || j.MaxFileMb < 0) return "Numbers cannot be negative.";
            if (j.EveryMinutes > 0 && j.EveryMinutes < 5) j.EveryMinutes = 5;
            j.Exclude = (j.Exclude ?? new List<string>()).ConvertAll(delegate(string x) { return (x ?? "").Trim(); });
            j.Exclude.RemoveAll(delegate(string x) { return x.Length == 0; });
            return null;
        }

        static string Pair(SyncJob j) { return (j.Local + "|" + j.DriveId + "|" + j.Remote).ToLowerInvariant() + "|" + j.Mode; }
        static string Rules(SyncJob j)
        {
            return Pair(j) + "|" + j.GitMode + "|" + j.SkipDev + "|" + j.SkipSystem + "|" + j.MaxFileMb + "|" + string.Join("\n", j.Exclude);
        }

        /// <summary>Copies checked settings into the live sync. New rules need a new look before they run unattended.</summary>
        public static void Commit(SyncJob j, SyncJob e)
        {
            if (Pair(j) != Pair(e)) SyncEngine.ForgetState(j);
            if (Rules(j) != Rules(e)) j.Approved = false;
            j.Local = e.Local; j.Name = e.Name; j.DriveId = e.DriveId; j.Remote = e.Remote; j.Mode = e.Mode;
            j.GitMode = e.GitMode; j.SkipDev = e.SkipDev; j.SkipSystem = e.SkipSystem; j.Exclude = e.Exclude;
            j.MaxFileMb = e.MaxFileMb; j.EveryMinutes = e.EveryMinutes;
        }

        // ---- leaving out subfolders ---------------------------------------

        static bool Names(string rule, string rel)
        {
            string r = rule.Replace('/', '\\');
            return r.EndsWith("\\") && r.TrimEnd('\\').Contains("\\") && string.Equals(r.Trim('\\'), rel, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>True if this subfolder, or one above it, was left out by name.</summary>
        public static bool IsLeftOut(SyncJob j, string rel)
        {
            for (string d = rel; d.Length > 0; d = Fs.Parent(d))
                if (j.Exclude.Exists(delegate(string x) { return Names(x, d); })) return true;
            return false;
        }

        public static void LeaveOut(SyncJob j, string rel, bool leaveOut)
        {
            for (string d = rel; d.Length > 0; d = Fs.Parent(d)) j.Exclude.RemoveAll(delegate(string x) { return Names(x, d); });
            // A top-level folder keeps a leading "\" so that it does not match folders of that name elsewhere.
            if (leaveOut) j.Exclude.Add((rel.Contains("\\") ? "" : "\\") + rel + "\\");
            j.Approved = false;
        }
    }

    /// <summary>How a file looked on both sides after it was last in step.</summary>
    class Pair { public FileEntry Pc, Nas; }

    public class SyncResult
    {
        public int Done, Failed;
        public bool Cancelled;
        public readonly List<string> Errors = new List<string>();
    }

    public static class SyncEngine
    {
        public const string TempPrefix = "~nasdrive-";

        // ---- plan -------------------------------------------------------

        public static SyncPlan Plan(SyncJob job, string nasRoot, CancellationToken cancel, Action<string> progress)
        {
            SyncPlan p = new SyncPlan();
            p.PcRoot = job.Local;
            p.NasRoot = nasRoot;
            p.State = LoadState(job);
            bool two = job.Mode == "twoway";

            if (!Fs.DirExists(job.Local)) throw new Exception("The folder " + job.Local + " is missing.");
            string branch;
            if (Junk.Inspect(job.Local, Fs.List(job.Local), out branch) == Junk.Git.Worktree)
                throw new Exception("This folder is an extra git checkout (worktree). Sync the main project folder instead.");

            ScanResult pc = Scanner.Scan(job.Local, job, true, cancel, delegate(int n) { progress("Reading this PC: " + n + " files"); });
            bool nasExists = Fs.DirExists(nasRoot);
            if (two && !nasExists && p.State.Count > 0)
                throw new Exception("The folder " + nasRoot + " is missing on the NAS. Nothing was changed.");
            ScanResult nas = nasExists
                ? Scanner.Scan(nasRoot, two ? job : null, false, cancel, delegate(int n) { progress("Reading the NAS: " + n + " files"); })
                : new ScanResult();
            if (pc.Files.Count == 0 && pc.Held.Count == 0 && nas.Files.Count > 0 && job.Mode != "copy")
                p.Warning = "The folder on this PC has nothing to sync.";

            p.Skipped = pc.Skipped;
            p.Errors.AddRange(pc.Errors);
            foreach (string e in nas.Errors) p.Errors.Add("NAS: " + e);

            HashSet<string> ignore = new HashSet<string>(pc.Held, StringComparer.OrdinalIgnoreCase);
            ignore.UnionWith(nas.Held);
            if (two)
            {
                // In a two-way sync a skipped item is invisible on both sides, never "deleted".
                foreach (Skipped s in pc.Skipped) ignore.Add(s.Rel);
                foreach (Skipped s in nas.Skipped) ignore.Add(s.Rel);
            }

            if (two) PlanTwoWay(p, pc, nas, ignore);
            else PlanOneWay(p, pc, nas, ignore, job.Mode == "mirror");

            // Forget files that are gone from both sides, but not ones that were merely held this time.
            foreach (string rel in new List<string>(p.State.Keys))
                if (!pc.Files.ContainsKey(rel) && !nas.Files.ContainsKey(rel) && !Under(ignore, rel)) p.State.Remove(rel);

            int known = Math.Max(pc.Files.Count, nas.Files.Count);
            if (p.Warning == null && p.Removals > 20 && p.Removals * 4 > known)
                p.Warning = "This would remove " + p.Removals + " of " + known + " files.";
            p.Ops.Sort(delegate(SyncOp a, SyncOp b)
            {
                int ra = a.Kind == OpKind.RemoveNas || a.Kind == OpKind.RemovePc ? 0 : 1;
                int rb = b.Kind == OpKind.RemoveNas || b.Kind == OpKind.RemovePc ? 0 : 1;
                return ra != rb ? ra - rb : string.Compare(a.Rel, b.Rel, StringComparison.OrdinalIgnoreCase);
            });
            return p;
        }

        static bool Under(HashSet<string> set, string rel)
        {
            if (set.Count == 0) return false;
            if (set.Contains("")) return true;
            for (string x = rel; x.Length > 0; x = Fs.Parent(x))
                if (set.Contains(x)) return true;
            return false;
        }

        static SyncOp Op(SyncPlan p, OpKind kind, string rel, FileEntry pc, FileEntry nas)
        {
            SyncOp o = new SyncOp();
            o.Kind = kind; o.Rel = rel; o.Pc = pc; o.Nas = nas;
            if (kind == OpKind.ToNas) p.BytesToNas += o.Size = pc.Size;
            else if (kind == OpKind.ToPc) p.BytesToPc += o.Size = nas.Size;
            else if (kind == OpKind.Conflict) { o.Size = pc.Size + nas.Size; p.BytesToNas += pc.Size; p.BytesToPc += nas.Size; }
            else { p.Removals++; o.Size = kind == OpKind.RemoveNas ? nas.Size : pc.Size; }
            p.Ops.Add(o);
            return o;
        }

        static void InStep(SyncPlan p, string rel, FileEntry pc, FileEntry nas)
        {
            Pair s = new Pair();
            s.Pc = pc; s.Nas = nas;
            p.State[rel] = s;
            p.Unchanged++;
        }

        static void PlanOneWay(SyncPlan p, ScanResult pc, ScanResult nas, HashSet<string> ignore, bool mirror)
        {
            foreach (KeyValuePair<string, FileEntry> f in pc.Files)
            {
                FileEntry n;
                Pair s;
                nas.Files.TryGetValue(f.Key, out n);
                p.State.TryGetValue(f.Key, out s);
                bool ours = n != null && s != null && n.SameAs(s.Nas);
                if (n != null && (f.Value.SameAs(n) || ours && Same(f.Value, s.Pc))) { InStep(p, f.Key, f.Value, n); continue; }
                Op(p, OpKind.ToNas, f.Key, f.Value, n).KeepOld = n != null && !ours;
            }
            if (!mirror) return;

            // Folders that hold nothing to keep are moved aside whole, which is one step instead of thousands.
            HashSet<string> keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string rel in pc.Files.Keys) AddParents(keep, rel);
            foreach (string rel in ignore) { keep.Add(rel); AddParents(keep, rel); }
            Dictionary<string, SyncOp> dirs = new Dictionary<string, SyncOp>(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, FileEntry> f in nas.Files)
            {
                if (pc.Files.ContainsKey(f.Key) || Under(ignore, f.Key)) continue;
                string top = null;
                for (string d = Fs.Parent(f.Key); d.Length > 0 && !keep.Contains(d); d = Fs.Parent(d)) top = d;
                if (top == null) { Op(p, OpKind.RemoveNas, f.Key, null, f.Value); continue; }
                SyncOp o;
                if (dirs.TryGetValue(top, out o)) { o.Count++; o.Size += f.Value.Size; p.Removals++; continue; }
                o = Op(p, OpKind.RemoveNas, top, null, f.Value);
                o.IsDir = true;
                o.Nas = null;
                dirs[top] = o;
            }
            foreach (string d in nas.Dirs)
                if (!keep.Contains(d) && !Under(ignore, d)) p.EmptyCandidates.Add(d);
        }

        static void AddParents(HashSet<string> set, string rel)
        {
            for (string d = Fs.Parent(rel); d.Length > 0 && set.Add(d); d = Fs.Parent(d)) { }
        }

        /// <summary>PC times are exact; NAS times get SameAs's slack.</summary>
        static bool Same(FileEntry now, FileEntry then)
        {
            return now.Size == then.Size && now.Time == then.Time;
        }

        static void PlanTwoWay(SyncPlan p, ScanResult pc, ScanResult nas, HashSet<string> ignore)
        {
            HashSet<string> all = new HashSet<string>(pc.Files.Keys, StringComparer.OrdinalIgnoreCase);
            all.UnionWith(nas.Files.Keys);
            foreach (string rel in all)
            {
                if (Under(ignore, rel)) continue;
                FileEntry a, b;
                Pair s;
                pc.Files.TryGetValue(rel, out a);
                nas.Files.TryGetValue(rel, out b);
                p.State.TryGetValue(rel, out s);
                bool pcChanged = a != null && (s == null || !Same(a, s.Pc));
                bool nasChanged = b != null && (s == null || !b.SameAs(s.Nas));
                if (a != null && b != null)
                {
                    if (a.SameAs(b) || !pcChanged && !nasChanged) InStep(p, rel, a, b);
                    else if (!nasChanged) Op(p, OpKind.ToNas, rel, a, b);
                    else if (!pcChanged) Op(p, OpKind.ToPc, rel, a, b);
                    else Op(p, OpKind.Conflict, rel, a, b);
                }
                // An edit always beats a delete on the other side.
                else if (a != null) Op(p, pcChanged ? OpKind.ToNas : OpKind.RemovePc, rel, a, null);
                else Op(p, nasChanged ? OpKind.ToPc : OpKind.RemoveNas, rel, null, b);
            }
        }

        // ---- run --------------------------------------------------------

        public static SyncResult Execute(SyncJob job, SyncPlan p, string nasHolding, CancellationToken cancel, Action<string> progress)
        {
            SyncResult r = new SyncResult();
            CheckSpace(p.BytesToNas, Fs.DirExists(p.NasRoot) ? p.NasRoot : Path.GetPathRoot(p.NasRoot).TrimEnd('\\'), "the NAS");
            CheckSpace(p.BytesToPc, p.PcRoot, "this PC");
            CancelFlag flag = new CancelFlag();
            using (cancel.Register(delegate { flag.Value = 1; }))
            {
                try
                {
                    Fs.MakeDir(p.NasRoot);
                    int started = 0;
                    Action<SyncOp, ParallelLoopState> step = delegate(SyncOp o, ParallelLoopState loop)
                    {
                        if (cancel.IsCancellationRequested) { r.Cancelled = true; loop.Stop(); return; }
                        progress(Interlocked.Increment(ref started) + " of " + p.Ops.Count + ": " + o.Rel);
                        try
                        {
                            Run(job, p, o, nasHolding, flag);
                            lock (r) r.Done++;
                        }
                        catch (Exception ex)
                        {
                            if (cancel.IsCancellationRequested) { r.Cancelled = true; loop.Stop(); return; }
                            bool gone = !Reachable(p.NasRoot);
                            lock (r)
                            {
                                if (loop.IsStopped) return;
                                r.Failed++;
                                r.Errors.Add(o.Rel + ": " + ex.Message);
                                // One clear message instead of thousands when the NAS drops off.
                                if (gone) { r.Errors.Add("The NAS stopped responding. The rest will be done next time."); loop.Stop(); }
                            }
                        }
                    };
                    // Copies wait mostly on the network, so do several at once. Everything else goes one by one, removals first.
                    Predicate<SyncOp> isCopy = delegate(SyncOp o) { return o.Kind == OpKind.ToNas || o.Kind == OpKind.ToPc; };
                    ParallelOptions single = new ParallelOptions(), several = new ParallelOptions();
                    single.MaxDegreeOfParallelism = 1;
                    several.MaxDegreeOfParallelism = 6;
                    if (Parallel.ForEach(p.Ops.FindAll(delegate(SyncOp o) { return !isCopy(o); }), single, step).IsCompleted)
                        Parallel.ForEach(p.Ops.FindAll(isCopy), several, step);
                    if (!r.Cancelled && r.Failed == 0)
                    {
                        p.EmptyCandidates.Sort(delegate(string x, string y) { return y.Length - x.Length; });
                        foreach (string d in p.EmptyCandidates) Fs.RemoveEmptyDir(Fs.Join(p.NasRoot, d));
                    }
                }
                finally { SaveState(job, p.State); }
            }
            foreach (string h in new string[] { nasHolding, Holding.LocalRoot })
                try { Holding.Purge(h); } catch (Exception ex) { r.Errors.Add("Emptying old removed files: " + ex.Message); }
            return r;
        }

        class CancelFlag { public int Value; }

        static bool Reachable(string dir)
        {
            try { return Fs.DirExists(dir); } catch (Exception) { return false; }
        }

        static void CheckSpace(long need, string dir, string where)
        {
            if (need > 0 && need > Fs.FreeSpace(dir))
                throw new Exception("Not enough free space on " + where + ": " + Fs.SizeText(need) + " needed.");
        }

        static void Verify(string path, FileEntry expected)
        {
            FileEntry now = Fs.Stat(path);
            bool same = expected == null ? now == null : now != null && !now.IsDir && now.SameAs(expected);
            if (!same) throw new Exception("changed while the sync was running; it will be handled next time");
        }

        static void Run(SyncJob job, SyncPlan p, SyncOp o, string nasHolding, CancelFlag flag)
        {
            string pc = Fs.Join(p.PcRoot, o.Rel), nas = Fs.Join(p.NasRoot, o.Rel);
            string label = SafeName(job.Name);
            if (o.Kind == OpKind.RemoveNas && o.IsDir)
            {
                Holding.SetAside(nas, nasHolding, label, o.Rel);
                foreach (string rel in new List<string>(p.State.Keys))
                    if (rel.StartsWith(o.Rel + "\\", StringComparison.OrdinalIgnoreCase)) p.State.Remove(rel);
                return;
            }
            Verify(pc, o.Pc);
            Verify(nas, o.Nas);
            switch (o.Kind)
            {
                case OpKind.RemoveNas:
                    Holding.SetAside(nas, nasHolding, label, o.Rel);
                    lock (p.State) p.State.Remove(o.Rel);
                    return;
                case OpKind.RemovePc:
                    Holding.SetAside(pc, Holding.LocalRoot, label, o.Rel);
                    lock (p.State) p.State.Remove(o.Rel);
                    return;
                case OpKind.ToNas:
                    Replace(pc, nas, o.Pc, o.Nas, o.KeepOld ? nasHolding : null, label, o.Rel, flag);
                    break;
                case OpKind.ToPc:
                    Replace(nas, pc, o.Nas, o.Pc, null, label, o.Rel, flag);
                    break;
                case OpKind.Conflict:
                    // The newer version keeps the name; the other one is kept beside it on both sides.
                    bool pcWins = o.Pc.Time >= o.Nas.Time;
                    string loserRoot = pcWins ? p.NasRoot : p.PcRoot, winnerRoot = pcWins ? p.PcRoot : p.NasRoot;
                    string alt = ConflictName(o.Rel, pcWins ? "NAS" : "PC", loserRoot, winnerRoot);
                    // Copy first, rename last: if this stops half way, both originals are still in place.
                    Replace(Fs.Join(loserRoot, o.Rel), Fs.Join(winnerRoot, alt), pcWins ? o.Nas : o.Pc, null, null, null, null, flag);
                    Replace(Fs.Join(loserRoot, o.Rel), Fs.Join(loserRoot, alt), pcWins ? o.Nas : o.Pc, null, null, null, null, flag);
                    Record(p, alt);
                    Replace(Fs.Join(winnerRoot, o.Rel), Fs.Join(loserRoot, o.Rel), pcWins ? o.Pc : o.Nas, pcWins ? o.Nas : o.Pc, null, null, null, flag);
                    break;
            }
            Record(p, o.Rel);
        }

        static void Record(SyncPlan p, string rel)
        {
            Pair s = new Pair();
            s.Pc = Fs.Stat(Fs.Join(p.PcRoot, rel));
            s.Nas = Fs.Stat(Fs.Join(p.NasRoot, rel));
            if (s.Pc != null && s.Nas != null) lock (p.State) p.State[rel] = s;
        }

        /// <summary>Copies to a temporary name and swaps it in, so a broken connection never leaves half a file.</summary>
        static void Replace(string from, string to, FileEntry source, FileEntry old, string holding, string label, string rel, CancelFlag flag)
        {
            string dir = Fs.Parent(to);
            if (!Fs.DirExists(dir)) Fs.MakeDir(dir);
            string tmp = Fs.Join(dir, TempPrefix + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                Fs.Copy(from, tmp, ref flag.Value);
                Verify(from, source);
                FileEntry copied = Fs.Stat(tmp);
                if (copied == null || copied.Size != source.Size) throw new Exception("the copy is incomplete");
                Verify(to, old);
                if (old != null && holding != null) Holding.SetAside(to, holding, label, rel);
                Fs.Move(tmp, to, old != null);
            }
            catch (Exception)
            {
                try { if (Fs.Stat(tmp) != null) Fs.Delete(tmp); } catch (Exception) { }
                throw;
            }
        }

        static string ConflictName(string rel, string side, string rootA, string rootB)
        {
            string ext = Junk.Extension(rel.Substring(rel.LastIndexOf('\\') + 1));
            string stem = rel.Substring(0, rel.Length - ext.Length);
            ext = rel.Substring(stem.Length);
            string basis = stem + " (" + side + " version " + DateTime.Now.ToString("yyyy-MM-dd") + ")";
            string name = basis + ext;
            for (int i = 2; Fs.Stat(Fs.Join(rootA, name)) != null || Fs.Stat(Fs.Join(rootB, name)) != null; i++)
                name = basis + " " + i + ext;
            return name;
        }

        public static string SafeName(string s)
        {
            foreach (char c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
            s = s.Trim().TrimEnd('.');
            return s.Length == 0 ? "sync" : s;
        }

        // ---- remembered state -------------------------------------------

        static string StateFile(SyncJob job) { return Path.Combine(Paths.Root, "sync-" + job.Id + ".state"); }

        public static void ForgetState(SyncJob job)
        {
            try { File.Delete(StateFile(job)); } catch (Exception) { }
        }

        static Dictionary<string, Pair> LoadState(SyncJob job)
        {
            Dictionary<string, Pair> r = new Dictionary<string, Pair>(StringComparer.OrdinalIgnoreCase);
            if (!File.Exists(StateFile(job))) return r;
            foreach (string line in File.ReadLines(StateFile(job)))
            {
                string[] f = line.Split('\t');
                long a, b, c, d;
                if (f.Length != 5 || !long.TryParse(f[0], out a) || !long.TryParse(f[1], out b) ||
                    !long.TryParse(f[2], out c) || !long.TryParse(f[3], out d)) continue;
                Pair s = new Pair();
                s.Pc = new FileEntry(); s.Pc.Size = a; s.Pc.Time = b;
                s.Nas = new FileEntry(); s.Nas.Size = c; s.Nas.Time = d;
                r[f[4]] = s;
            }
            return r;
        }

        static void SaveState(SyncJob job, Dictionary<string, Pair> state)
        {
            string file = StateFile(job), tmp = file + ".tmp";
            using (StreamWriter w = new StreamWriter(tmp, false, new UTF8Encoding(false)))
                foreach (KeyValuePair<string, Pair> s in state)
                    w.WriteLine(string.Format(CultureInfo.InvariantCulture, "{0}\t{1}\t{2}\t{3}\t{4}",
                        s.Value.Pc.Size, s.Value.Pc.Time, s.Value.Nas.Size, s.Value.Nas.Time, s.Key));
            if (File.Exists(file)) File.Replace(tmp, file, null); else File.Move(tmp, file);
        }
    }
}
