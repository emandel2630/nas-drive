using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using NasDrive;

static partial class SyncTests
{
    static partial void Claude()
    {
        Suggestion s = new Suggestion();
        s.Folder = "C:\\Holiday photos"; s.Files = 900; s.Size = 5000000000; s.Types = ".jpg .mov"; s.Verdict = "maybe"; s.Newest = DateTime.UtcNow;
        List<Suggestion> l = new List<Suggestion>();
        l.Add(s);
        string a = null, e = Throws(delegate { a = Advisor.AskClaude(Advisor.Prompt(l), CancellationToken.None); });
        Check("Claude answers", e == null && Advisor.ApplyAnswer(l, a) == 1 && s.Verdict == "yes", e ?? a);
        Console.WriteLine("INFO  " + s.Reason);
    }

    static partial void Extra()
    {
        CancellationToken go = CancellationToken.None;
        Action<string> quiet = delegate { };

        string root = Path.Combine(nasTop, "drive");
        Put(root, "Fall semester\\n.txt", "s"); Put(root, "Zebra\\z.txt", "z"); Put(root, "trip.jpg", "j");
        Check("guesses", Organizer.Guess("Fall semester", true) == "School" && Organizer.Guess("trip.jpg", false) == "Photos" &&
            Organizer.Guess("Zebra", true) == null && Organizer.Guess("Coworkers", true) == null);
        Dictionary<string, string> moves = new Dictionary<string, string>();
        moves["Fall semester"] = "School"; moves["trip.jpg"] = "Photos"; moves["missing"] = "Work";
        string id = Guid.NewGuid().ToString("N");
        Check("organize reports what it cannot move", Organizer.Apply(root, id, moves, quiet).Count == 1);
        Check("organized", Get(root, "School\\Fall semester\\n.txt") == "s" && Get(root, "Photos\\trip.jpg") == "j");
        Check("undo", Organizer.Undo(root, id).Count == 0 && Get(root, "Fall semester\\n.txt") == "s" && !Directory.Exists(Path.Combine(root, "School")) && !Organizer.CanUndo(id));

        Put(root, "app\\package.json", "{}"); Put(root, "app\\node_modules\\a\\b.js", "12345"); Put(root, "app\\.git\\HEAD", "ref: refs/heads/main\n");
        Put(root, "wt\\.git", "gitdir: C:/x/.git/worktrees/wt\n"); Put(root, "wt\\w.txt", "w"); Put(root, "Zebra\\Thumbs.db", "t");
        List<Clutter> c = ClutterFinder.Find(root, go, quiet);
        Check("clutter found", c.Count == 4, c.Count.ToString());
        Check("only recreatable clutter is ticked", c.TrueForAll(delegate(Clutter x) { return x.Safe == (x.Rel == "app\\node_modules" || x.Rel == "(all folders)"); }));

        string mine = Path.Combine(top, "free\\mine");
        Put(mine, "same.jpg", "identical"); Put(mine, "sub\\differs.jpg", "content A"); Put(mine, "only here.jpg", "unique");
        Put(root, "Photos\\else\\same.jpg", "identical", 7); Put(root, "Photos\\differs.jpg", "content B");
        NasIndex index = NasIndex.Load(id, root, true, go, quiet);
        AppConfig cfg = new AppConfig();
        Suggestion s = Advisor.Look(mine, index, cfg, go);
        Check("looks at a folder", s.Files == 3 && s.OnNasFiles == 2 && s.Verdict == "yes" && s.KeepLocal == null, s.Files + " " + s.OnNasFiles + " " + s.Verdict);
        SyncJob j = new SyncJob();
        j.Name = "m"; j.Mode = "mirror"; j.Local = Path.Combine(top, "free");
        cfg.Syncs.Add(j);
        Check("a mirrored folder is never freed", Advisor.WhyKeepLocal(mine, cfg) != null && Advisor.WhyKeepLocal(top, cfg) != null);
        j.Mode = "copy";
        Check("a copied folder may be freed", Advisor.WhyKeepLocal(mine, cfg) == null);
        SpaceSaver.Check k = SpaceSaver.Verify(mine, root, index, go, quiet);
        Check("same name and size is not enough", k.Same.Count == 1 && k.NotOnNas == 2);
        Check("only the identical file is recycled", SpaceSaver.Recycle(mine, k, quiet) == 1 && Get(mine, "same.jpg") == null &&
            Get(mine, "sub\\differs.jpg") == "content A" && Get(mine, "only here.jpg") == "unique" && Get(root, "Photos\\else\\same.jpg") == "identical");
        Put(mine, "app\\.git\\HEAD", "ref: refs/heads/main\n"); Put(mine, "app\\c.js", "c");
        Check("code projects stay on the PC", Advisor.Look(mine, index, cfg, go).KeepLocal != null);
        File.Delete(Path.Combine(Paths.Root, "nas-" + id + ".index"));

        Check("WSL paths", Wsl.ToWindows("\\\\wsl$\\Ubuntu\\home") == "\\\\wsl.localhost\\Ubuntu\\home" && Wsl.ToWindows("/mnt/c/x/y") == "C:\\x\\y" &&
            Wsl.ToWindows("D:\\a") == "D:\\a" && Wsl.Distro("\\\\wsl.localhost\\Ubuntu\\home") == "Ubuntu" && Wsl.Distro("C:\\x") == null);
        Check("only a local disk has a bin", !SpaceSaver.HasBin("\\\\wsl.localhost\\Ubuntu\\home") && SpaceSaver.HasBin("C:\\x"));

        List<Suggestion> l = new List<Suggestion>();
        l.Add(s);
        Check("answer applied, nonsense ignored", Advisor.ApplyAnswer(l, "Sure:\n[{\"id\":0,\"verdict\":\"no\",\"reason\":\"r\",\"category\":\"..\\\\evil\"},{\"id\":9,\"verdict\":\"yes\"},{\"id\":0,\"verdict\":\"delete\"},5]") == 1 &&
            s.Verdict == "no" && s.Reason == "Claude: r" && !s.Remote.Contains("evil"));
        Check("prompt has no file names", !Advisor.Prompt(l).Contains("only here"));
    }
}
