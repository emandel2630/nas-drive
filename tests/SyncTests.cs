// Tests for the sync rules. Run with tests\sync.cmd [folder on a NAS drive to also use as the NAS side].
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using NasDrive;

static partial class SyncTests
{
    static int failed, passed;
    static string top, pc, nas, hold;
    static readonly DateTime Old = new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc);

    static void Check(string what, bool ok, string detail = null)
    {
        if (ok) passed++; else failed++;
        if (!ok) Console.WriteLine("FAIL  " + what + (detail == null ? "" : "  -> " + detail));
    }

    static void Put(string root, string rel, string text, int hours = 0)
    {
        string p = Path.Combine(root, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(p));
        File.WriteAllText(p, text);
        File.SetLastWriteTimeUtc(p, Old.AddHours(hours));
    }

    static string Get(string root, string rel)
    {
        string p = Path.Combine(root, rel);
        return File.Exists(p) ? File.ReadAllText(p) : null;
    }

    static bool Held(string text)
    {
        foreach (string r in new string[] { hold, Holding.LocalRoot })
            if (Directory.Exists(r))
                foreach (string f in Directory.GetFiles(r, "*", SearchOption.AllDirectories))
                    if (File.ReadAllText(f) == text) return true;
        return false;
    }

    static SyncPlan Plan(SyncJob j) { return SyncEngine.Plan(j, nas, CancellationToken.None, delegate { }); }

    static SyncResult Go(SyncJob j)
    {
        SyncResult r = SyncEngine.Execute(j, Plan(j), hold, CancellationToken.None, delegate { });
        Check(j.Name + ": no errors", r.Failed == 0, string.Join("; ", r.Errors));
        Check(j.Name + ": second run has nothing to do", Plan(j).Ops.Count == 0);
        return r;
    }

    static string Throws(Action a)
    {
        try { a(); return null; } catch (Exception ex) { return ex.Message; }
    }

    static void Case(string name, string mode, Action<SyncJob> body)
    {
        string d = Path.Combine(top, name);
        pc = Path.Combine(d, "pc");
        nas = Path.Combine(nasTop, name);
        hold = Path.Combine(nasTop, "held-" + name);
        Directory.CreateDirectory(pc);
        SyncJob j = new SyncJob();
        j.Name = name; j.Mode = mode; j.Local = pc;
        try { body(j); }
        catch (Exception ex) { Check(name + " threw", false, ex.ToString()); }
        finally { SyncEngine.ForgetState(j); }
    }

    static string nasTop;

    static int Main(string[] argv)
    {
        string id = "nasdrive-test-" + Guid.NewGuid().ToString("N").Substring(0, 8);
        bool claude = Array.IndexOf(argv, "--claude") >= 0;
        argv = Array.FindAll(argv, delegate(string a) { return !a.StartsWith("--"); });
        top = Path.Combine(argv.Length > 1 ? argv[1] : Path.GetTempPath(), id);
        nasTop = Path.Combine(argv.Length > 0 ? argv[0] : top, argv.Length > 0 ? id : "nas");
        Directory.CreateDirectory(top);
        Directory.CreateDirectory(nasTop);
        Paths.Ensure();
        try
        {
            string only = "";
            foreach (string a in Environment.GetCommandLineArgs()) if (a.StartsWith("--only=")) only = a.Substring(7);
            Action[] groups = { Copying, Junking, Mirroring, TwoWay, Safety, delegate { Extra(); } };
            for (int i = 0; i < groups.Length; i++) if (only == "" || only == (i + 1).ToString()) groups[i]();
            if (claude) Claude();
        }
        finally
        {
            try { Fs.DeleteTree(top); } catch (Exception ex) { Console.WriteLine("cleanup: " + ex.Message); }
            if (Fs.DirExists(nasTop)) try { Fs.DeleteTree(nasTop); } catch (Exception ex) { Console.WriteLine("cleanup: " + ex.Message); }
        }
        Console.WriteLine(passed + " passed, " + failed + " failed");
        return failed == 0 ? 0 : 1;
    }

    static partial void Extra();
    static partial void Claude();

    static void Copying()
    {
        Case("copy", "copy", delegate(SyncJob j)
        {
            Put(pc, "a.txt", "one");
            Put(pc, "deep\\b \u00e4.txt", "two");
            string far = string.Join("\\", new string[] { new string('x', 90), new string('y', 90), new string('z', 90) });
            Fs.MakeDir(Fs.Join(pc, far));
            int c = 0;
            Fs.Copy(Path.Combine(pc, "a.txt"), Fs.Join(pc, far + "\\long.txt"), ref c);
            Go(j);
            Check("copied", Get(nas, "a.txt") == "one" && Get(nas, "deep\\b \u00e4.txt") == "two");
            Check("path over 260 characters", Fs.Stat(Fs.Join(nas, far + "\\long.txt")) != null);
            Check("date kept", File.GetLastWriteTimeUtc(Path.Combine(nas, "a.txt")) == Old);
            Put(pc, "a.txt", "ONE", 1);
            Go(j);
            Check("updated", Get(nas, "a.txt") == "ONE");
            File.Delete(Path.Combine(pc, "a.txt"));
            Go(j);
            Check("copy never removes", Get(nas, "a.txt") == "ONE");
            Put(nas, "deep\\b \u00e4.txt", "edited on nas", 5);
            Go(j);
            Check("foreign NAS edit is set aside before replacing", Get(nas, "deep\\b \u00e4.txt") == "two" && Held("edited on nas"));
            Put(pc, "ro.txt", "r1"); File.SetAttributes(Path.Combine(pc, "ro.txt"), FileAttributes.ReadOnly);
            Go(j);
            File.SetAttributes(Path.Combine(pc, "ro.txt"), FileAttributes.Normal);
            Put(pc, "ro.txt", "r2", 1);
            Go(j);
            Check("read-only file can be updated", Get(nas, "ro.txt") == "r2");
        });
    }

    static void Junking()
    {
        Case("junk", "copy", delegate(SyncJob j)
        {
            Put(pc, "keep.txt", "k");
            Put(pc, "Thumbs.db", "x"); Put(pc, "~$doc.docx", "x"); Put(pc, "x.crdownload", "x");
            Put(pc, "build\\mine.txt", "personal folder called build");
            Put(pc, "web\\package.json", "{}"); Put(pc, "web\\build\\out.js", "x"); Put(pc, "web\\node_modules\\m\\i.js", "x");
            Put(pc, "web\\index.js", "code");
            Put(pc, "web\\.git\\HEAD", "ref: refs/heads/main\n");
            Put(pc, "env\\pyvenv.cfg", ""); Put(pc, "env\\lib.py", "x");
            Put(pc, "wt\\.git", "gitdir: C:/r/web/.git/worktrees/wt\n"); Put(pc, "wt\\index.js", "branch");
            Put(pc, "sub\\.git", "gitdir: ../.git/modules/sub\n"); Put(pc, "sub\\s.txt", "submodule");
            Put(pc, "feat\\.git\\HEAD", "ref: refs/heads/feature/x\n"); Put(pc, "feat\\f.txt", "branch");
            Put(pc, "dev\\.git\\HEAD", "ref: refs/heads/develop\n"); Put(pc, "dev\\d.txt", "default is develop");
            Put(pc, "dev\\.git\\refs\\remotes\\origin\\HEAD", "ref: refs/remotes/origin/develop\n");
            Put(pc, "bare.git\\HEAD", "ref: refs/heads/main\n"); Directory.CreateDirectory(Path.Combine(pc, "bare.git\\objects")); Directory.CreateDirectory(Path.Combine(pc, "bare.git\\refs"));
            Put(pc, "v.iso", "x"); Put(pc, "a\\Raw\\r.txt", "x"); Put(pc, "b\\Raw\\r.txt", "keep"); Put(pc, "any\\old\\o.txt", "x");
            Put(pc, "big.bin", new string('b', 1100000));
            j.MaxFileMb = 1;
            j.Exclude.AddRange(new string[] { "*.iso", "a/Raw/", "old\\", "" });
            Go(j);
            List<string> got = new List<string>();
            foreach (string f in Directory.GetFiles(nas, "*", SearchOption.AllDirectories)) got.Add(f.Substring(nas.Length + 1));
            got.Sort(StringComparer.Ordinal);
            string want = "b\\Raw\\r.txt|build\\mine.txt|dev\\d.txt|keep.txt|sub\\s.txt|web\\index.js|web\\package.json";
            Check("only wanted files arrive", string.Join("|", got) == want, string.Join("|", got));
            j.GitMode = "skip";
            Check("skip code projects", Plan(j).Skipped.Exists(delegate(Skipped s) { return s.Rel == "web" && s.Reason == "code project"; }));
        });
        Case("worktree-root", "copy", delegate(SyncJob j)
        {
            Put(pc, ".git", "gitdir: C:/r/.git/worktrees/w\n");
            Check("a worktree itself is refused", Throws(delegate { Plan(j); }) != null);
        });
    }

    static void Mirroring()
    {
        Case("mirror", "mirror", delegate(SyncJob j)
        {
            for (int i = 0; i < 6; i++) Put(pc, "f" + i + ".txt", "f" + i);
            Put(pc, "proj\\.git\\HEAD", "ref: refs/heads/main\n"); Put(pc, "proj\\p.txt", "main code");
            Put(nas, "stale\\in\\x.txt", "stale x"); Put(nas, "stale\\y.txt", "stale y"); Put(nas, "proj\\node_modules\\n.js", "junk n");
            SyncPlan p = Plan(j);
            Check("whole folders are removed in one step", p.Ops.FindAll(delegate(SyncOp o) { return o.Kind == OpKind.RemoveNas; }).Count == 2 && p.Removals == 3);
            Go(j);
            Check("extra NAS files removed but held", !Directory.Exists(Path.Combine(nas, "stale")) && Held("stale x") && Held("junk n"));
            Put(pc, "proj\\.git\\HEAD", "ref: refs/heads/wip\n"); Put(pc, "proj\\p.txt", "branch code", 2); Put(pc, "proj\\new.txt", "branch");
            Go(j);
            Check("side branch leaves the NAS copy alone", Get(nas, "proj\\p.txt") == "main code" && Get(nas, "proj\\new.txt") == null);
            File.Delete(Path.Combine(pc, "f0.txt"));
            Go(j);
            Check("removed on PC, held on NAS", Get(nas, "f0.txt") == null && Held("f0"));
            Put(pc, "swap", "now a file"); Put(nas, "swap\\was.txt", "dir before");
            Go(j);
            Check("folder replaced by a file", Get(nas, "swap") == "now a file" && Held("dir before"));
        });
    }

    static void TwoWay()
    {
        Case("twoway", "twoway", delegate(SyncJob j)
        {
            foreach (string f in new string[] { "same", "pcEdit", "nasEdit", "pcDel", "nasDel", "delVsEdit", "both", "e1", "e2" }) Put(pc, f + ".txt", f);
            Put(nas, "fromnas.txt", "fromnas");
            Go(j);
            Check("both sides filled", Get(pc, "fromnas.txt") == "fromnas" && Get(nas, "same.txt") == "same");
            Put(pc, "pcEdit.txt", "p2", 1); Put(nas, "nasEdit.txt", "n2", 1);
            File.Delete(Path.Combine(pc, "pcDel.txt")); File.Delete(Path.Combine(nas, "nasDel.txt"));
            File.Delete(Path.Combine(nas, "delVsEdit.txt")); Put(pc, "delVsEdit.txt", "still wanted", 1);
            Put(pc, "both.txt", "pc wins", 3); Put(nas, "both.txt", "nas loses", 2);
            Go(j);
            Check("edits travel both ways", Get(nas, "pcEdit.txt") == "p2" && Get(pc, "nasEdit.txt") == "n2");
            Check("deletes travel both ways", Get(nas, "pcDel.txt") == null && Get(pc, "nasDel.txt") == null && Held("pcDel") && Held("nasDel"));
            Check("edit beats delete", Get(nas, "delVsEdit.txt") == "still wanted");
            string alt = "both (NAS version " + DateTime.Now.ToString("yyyy-MM-dd") + ").txt";
            Check("conflict keeps both on both sides", Get(pc, "both.txt") == "pc wins" && Get(nas, "both.txt") == "pc wins" &&
                Get(pc, alt) == "nas loses" && Get(nas, alt) == "nas loses");
            j.Exclude.Add("same.txt");
            Check("a new rule never deletes in two-way", Plan(j).Ops.Count == 0);
            Put(nas, "node_modules\\j.js", "x");
            Check("NAS junk is not pulled down", Plan(j).Ops.Count == 0);
            Directory.Move(nas, nas + "-gone");
            Check("missing NAS folder stops the sync", Throws(delegate { Plan(j); }) != null && Get(pc, "e1.txt") == "e1");
            Directory.Move(nas + "-gone", nas);
        });
    }

    static void Safety()
    {
        Case("safety", "mirror", delegate(SyncJob j)
        {
            for (int i = 0; i < 40; i++) Put(pc, "d\\" + i + ".txt", "s" + i);
            Go(j);
            for (int i = 0; i < 30; i++) File.Delete(Path.Combine(pc, "d\\" + i + ".txt"));
            Check("large removal asks first", Plan(j).Warning != null);
            Directory.Delete(Path.Combine(pc, "d"), true);
            Check("empty source asks first", Plan(j).Warning != null);
            Directory.Delete(pc, true);
            Check("missing source stops", Throws(delegate { Plan(j); }) != null);
        });
        Case("race", "mirror", delegate(SyncJob j)
        {
            Put(pc, "a.txt", "a1");
            Go(j);
            Put(pc, "a.txt", "a2", 1); Put(nas, "gone.txt", "g");
            SyncPlan p = Plan(j);
            Put(nas, "a.txt", "someone else", 9); Put(nas, "gone.txt", "just edited", 9);
            SyncResult r = SyncEngine.Execute(j, p, hold, CancellationToken.None, delegate { });
            Check("files changed after the preview are left alone", r.Failed == 2 && Get(nas, "a.txt") == "someone else" && Get(nas, "gone.txt") == "just edited");
            Check("no temporary files left", Directory.GetFiles(nas, "~nasdrive*").Length == 0);
        });
        // Windows permissions do not apply inside WSL.
        if (!Wsl.IsWslPath(top)) Case("denied", "mirror", delegate(SyncJob j)
        {
            Put(pc, "ok.txt", "ok"); Put(pc, "locked\\l.txt", "locked file");
            Go(j);
            DirectoryInfo di = new DirectoryInfo(Path.Combine(pc, "locked"));
            System.Security.AccessControl.DirectorySecurity ds = di.GetAccessControl();
            System.Security.AccessControl.FileSystemAccessRule deny = new System.Security.AccessControl.FileSystemAccessRule(
                Environment.UserDomainName + "\\" + Environment.UserName, System.Security.AccessControl.FileSystemRights.ListDirectory, System.Security.AccessControl.AccessControlType.Deny);
            ds.AddAccessRule(deny); di.SetAccessControl(ds);
            try
            {
                SyncPlan p = Plan(j);
                Check("unreadable folder is reported, not deleted", p.Ops.Count == 0 && p.Errors.Count == 1);
            }
            finally { ds.RemoveAccessRule(deny); di.SetAccessControl(ds); }
        });
        string oldDay = Path.Combine(nasTop, "purge\\" + DateTime.Now.AddDays(-40).ToString("yyyy-MM-dd"));
        string newDay = Path.Combine(nasTop, "purge\\" + DateTime.Now.AddDays(-5).ToString("yyyy-MM-dd"));
        Put(oldDay, "x\\a", "1"); Put(newDay, "a", "1"); Put(Path.Combine(nasTop, "purge\\notes"), "a", "1");
        Holding.Purge(Path.Combine(nasTop, "purge"));
        Check("only removed files past 30 days are emptied", !Directory.Exists(oldDay) && Directory.Exists(newDay) && Directory.Exists(Path.Combine(nasTop, "purge\\notes")));
    }
}
