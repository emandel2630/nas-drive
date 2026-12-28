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
        /// <summary>Sizes are written for a normal display; high-resolution ones have a taller system font.</summary>
        public static int Scale(int n) { return Math.Max(n, n * SystemFonts.MessageBoxFont.Height / 16); }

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

    class SyncForm : Form
    {
        static readonly string[] ModeNames = { "Copy to the NAS", "Mirror to the NAS", "Two-way sync" };
        static readonly string[] ModeHelp = {
            "New and changed files go to the NAS. Nothing is ever removed from it, so you can free up space here later.",
            "The NAS folder is kept identical to this one: files you remove here are removed there too (held for 30 days).",
            "Changes on either side go to the other, including removals. If both changed, both versions are kept." };
        static readonly string[] GitNames = {
            "Only while on the main branch", "Leave out code projects", "Copy whatever is checked out" };
        static readonly int[] Minutes = { 0, 15, 60, 360, 1440 };
        static readonly string[] Times = { "Only when I press Synchronize", "Every 15 minutes", "Every hour", "Every 6 hours", "Every day" };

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
            mode.SelectedIndex = Math.Max(0, Array.IndexOf(SyncRules.Modes, j.Mode));
            git.SelectedIndex = Math.Max(0, Array.IndexOf(SyncRules.Gits, j.GitMode));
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

        bool Apply()
        {
            SyncJob e = SyncRules.Clone(job);
            e.Local = FromWsl(local.Text.Trim());
            e.Name = name.Text;
            e.DriveId = drive.SelectedIndex < 0 ? null : config.Drives[drive.SelectedIndex].Id;
            e.Remote = remote.Text;
            e.Mode = SyncRules.Modes[mode.SelectedIndex];
            e.GitMode = SyncRules.Gits[git.SelectedIndex];
            e.EveryMinutes = Minutes[every.SelectedIndex];
            e.SkipDev = dev.Checked;
            e.SkipSystem = system.Checked;
            e.MaxFileMb = (int)max.Value;
            e.Exclude = new List<string>(exclude.Lines);
            string error = SyncRules.Check(e, config);
            if (error != null) { Ui.Tell(this, error); return false; }
            SyncRules.Commit(job, e);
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
