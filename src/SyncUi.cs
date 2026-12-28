using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace NasDrive
{
    static class Ui
    {
        public static Button Button(string text, EventHandler click)
        {
            Button b = new Button();
            b.Text = text;
            b.AutoSize = true;
            b.Margin = new Padding(3);
            if (click != null) b.Click += click;
            return b;
        }

        public static FlowLayoutPanel Bar(DockStyle dock, params Control[] items)
        {
            FlowLayoutPanel p = new FlowLayoutPanel();
            p.Dock = dock;
            p.AutoSize = true;
            p.Padding = new Padding(6);
            p.Controls.AddRange(items);
            return p;
        }

        public static ListView List(params object[] columns)
        {
            ListView l = new ListView();
            l.Dock = DockStyle.Fill;
            l.View = View.Details;
            l.FullRowSelect = true;
            l.HideSelection = false;
            for (int i = 0; i < columns.Length; i += 2) l.Columns.Add((string)columns[i], (int)columns[i + 1]);
            return l;
        }

        public static Label Note(string text, int width)
        {
            Label l = new Label();
            l.Text = text;
            l.AutoSize = true;
            l.MaximumSize = new Size(width, 0);
            l.ForeColor = SystemColors.GrayText;
            l.Margin = new Padding(3, 0, 3, 6);
            return l;
        }

        public static void Dialog(Form f, string title, int w, int h)
        {
            f.Text = title;
            f.Font = SystemFonts.MessageBoxFont;
            f.AutoScaleMode = AutoScaleMode.Font;
            f.StartPosition = FormStartPosition.CenterParent;
            f.ShowInTaskbar = false;
            f.MinimizeBox = false;
            f.ClientSize = new Size(w, h);
        }

        public static bool Ask(IWin32Window owner, string text)
        {
            return MessageBox.Show(owner, text, Program.AppName, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) == DialogResult.OK;
        }

        public static void Tell(IWin32Window owner, string text)
        {
            MessageBox.Show(owner, text, Program.AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        public static string Message(Exception ex)
        {
            AggregateException a = ex as AggregateException;
            return a != null ? a.Flatten().InnerExceptions[0].Message : ex.Message;
        }

        /// <summary>
        /// Windows shares are reached by network address, not by letter: running a script from a WSL path (pushd)
        /// can put something else behind the same letter for a while.
        /// </summary>
        public static string Root(DriveConfig d) { return d.IsNative ? SmbNative.Normalize(d.Address) : d.Letter + ":"; }
    }

    /// <summary>A dialog with a list, a status line, and one cancellable background task at a time.</summary>
    class WorkForm : Form
    {
        protected readonly Label Status = new Label();
        protected readonly Button Stop;
        CancellationTokenSource cancel;
        string pending;
        readonly System.Windows.Forms.Timer paint = new System.Windows.Forms.Timer();
        protected FlowLayoutPanel Actions;

        protected WorkForm()
        {
            Stop = Ui.Button("Stop", delegate { if (cancel != null) cancel.Cancel(); });
            Stop.Enabled = false;
            Status.Dock = DockStyle.Bottom;
            Status.AutoEllipsis = true;
            Status.Height = 26;
            Status.Padding = new Padding(8, 4, 8, 4);
            // Progress arrives thousands of times a second; show the latest a few times a second.
            paint.Interval = 200;
            paint.Tick += delegate { string p = Interlocked.Exchange(ref pending, null); if (p != null) Status.Text = p; };
        }

        protected bool Busy { get { return cancel != null; } }
        protected void Report(string text) { pending = text; }

        /// <summary>Runs work off the UI thread. False if it failed or was stopped.</summary>
        protected async Task<bool> Work(Action<CancellationToken> work)
        {
            if (Busy) return false;
            cancel = new CancellationTokenSource();
            foreach (Control c in Actions.Controls) c.Enabled = c == Stop;
            paint.Start();
            string error = null;
            try { CancellationToken t = cancel.Token; await Task.Run(delegate { work(t); }); }
            catch (OperationCanceledException) { error = "Stopped."; }
            catch (Exception ex) { error = cancel.IsCancellationRequested ? "Stopped." : Ui.Message(ex); }
            cancel = null;
            if (IsDisposed) return false;
            paint.Stop();
            pending = null;
            foreach (Control c in Actions.Controls) c.Enabled = c != Stop;
            Status.Text = error ?? "";
            return error == null;
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            Status.Height = Status.Font.Height + 12;
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (cancel != null) cancel.Cancel();
            base.OnFormClosing(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) paint.Dispose();
            base.Dispose(disposing);
        }
    }

    /// <summary>The "Folder sync" tab.</summary>
    class SyncPanel : UserControl
    {
        class Live { public string Text; public CancellationTokenSource Cancel; public bool NeedsOk; public DateTime NotBefore; }

        readonly AppConfig config;
        readonly MountManager manager;
        readonly Action<string, string> notify;
        readonly ListView list = Ui.List("Name", 120, "On this PC", 200, "On the NAS", 180, "How", 65, "Status", 250);
        readonly Dictionary<string, Live> live = new Dictionary<string, Live>();
        readonly SemaphoreSlim one = new SemaphoreSlim(1);
        readonly Button edit, remove, run, stop;

        public SyncPanel(AppConfig cfg, MountManager mgr, Action<string, string> notifyUser)
        {
            config = cfg; manager = mgr; notify = notifyUser;
            Dock = DockStyle.Fill;
            list.MultiSelect = false;
            edit = Ui.Button("Edit...", delegate { EditJob(); });
            remove = Ui.Button("Remove", delegate { RemoveJob(); });
            run = Ui.Button("Sync now", delegate { Start(Selected(), true); });
            stop = Ui.Button("Stop", delegate { SyncJob j = Selected(); if (j != null && Get(j).Cancel != null) Get(j).Cancel.Cancel(); });
            Controls.Add(list);
            Controls.Add(Ui.Bar(DockStyle.Top, Ui.Button("Add...", delegate { AddJob(new SyncJob()); }), edit, remove, run, stop,
                Ui.Button("Suggestions...", delegate { Suggest(); }), Ui.Button("Tidy NAS...", delegate { Tidy(); })));
            list.SelectedIndexChanged += delegate { Buttons(); };
            list.DoubleClick += delegate { EditJob(); };
            Fill();
        }

        Live Get(SyncJob j)
        {
            Live l;
            if (!live.TryGetValue(j.Id, out l)) live[j.Id] = l = new Live();
            return l;
        }

        SyncJob Selected() { return list.SelectedItems.Count == 0 ? null : (SyncJob)list.SelectedItems[0].Tag; }
        DriveConfig Drive(SyncJob j) { return config.Drives.Find(delegate(DriveConfig d) { return d.Id == j.DriveId; }); }
        bool Connected(DriveConfig d) { return d != null && manager.Get(d.Id).Status == DriveStatus.Connected; }
        public bool AnyRunning { get { foreach (Live l in live.Values) if (l.Cancel != null) return true; return false; } }
        public void StopAll() { foreach (Live l in live.Values) if (l.Cancel != null) l.Cancel.Cancel(); }

        public bool UsesDrive(DriveConfig d) { return config.Syncs.Exists(delegate(SyncJob j) { return j.DriveId == d.Id; }); }

        void Fill()
        {
            SyncJob keep = Selected();
            list.Items.Clear();
            foreach (SyncJob j in config.Syncs)
            {
                DriveConfig d = Drive(j);
                ListViewItem it = new ListViewItem(new string[] { j.Name, j.Local, (d == null ? "?:" : d.Letter + ":") + "\\" + j.Remote, j.ModeLabel, "" });
                it.Tag = j;
                it.Selected = j == keep;
                list.Items.Add(it);
            }
            Refresh2();
        }

        void Refresh2()
        {
            foreach (ListViewItem it in list.Items)
            {
                SyncJob j = (SyncJob)it.Tag;
                Live l = Get(j);
                string s = l.Text ?? j.LastResult ?? (j.Approved ? "Not run yet" : "Press Sync now to see a preview");
                if (it.SubItems[4].Text != s) it.SubItems[4].Text = s;
            }
            Buttons();
        }

        void Buttons()
        {
            SyncJob j = Selected();
            bool busy = j != null && Get(j).Cancel != null;
            edit.Enabled = remove.Enabled = run.Enabled = j != null && !busy;
            stop.Enabled = busy;
        }

        public void AddJob(SyncJob j)
        {
            if (config.Drives.Count == 0) { Ui.Tell(this, "Add a NAS drive on the Drives tab first."); return; }
            using (SyncForm f = new SyncForm(j, config, true))
            {
                if (f.ShowDialog(this) != DialogResult.OK) return;
                config.Syncs.Add(j);
                Store.Save(config);
                Fill();
                list.Items[list.Items.Count - 1].Selected = true;
                Start(j, true);
            }
        }

        void EditJob()
        {
            SyncJob j = Selected();
            if (j == null || Get(j).Cancel != null) return;
            using (SyncForm f = new SyncForm(j, config, false))
            {
                if (f.ShowDialog(this) != DialogResult.OK) return;
                Get(j).NeedsOk = false;
                Store.Save(config);
                Fill();
            }
        }

        void RemoveJob()
        {
            SyncJob j = Selected();
            if (j == null || !Ui.Ask(this, "Stop syncing \"" + j.Name + "\"? The files on this PC and on the NAS stay where they are.")) return;
            config.Syncs.Remove(j);
            SyncEngine.ForgetState(j);
            Store.Save(config);
            Fill();
        }

        void Suggest()
        {
            DriveConfig d = config.Drives.Find(Connected);
            if (d == null) { Ui.Tell(this, "Connect a NAS drive first."); return; }
            SyncJob add;
            using (SuggestForm f = new SuggestForm(config, d)) { f.ShowDialog(this); add = f.Chosen; }
            if (add != null) AddJob(add);
        }

        void Tidy()
        {
            DriveConfig d = config.Drives.Find(Connected);
            if (d == null) { Ui.Tell(this, "Connect a NAS drive first."); return; }
            if (AnyRunning) { Ui.Tell(this, "Wait for the running sync to finish first."); return; }
            using (TidyForm f = new TidyForm(config, d)) f.ShowDialog(this);
        }

        /// <summary>Called every few seconds: starts syncs that are due.</summary>
        public void Tick()
        {
            Refresh2();
            // A dialog may be moving files around; let it finish first.
            if (Form.ActiveForm != null && Form.ActiveForm.Modal) return;
            foreach (SyncJob j in config.Syncs)
                if (j.EveryMinutes > 0 && j.Approved && !Get(j).NeedsOk && Get(j).Cancel == null && Connected(Drive(j)) &&
                    DateTime.UtcNow >= Get(j).NotBefore &&
                    DateTime.UtcNow.Ticks - j.LastRun >= j.EveryMinutes * TimeSpan.TicksPerMinute) Start(j, false);
        }

        async void Start(SyncJob j, bool asked)
        {
            if (j == null || Get(j).Cancel != null) return;
            DriveConfig d = Drive(j);
            if (!Connected(d))
            {
                if (asked) Ui.Tell(this, "The NAS drive for this sync is not connected.");
                return;
            }
            Live l = Get(j);
            CancellationTokenSource cancel = l.Cancel = new CancellationTokenSource();
            l.Text = "Waiting...";
            Refresh2();
            string root = Ui.Root(d), result = null;
            bool held = false, finished = false;
            Action<string> progress = delegate(string s) { l.Text = s; };
            try
            {
                await one.WaitAsync(cancel.Token);
                held = true;
                string distro = Wsl.Distro(j.Local);
                if (!asked && distro != null && !await Task.Run(delegate { return Wsl.IsRunning(distro); }))
                {
                    // Opening the folder would start Linux just for this; wait until it is in use.
                    l.NotBefore = DateTime.UtcNow.AddMinutes(5);
                    return;
                }
                SyncPlan p = await Task.Run(delegate { return SyncEngine.Plan(j, Fs.Join(root, j.Remote), cancel.Token, progress); });
                if (asked && (!j.Approved || p.Warning != null))
                {
                    l.Text = "Waiting for your OK";
                    Refresh2();
                    using (PlanForm f = new PlanForm(j, p))
                        if (f.ShowDialog(this) != DialogResult.OK) { l.Text = null; return; }
                    j.Approved = true;
                    l.NeedsOk = false;
                }
                else if (p.Warning != null)
                {
                    l.NeedsOk = true;
                    result = "Paused: " + p.Warning + " Press Sync now to review.";
                    notify(j.Name, p.Warning + " Nothing was changed. Open NasDrive to review.");
                    return;
                }
                SyncResult r = await Task.Run(delegate { return SyncEngine.Execute(j, p, Fs.Join(root, Holding.FolderName), cancel.Token, progress); });
                finished = !r.Cancelled;
                List<string> problems = new List<string>(p.Errors);
                problems.AddRange(r.Errors);
                result = (r.Cancelled ? "Stopped" : "Done") + " " + DateTime.Now.ToString("g") + ", " + r.Done + " changed" +
                    (problems.Count > 0 ? ", " + problems.Count + " problem(s), see log" : "");
                Log(j, p, r, problems);
                if (problems.Count > 0 && asked) Ui.Tell(this, "\"" + j.Name + "\" finished with " + problems.Count + " problem(s):\n\n" +
                    string.Join("\n", problems.GetRange(0, Math.Min(12, problems.Count))));
            }
            catch (OperationCanceledException) { result = "Stopped " + DateTime.Now.ToString("g"); }
            catch (Exception ex)
            {
                result = cancel.IsCancellationRequested ? "Stopped " + DateTime.Now.ToString("g") : "Error: " + Ui.Message(ex);
                if (asked && !cancel.IsCancellationRequested) Ui.Tell(this, "\"" + j.Name + "\" could not run:\n\n" + Ui.Message(ex));
            }
            finally
            {
                if (held) one.Release();
                l.Cancel = null;
                l.Text = null;
                if (result != null)
                {
                    j.LastResult = result;
                    if (finished || !asked) j.LastRun = DateTime.UtcNow.Ticks;
                    Store.Save(config);
                }
                if (!IsDisposed) Refresh2();
            }
        }

        static void Log(SyncJob j, SyncPlan p, SyncResult r, List<string> problems)
        {
            if (p.Ops.Count == 0 && problems.Count == 0) return;
            try
            {
                string file = Path.Combine(Paths.Logs, "sync-" + SyncEngine.SafeName(j.Name) + ".log");
                if (File.Exists(file) && new FileInfo(file).Length > 5000000) File.Delete(file);
                using (StreamWriter w = new StreamWriter(file, true))
                {
                    w.WriteLine("== " + DateTime.Now.ToString("s") + "  planned " + p.Ops.Count + ", done " + r.Done + ", failed " + r.Failed);
                    foreach (SyncOp o in p.Ops) w.WriteLine(o.Label + "\t" + o.Rel);
                    foreach (string e in problems) w.WriteLine("PROBLEM\t" + e);
                }
            }
            catch (Exception) { }
        }
    }

    /// <summary>Shows what a sync would do before it does it.</summary>
    class PlanForm : Form
    {
        const int Limit = 3000;

        public PlanForm(SyncJob j, SyncPlan p)
        {
            Ui.Dialog(this, "Preview: " + j.Name, 820, 500);
            TabControl tabs = new TabControl();
            tabs.Dock = DockStyle.Fill;

            ListView ops = Ui.List("What", 170, "File or folder", 500, "Size", 90);
            ops.BeginUpdate();
            for (int i = 0; i < p.Ops.Count && i < Limit; i++)
            {
                SyncOp o = p.Ops[i];
                ListViewItem it = new ListViewItem(new string[] { o.Label, o.Rel + (o.IsDir ? "\\  (" + o.Count + " files)" : ""), Fs.SizeText(o.Size) });
                if (o.Kind == OpKind.RemoveNas || o.Kind == OpKind.RemovePc) it.ForeColor = Color.Firebrick;
                ops.Items.Add(it);
            }
            if (p.Ops.Count > Limit) ops.Items.Add("... and " + (p.Ops.Count - Limit) + " more");
            ops.EndUpdate();
            ListView skipped = Ui.List("Left out", 420, "Why", 340);
            skipped.BeginUpdate();
            for (int i = 0; i < p.Skipped.Count && i < Limit; i++)
                skipped.Items.Add(new ListViewItem(new string[] { p.Skipped[i].Rel + (p.Skipped[i].IsDir ? "\\" : ""), p.Skipped[i].Reason }));
            foreach (string e in p.Errors) skipped.Items.Add(new ListViewItem(new string[] { e, "could not be read" }));
            skipped.EndUpdate();

            tabs.TabPages.Add("Changes (" + p.Ops.Count + ")");
            tabs.TabPages.Add("Left out (" + (p.Skipped.Count + p.Errors.Count) + ")");
            tabs.TabPages[0].Controls.Add(ops);
            tabs.TabPages[1].Controls.Add(skipped);

            Label top = new Label();
            top.Dock = DockStyle.Top;
            top.AutoSize = true;
            top.MaximumSize = new Size(800, 0);
            top.Padding = new Padding(8);
            top.Text = p.Summary() + "." + (p.Warning == null ? "" : "\n" + p.Warning + " Check that this is what you want.") +
                (p.Removals == 0 ? "" : "\nRemoved files wait " + Holding.KeepDays + " days in \"" + Holding.FolderName + "\" before they are deleted.");
            if (p.Warning != null) top.ForeColor = Color.Firebrick;

            Button ok = Ui.Button("Run sync", null), cancel = Ui.Button("Cancel", null);
            ok.DialogResult = DialogResult.OK;
            cancel.DialogResult = DialogResult.Cancel;
            CancelButton = cancel;
            Controls.Add(tabs);
            Controls.Add(top);
            Controls.Add(Ui.Bar(DockStyle.Bottom, ok, cancel));
        }
    }

    class SyncForm : Form
    {
        static readonly string[] Modes = { "copy", "mirror", "twoway" };
        static readonly string[] ModeNames = { "Copy to the NAS", "Mirror to the NAS", "Two-way sync" };
        static readonly string[] ModeHelp = {
            "New and changed files go to the NAS. Nothing is ever removed from it, so you can free up space here later.",
            "The NAS folder is kept identical to this one: files you remove here are removed there too (held for 30 days).",
            "Changes on either side go to the other, including removals. If both changed, both versions are kept." };
        static readonly string[] Gits = { "main", "skip", "any" };
        static readonly string[] GitNames = {
            "Only while on the main branch", "Leave out code projects", "Copy whatever is checked out" };
        static readonly int[] Minutes = { 0, 15, 60, 360, 1440 };
        static readonly string[] Times = { "Only when I press Sync now", "Every 15 minutes", "Every hour", "Every 6 hours", "Every day" };

        readonly SyncJob job;
        readonly AppConfig config;
        readonly TableLayoutPanel grid = new TableLayoutPanel();
        readonly TextBox name = new TextBox(), local = new TextBox(), remote = new TextBox(), exclude = new TextBox();
        readonly ComboBox drive = new ComboBox(), mode = new ComboBox(), git = new ComboBox(), every = new ComboBox();
        readonly CheckBox dev = new CheckBox(), system = new CheckBox();
        readonly NumericUpDown max = new NumericUpDown();
        readonly Label help = Ui.Note("", 430);
        string suggested;

        public SyncForm(SyncJob j, AppConfig cfg, bool isNew)
        {
            job = j; config = cfg;
            Ui.Dialog(this, isNew ? "Add folder sync" : "Edit folder sync", 100, 100);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Padding = new Padding(10);
            grid.ColumnCount = 2;
            grid.AutoSize = true;
            grid.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            grid.Dock = DockStyle.Fill;

            foreach (ComboBox c in new ComboBox[] { drive, mode, git, every }) c.DropDownStyle = ComboBoxStyle.DropDownList;
            foreach (DriveConfig d in config.Drives) drive.Items.Add(d.Letter + ":  " + d.Name);
            mode.Items.AddRange(ModeNames);
            git.Items.AddRange(GitNames);
            every.Items.AddRange(Times);
            dev.Text = "Development leftovers (node_modules, caches, build output, Python environments)";
            system.Text = "System and temporary files (Thumbs.db, .DS_Store, ~$..., unfinished downloads)";
            dev.AutoSize = system.AutoSize = true;
            exclude.Multiline = true;
            exclude.Height = 70;
            exclude.ScrollBars = ScrollBars.Vertical;
            exclude.AcceptsReturn = true;
            max.Maximum = 1000000;

            Row("Folder on this PC", Pair(local, Ui.Button("...", delegate
            {
                using (FolderBrowserDialog f = new FolderBrowserDialog())
                {
                    f.SelectedPath = local.Text;
                    if (f.ShowDialog(this) == DialogResult.OK) { local.Text = f.SelectedPath; Suggest(); }
                }
            })));
            local.Leave += delegate { local.Text = FromWsl(local.Text.Trim()); Suggest(); };
            if (Wsl.Distros().Count > 0) Row("", Ui.Note("WSL folders work too: type /home/me/folder or ~/folder.", 430));
            Row("Name", name);
            Row("NAS drive", drive);
            Row("Folder on the NAS", remote);
            Row("How", mode);
            Row("", help);
            Row("When", every);
            Row("Leave out", dev);
            Row("", system);
            Row("Code projects", git);
            Row("", Ui.Note("Git history, other branches and extra checkouts (worktrees) are never copied.", 430));
            Row("Also leave out", exclude);
            Row("", Pair(Ui.Button("Choose folders and file types...", delegate { Choose(); }),
                Ui.Note("One per line:  *.iso   Old\\   Photos\\Raw\\", 260)));
            Row("Skip files over (MB)", Pair(max, Ui.Note("0 = no limit", 200)));
            Button ok = Ui.Button("Save", delegate { if (Apply()) { DialogResult = DialogResult.OK; Close(); } });
            Button cancel = Ui.Button("Cancel", null);
            cancel.DialogResult = DialogResult.Cancel;
            CancelButton = cancel;
            Row("", Pair(ok, cancel));
            Controls.Add(grid);

            local.Text = j.Local;
            name.Text = j.Name;
            remote.Text = j.Remote;
            drive.SelectedIndex = config.Drives.Count == 0 ? -1 : Math.Max(0, config.Drives.FindIndex(delegate(DriveConfig d) { return d.Id == j.DriveId; }));
            mode.SelectedIndexChanged += delegate { help.Text = ModeHelp[mode.SelectedIndex]; };
            mode.SelectedIndex = Math.Max(0, Array.IndexOf(Modes, j.Mode));
            git.SelectedIndex = Math.Max(0, Array.IndexOf(Gits, j.GitMode));
            every.SelectedIndex = Math.Max(0, Array.IndexOf(Minutes, j.EveryMinutes));
            dev.Checked = j.SkipDev;
            system.Checked = j.SkipSystem;
            max.Value = Math.Min(max.Maximum, Math.Max(0, j.MaxFileMb));
            exclude.Lines = j.Exclude.ToArray();
            Suggest();
        }

        void Row(string label, Control c)
        {
            int r = grid.RowCount++;
            Label l = new Label();
            l.Text = label;
            l.AutoSize = true;
            l.Anchor = AnchorStyles.Left;
            l.Margin = new Padding(3, 6, 12, 6);
            if (c is TextBox || c is ComboBox) c.Width = 430;
            c.Anchor = AnchorStyles.Left;
            grid.Controls.Add(l, 0, r);
            grid.Controls.Add(c, 1, r);
        }

        static Control Pair(Control a, Control b)
        {
            FlowLayoutPanel p = new FlowLayoutPanel();
            p.AutoSize = true;
            p.WrapContents = false;
            p.Margin = new Padding(0);
            if (a is TextBox) a.Width = 385;
            p.Controls.Add(a);
            p.Controls.Add(b);
            if (b is Label) b.Margin = new Padding(3, 9, 3, 3);
            return p;
        }

        static string FromWsl(string path)
        {
            try { return Wsl.ToWindows(path); } catch (IOException) { return path; }
        }

        void Suggest()
        {
            string l = local.Text.Trim().TrimEnd('\\');
            if (l.Length < 3) return;
            if (name.Text.Trim().Length == 0) name.Text = Path.GetFileName(l);
            if (remote.Text.Trim().Length == 0 || remote.Text == suggested) remote.Text = suggested = Organizer.SuggestRemote(l, null);
        }

        void Choose()
        {
            if (!Directory.Exists(local.Text.Trim())) { Ui.Tell(this, "Choose the folder on this PC first."); return; }
            using (ChooseForm f = new ChooseForm(local.Text.Trim().TrimEnd('\\'), exclude.Lines))
                if (f.ShowDialog(this) == DialogResult.OK) exclude.Lines = f.Result.ToArray();
        }

        bool Fail(Control c, string message)
        {
            Ui.Tell(this, message);
            c.Focus();
            return false;
        }

        bool Apply()
        {
            string l = FromWsl(local.Text.Trim()).TrimEnd('\\'), n = name.Text.Trim(), r = remote.Text.Trim().Replace('/', '\\').Trim('\\');
            bool wsl = Wsl.IsWslPath(l);
            if (l.Length < 4 || l[1] != ':' && !wsl || wsl && l.Split('\\').Length < 6 || !Directory.Exists(l))
                return Fail(local, "Choose an existing folder on this PC or in WSL (not a whole disk).");
            l = Path.GetFullPath(l);
            if (n.Length == 0) return Fail(name, "Give this sync a name.");
            if (config.Syncs.Exists(delegate(SyncJob o) { return o.Id != job.Id && string.Equals(o.Name, n, StringComparison.OrdinalIgnoreCase); }))
                return Fail(name, "Another sync already uses that name.");
            if (drive.SelectedIndex < 0) return Fail(drive, "Choose a NAS drive.");
            DriveConfig d = config.Drives[drive.SelectedIndex];
            if (r.Length == 0) return Fail(remote, "Enter a folder on the NAS. Syncing into the top of the drive would mix everything together.");
            foreach (string part in r.Split('\\'))
                if (part.Trim().Length == 0 || part != part.Trim() || part.EndsWith(".") || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || Junk.IsSystemDir(part))
                    return Fail(remote, "\"" + part + "\" cannot be used as a folder name on the NAS.");
            foreach (DriveConfig x in config.Drives)
                if (!wsl && string.Equals(l.Substring(0, 1), x.Letter, StringComparison.OrdinalIgnoreCase))
                    return Fail(local, "That folder is on the NAS already. Choose a folder on this PC.");
            foreach (SyncJob o in config.Syncs)
                if (o.Id != job.Id && o.DriveId == d.Id && (Advisor.Inside(o.Remote, r) || Advisor.Inside(r, o.Remote)))
                    return Fail(remote, "\"" + o.Name + "\" already uses that place on the NAS. Two syncs in one folder would undo each other.");

            string m = Modes[mode.SelectedIndex];
            if (!string.Equals(job.Local, l, StringComparison.OrdinalIgnoreCase) || job.DriveId != d.Id || job.Mode != m ||
                !string.Equals(job.Remote, r, StringComparison.OrdinalIgnoreCase)) SyncEngine.ForgetState(job);
            job.Local = l;
            job.Name = n;
            job.DriveId = d.Id;
            job.Remote = r;
            job.Mode = m;
            job.GitMode = Gits[git.SelectedIndex];
            job.EveryMinutes = Minutes[every.SelectedIndex];
            job.SkipDev = dev.Checked;
            job.SkipSystem = system.Checked;
            job.MaxFileMb = (int)max.Value;
            job.Exclude = new List<string>();
            foreach (string x in exclude.Lines) if (x.Trim().Length > 0) job.Exclude.Add(x.Trim());
            job.Approved = false; // new rules, new preview
            return true;
        }
    }

    /// <summary>Tick boxes for subfolders and file types; the result is a list of "leave out" lines.</summary>
    class ChooseForm : WorkForm
    {
        readonly string root;
        readonly TreeView tree = new TreeView();
        readonly ListView types = Ui.List("Type", 110, "Files", 80, "Size", 100);
        readonly List<string> other = new List<string>();
        readonly HashSet<string> off = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public readonly List<string> Result = new List<string>();
        bool loading;

        public ChooseForm(string folder, string[] lines)
        {
            root = folder;
            Ui.Dialog(this, "Choose what to copy", 760, 480);
            foreach (string l in lines)
            {
                string t = l.Trim().Replace('/', '\\');
                if (t.Length == 0) continue;
                bool ours = t.StartsWith("*.") && t.IndexOfAny(new char[] { '*', '?', '\\' }, 1) < 0 ||
                    t.EndsWith("\\") && t.TrimEnd('\\').Contains("\\") && t.IndexOfAny(new char[] { '*', '?' }) < 0;
                if (ours) off.Add(t[0] == '*' ? t : "\\" + t.Trim('\\') + "\\"); else other.Add(l);
            }
            tree.Dock = DockStyle.Fill;
            tree.CheckBoxes = true;
            tree.BeforeExpand += delegate(object s, TreeViewCancelEventArgs e) { Expand(e.Node); };
            tree.AfterCheck += delegate(object s, TreeViewEventArgs e) { if (!loading) Toggle(e.Node); };
            types.CheckBoxes = true;
            types.ItemChecked += delegate(object s, ItemCheckedEventArgs e)
            {
                if (loading || e.Item.Tag == null) return;
                if (e.Item.Checked) off.Remove((string)e.Item.Tag); else off.Add((string)e.Item.Tag);
            };
            SplitContainer split = new SplitContainer();
            split.Dock = DockStyle.Fill;
            split.Size = new Size(760, 400);
            split.SplitterDistance = 420;
            split.Panel1.Controls.Add(tree);
            split.Panel2.Controls.Add(types);
            Button ok = Ui.Button("OK", delegate
            {
                Result.AddRange(other);
                List<string> mine = new List<string>(off);
                mine.Sort(StringComparer.OrdinalIgnoreCase);
                // A top-level folder keeps its leading "\" so that it does not match folders of that name elsewhere.
                foreach (string o in mine) Result.Add(o[0] == '\\' && o.Trim('\\').Contains("\\") ? o.Substring(1) : o);
                DialogResult = DialogResult.OK;
                Close();
            });
            Button cancel = Ui.Button("Cancel", null);
            cancel.DialogResult = DialogResult.Cancel;
            CancelButton = cancel;
            Actions = Ui.Bar(DockStyle.Bottom, Stop); // the choice itself is usable while types are counted
            Actions.Controls.Clear();
            Controls.Add(split);
            Controls.Add(Ui.Bar(DockStyle.Top, Ui.Note("Untick what should not be copied. Clutter is left out by its own rules already.", 700)));
            Controls.Add(Status);
            Controls.Add(Ui.Bar(DockStyle.Bottom, ok, cancel));
            AddNodes(tree.Nodes, "");
            Shown += delegate { Count(); };
        }

        async void Count()
        {
            Dictionary<string, long[]> t = new Dictionary<string, long[]>();
            bool ok = await Work(delegate(CancellationToken c)
            {
                SyncJob rules = new SyncJob();
                rules.GitMode = "any";
                ScanResult s = Scanner.Scan(root, rules, true, c, delegate(int n) { Report("Counting file types: " + n + " files"); });
                foreach (KeyValuePair<string, FileEntry> f in s.Files)
                {
                    string x = Junk.Extension(f.Key.Substring(f.Key.LastIndexOf('\\') + 1));
                    if (x.Length == 0) continue;
                    long[] v;
                    if (!t.TryGetValue(x, out v)) t[x] = v = new long[2];
                    v[0]++; v[1] += f.Value.Size;
                }
            });
            if (!ok) return;
            foreach (string o in off) if (o[0] == '*' && !t.ContainsKey(o.Substring(1).ToLowerInvariant())) t[o.Substring(1).ToLowerInvariant()] = new long[2];
            List<string> keys = new List<string>(t.Keys);
            keys.Sort(delegate(string a, string b) { return t[b][1].CompareTo(t[a][1]); });
            loading = true;
            foreach (string k in keys)
            {
                ListViewItem it = new ListViewItem(new string[] { k, t[k][0].ToString(), Fs.SizeText(t[k][1]) });
                it.Checked = !off.Contains("*" + k);
                types.Items.Add(it);
                it.Tag = "*" + k;
            }
            loading = false;
        }

        void AddNodes(TreeNodeCollection nodes, string rel)
        {
            loading = true;
            try
            {
                foreach (FileEntry e in Fs.List(Fs.Join(root, rel)))
                {
                    if (!e.IsDir || e.IsLink || Junk.IsSystemDir(e.Name) || Junk.IsVersionControl(e.Name)) continue;
                    string r = rel.Length == 0 ? e.Name : rel + "\\" + e.Name;
                    TreeNode n = nodes.Add(e.Name);
                    n.Tag = r;
                    n.Checked = !off.Contains("\\" + r + "\\") && (n.Parent == null || n.Parent.Checked);
                    n.Nodes.Add("...");
                }
            }
            catch (IOException) { }
            loading = false;
        }

        void Expand(TreeNode n)
        {
            if (n.Nodes.Count != 1 || n.Nodes[0].Tag != null) return;
            n.Nodes.Clear();
            AddNodes(n.Nodes, (string)n.Tag);
        }

        void Toggle(TreeNode n)
        {
            if (n.Tag == null) return;
            string key = "\\" + (string)n.Tag + "\\";
            if (n.Checked)
            {
                off.Remove(key);
                // Ticking something inside an unticked folder brings the folder back too.
                if (n.Parent != null && !n.Parent.Checked) n.Parent.Checked = true;
            }
            else off.Add(key);
            loading = true;
            foreach (TreeNode c in n.Nodes) SetChecked(c, n.Checked);
            loading = false;
        }

        void SetChecked(TreeNode n, bool on)
        {
            n.Checked = on && (n.Tag == null || !off.Contains("\\" + (string)n.Tag + "\\"));
            foreach (TreeNode c in n.Nodes) SetChecked(c, n.Checked);
        }
    }
}
