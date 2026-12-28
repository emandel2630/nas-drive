using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace NasDrive
{
    static class Look
    {
        public static readonly Color Blue = Color.FromArgb(38, 110, 200), Green = Color.FromArgb(46, 145, 76),
            Red = Color.FromArgb(200, 55, 55), Amber = Color.FromArgb(205, 130, 0), Quiet = Color.FromArgb(130, 136, 145),
            Band = Color.FromArgb(232, 239, 249), Line = Color.FromArgb(222, 226, 232), Pane = Color.FromArgb(246, 248, 251),
            Ink = Color.FromArgb(32, 38, 46);

        public static Button Big(string text, Color color, EventHandler click)
        {
            Button b = Ui.Button(text, click);
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderSize = 0;
            b.BackColor = color;
            b.ForeColor = Color.White;
            b.UseVisualStyleBackColor = false;
            b.Font = new Font(SystemFonts.MessageBoxFont.FontFamily, SystemFonts.MessageBoxFont.Size + 2, FontStyle.Bold);
            b.Padding = new Padding(14, 5, 14, 5);
            b.EnabledChanged += delegate { b.BackColor = b.Enabled ? color : Color.FromArgb(200, 206, 214); };
            return b;
        }

        public static Button Small(string text, EventHandler click)
        {
            Button b = Ui.Button(text, click);
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderColor = Line;
            b.BackColor = Color.White;
            b.ForeColor = Ink;
            b.Padding = new Padding(4, 2, 4, 2);
            b.Margin = new Padding(3, 7, 3, 3);
            return b;
        }
    }

    /// <summary>A tree of this whole PC. A tick means "keep this on the NAS"; unticking a subfolder leaves it out.</summary>
    class FolderTree : TreeView
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct Item
        {
            public int Mask;
            public IntPtr Handle;
            public int State, StateMask;
            public IntPtr Text;
            public int TextMax, Image, SelectedImage, Children;
            public IntPtr Param;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, ref Item l);
        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
        static extern int SetWindowTheme(IntPtr h, string app, string id);

        readonly AppConfig config;
        bool loading;
        public event Action<string, bool> Ticked;

        public FolderTree(AppConfig cfg)
        {
            config = cfg;
            Dock = DockStyle.Fill;
            CheckBoxes = true;
            BorderStyle = BorderStyle.None;
            BackColor = Look.Pane;
            ForeColor = Look.Ink;
            HideSelection = false;
            ShowLines = false;
            FullRowSelect = true;
            ItemHeight = Font.Height + 9;
            Group("My folders", delegate(TreeNode g)
            {
                foreach (Environment.SpecialFolder f in new Environment.SpecialFolder[] {
                    Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolder.MyDocuments, Environment.SpecialFolder.MyPictures,
                    Environment.SpecialFolder.MyMusic, Environment.SpecialFolder.MyVideos })
                    Folder(g.Nodes, null, Environment.GetFolderPath(f));
                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                Folder(g.Nodes, null, Path.Combine(home, "Downloads"));
                Folder(g.Nodes, "Everything in " + Path.GetFileName(home), home);
            });
            Group("Disks", delegate(TreeNode g)
            {
                foreach (DriveInfo d in DriveInfo.GetDrives())
                    if (d.DriveType == DriveType.Fixed || d.DriveType == DriveType.Removable) Folder(g.Nodes, d.Name, d.Name.TrimEnd('\\'));
            });
            if (Wsl.Distros().Count > 0) Group("Linux (WSL)", delegate(TreeNode g)
            {
                foreach (KeyValuePair<string, int> d in Wsl.Distros())
                {
                    TreeNode n = g.Nodes.Add(d.Key);
                    n.Tag = "wsl:" + d.Key; // the home folder is looked up when opened, because that starts Linux
                    n.Nodes.Add("...");
                }
            });
            Nodes[0].Expand();
        }

        void Group(string title, Action<TreeNode> fill)
        {
            TreeNode g = Nodes.Add(title);
            g.NodeFont = new Font(Font, FontStyle.Bold);
            g.Text = title + "  "; // bold text is measured with the normal font
            fill(g);
        }

        static void Folder(TreeNodeCollection to, string title, string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            TreeNode n = to.Add(title ?? Path.GetFileName(path));
            n.Tag = path;
            n.Nodes.Add("...");
        }

        public static string PathOf(TreeNode n)
        {
            string p = n == null ? null : n.Tag as string;
            return p == null || p.StartsWith("wsl:") ? null : p;
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            SetWindowTheme(Handle, "explorer", null);
            BeginInvoke(new Action(RefreshTicks));
        }

        protected override void OnBeforeExpand(TreeViewCancelEventArgs e)
        {
            TreeNode n = e.Node;
            string tag = n.Tag as string;
            if (tag != null && n.Nodes.Count == 1 && n.Nodes[0].Tag == null)
            {
                Cursor = Cursors.WaitCursor;
                try
                {
                    n.Nodes.Clear();
                    if (tag.StartsWith("wsl:")) Folder(n.Nodes, null, Wsl.Home(tag.Substring(4)));
                    else
                        foreach (FileEntry f in Fs.List(tag))
                            if (f.IsDir && !f.IsLink && (f.Attributes & 6) == 0 && !Junk.IsSystemDir(f.Name) && !Junk.IsVersionControl(f.Name))
                                Folder(n.Nodes, null, tag + "\\" + f.Name);
                }
                catch (IOException ex) { n.Nodes.Add("(" + ex.Message.Trim() + ")"); }
                Cursor = Cursors.Default;
                BeginInvoke(new Action(RefreshTicks));
            }
            base.OnBeforeExpand(e);
        }

        protected override void OnBeforeCheck(TreeViewCancelEventArgs e)
        {
            if (!loading && PathOf(e.Node) == null) e.Cancel = true;
            base.OnBeforeCheck(e);
        }

        protected override void OnAfterCheck(TreeViewEventArgs e)
        {
            base.OnAfterCheck(e);
            if (loading) return;
            Action<string, bool> t = Ticked;
            string path = PathOf(e.Node);
            bool on = e.Node.Checked;
            // After the click is fully handled, since this may open a message box.
            if (t != null && path != null) BeginInvoke(new Action(delegate { t(path, on); RefreshTicks(); }));
        }

        protected override void WndProc(ref Message m)
        {
            // A double click toggles the box without telling anyone; treat it as nothing.
            if (m.Msg == 0x203) { m.Result = IntPtr.Zero; return; }
            base.WndProc(ref m);
        }

        public static SyncJob JobFor(AppConfig config, string path)
        {
            SyncJob best = null;
            foreach (SyncJob j in config.Syncs)
                if (Advisor.Inside(path, j.Local) && (best == null || j.Local.Length > best.Local.Length)) best = j;
            return best;
        }

        public void RefreshTicks()
        {
            loading = true;
            BeginUpdate();
            foreach (TreeNode n in Nodes) Refresh(n);
            EndUpdate();
            loading = false;
        }

        void Refresh(TreeNode n)
        {
            string path = PathOf(n);
            if (path == null) HideBox(n);
            else
            {
                SyncJob j = JobFor(config, path);
                bool top = j != null && string.Equals(j.Local, path, StringComparison.OrdinalIgnoreCase);
                bool on = j != null && (top || !SyncRules.IsLeftOut(j, path.Substring(j.Local.Length + 1)));
                if (n.Checked != on) n.Checked = on;
                bool inside = j == null && config.Syncs.Exists(delegate(SyncJob x) { return Advisor.Inside(x.Local, path); });
                n.ForeColor = on || inside ? Look.Blue : j != null ? Look.Quiet : Look.Ink;
            }
            foreach (TreeNode c in n.Nodes) Refresh(c);
        }

        void HideBox(TreeNode n)
        {
            if (!IsHandleCreated) return;
            Item i = new Item();
            i.Mask = 8; // state
            i.Handle = n.Handle;
            i.StateMask = 0xF000;
            SendMessage(Handle, 0x113F, IntPtr.Zero, ref i);
        }
    }

    /// <summary>The "Folder sync" tab: pick folders on the left, compare both sides on the right, synchronize.</summary>
    class SyncPanel : UserControl
    {
        class Live
        {
            public string Text, Error;
            public CancellationTokenSource Cancel;
            public bool NeedsOk;
            public DateTime NotBefore;
            public SyncPlan Plan;
        }

        class Row { public SyncJob Job; public SyncOp Op; public Skipped Out; }

        enum Kind { Add, Update, Remove, Both, Out }

        readonly AppConfig config;
        readonly MountManager manager;
        readonly Action<string, string> notify;
        readonly Dictionary<string, Live> live = new Dictionary<string, Live>();
        readonly SemaphoreSlim one = new SemaphoreSlim(1);
        readonly FolderTree tree;
        readonly DataGridView grid = new DataGridView();
        readonly List<Row> rows = new List<Row>();
        readonly CheckBox[] chips = new CheckBox[5];
        readonly Button compare, sync, stop, settings, remove;
        readonly Label detail = new Label(), total = new Label(), empty = new Label();
        readonly ProgressBar bar = new ProgressBar();
        readonly System.Windows.Forms.Timer paint = new System.Windows.Forms.Timer();
        SyncJob current;

        public SyncPanel(AppConfig cfg, MountManager mgr, Action<string, string> notifyUser)
        {
            config = cfg; manager = mgr; notify = notifyUser;
            Dock = DockStyle.Fill;
            BackColor = Color.White;
            Font = SystemFonts.MessageBoxFont;

            compare = Look.Big("Compare", Look.Blue, delegate { Compare(null); });
            sync = Look.Big("Synchronize", Look.Green, delegate { Synchronize(); });
            stop = Look.Small("Stop", delegate { StopAll(); });
            FlowLayoutPanel top = Ui.Bar(DockStyle.Top, compare, sync, stop,
                Look.Small("Suggestions...", delegate { Suggest(); }), Look.Small("Tidy NAS...", delegate { Tidy(); }));
            top.BackColor = Look.Pane;
            top.Padding = new Padding(8);

            // ---- left: which folders ----
            tree = new FolderTree(cfg);
            tree.Ticked += Tick2;
            tree.AfterSelect += delegate { string p = FolderTree.PathOf(tree.SelectedNode); Select(p == null ? null : FolderTree.JobFor(config, p)); };
            Label pick = new Label();
            pick.Text = "Tick what belongs on the NAS";
            pick.Dock = DockStyle.Top;
            pick.Padding = new Padding(8, 8, 8, 4);
            pick.Height = Font.Height + 16;
            pick.ForeColor = Look.Quiet;
            detail.Dock = DockStyle.Fill;
            detail.Padding = new Padding(8, 6, 8, 0);
            detail.ForeColor = Look.Ink;
            settings = Look.Small("Settings...", delegate { Settings(current); });
            remove = Look.Small("Stop syncing", delegate { Remove(current); });
            Panel card = new Panel();
            card.Dock = DockStyle.Bottom;
            card.Height = Font.Height * 7 + 40;
            card.BackColor = Color.White;
            card.Controls.Add(detail);
            card.Controls.Add(Ui.Bar(DockStyle.Bottom, settings, remove));
            SplitContainer split = new SplitContainer();
            split.Dock = DockStyle.Fill;
            split.Size = new Size(Ui.Scale(1000), Ui.Scale(500));
            split.FixedPanel = FixedPanel.Panel1;
            split.SplitterDistance = Ui.Scale(270);
            split.BackColor = Look.Line;
            split.Panel1.BackColor = Look.Pane;
            split.Panel1.Controls.Add(tree);
            split.Panel1.Controls.Add(pick);
            split.Panel1.Controls.Add(card);

            // ---- right: both sides ----
            BuildGrid();
            empty.Dock = DockStyle.Fill;
            empty.TextAlign = ContentAlignment.MiddleCenter;
            empty.BackColor = Color.White;
            empty.ForeColor = Look.Quiet;
            empty.Text = "Tick folders on the left, then press Compare.\nNothing is copied until you press Synchronize.";
            split.Panel2.BackColor = Color.White;
            split.Panel2.Controls.Add(grid);
            split.Panel2.Controls.Add(empty);

            // ---- bottom: totals, which also filter the list ----
            FlowLayoutPanel stats = Ui.Bar(DockStyle.Bottom);
            stats.BackColor = Look.Pane;
            Color[] colors = { Look.Green, Look.Blue, Look.Red, Look.Amber, Look.Quiet };
            for (int i = 0; i < chips.Length; i++)
            {
                CheckBox c = chips[i] = new CheckBox();
                c.Appearance = Appearance.Button;
                c.FlatStyle = FlatStyle.Flat;
                c.FlatAppearance.BorderColor = Look.Line;
                c.FlatAppearance.CheckedBackColor = Color.White;
                c.BackColor = Look.Pane;
                c.ForeColor = colors[i];
                c.AutoSize = true;
                c.Checked = i != (int)Kind.Out;
                c.CheckedChanged += delegate { FillRows(); };
                stats.Controls.Add(c);
            }
            total.AutoSize = true;
            total.Margin = new Padding(10, 9, 3, 3);
            total.ForeColor = Look.Ink;
            stats.Controls.Add(total);
            bar.Dock = DockStyle.Bottom;
            bar.Height = 6;
            bar.Visible = false;

            Controls.Add(split);
            Controls.Add(top);
            Controls.Add(bar);
            Controls.Add(stats);
            paint.Interval = 250;
            paint.Tick += delegate { Progress(); };
            paint.Start();
            FillRows();
            Select(null);
        }

        // ---- grid -----------------------------------------------------------

        void BuildGrid()
        {
            grid.Dock = DockStyle.Fill;
            grid.VirtualMode = true;
            grid.ReadOnly = true;
            grid.AllowUserToAddRows = grid.AllowUserToDeleteRows = grid.AllowUserToResizeRows = grid.RowHeadersVisible = false;
            grid.AllowUserToOrderColumns = false;
            grid.BorderStyle = BorderStyle.None;
            grid.BackgroundColor = Color.White;
            grid.GridColor = Look.Line;
            grid.CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal;
            grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            grid.EnableHeadersVisualStyles = false;
            grid.ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.Single;
            grid.ColumnHeadersDefaultCellStyle.BackColor = Look.Pane;
            grid.ColumnHeadersDefaultCellStyle.ForeColor = Look.Quiet;
            grid.ColumnHeadersDefaultCellStyle.SelectionBackColor = Look.Pane;
            grid.ColumnHeadersDefaultCellStyle.Padding = new Padding(2, 5, 2, 5);
            grid.ColumnHeadersDefaultCellStyle.WrapMode = DataGridViewTriState.False;
            grid.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize;
            grid.DefaultCellStyle.SelectionBackColor = Color.FromArgb(214, 229, 248);
            grid.DefaultCellStyle.SelectionForeColor = Look.Ink;
            grid.DefaultCellStyle.ForeColor = Look.Ink;
            grid.RowTemplate.Height = Font.Height + 11;
            Column("On this PC", 0); Column("Size", 62); Column("Changed", 118);
            Column("", 54);
            Column("On the NAS", 0); Column("Size", 62); Column("Changed", 118);
            typeof(DataGridView).GetProperty("DoubleBuffered", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).SetValue(grid, true, null);
            grid.CellValueNeeded += delegate(object s, DataGridViewCellValueEventArgs e) { e.Value = Cell(rows[e.RowIndex], e.ColumnIndex); };
            grid.RowPrePaint += PaintBand;
            grid.CellPainting += PaintAction;
            grid.CellToolTipTextNeeded += delegate(object s, DataGridViewCellToolTipTextNeededEventArgs e)
            {
                if (e.RowIndex < 0 || e.RowIndex >= rows.Count) return;
                Row r = rows[e.RowIndex];
                if (r.Op != null && e.ColumnIndex == 3) e.ToolTipText = (r.Op.Skip ? "Skipped" : r.Op.Label) + " (click to " + (r.Op.Skip ? "include)" : "skip)");
            };
            grid.CellClick += delegate(object s, DataGridViewCellEventArgs e)
            {
                if (e.RowIndex < 0) return;
                Row r = rows[e.RowIndex];
                Select(r.Job);
                if (r.Op == null || e.ColumnIndex != 3 || Busy) return;
                bool skip = !r.Op.Skip;
                foreach (DataGridViewRow x in grid.SelectedRows) if (rows[x.Index].Op != null) rows[x.Index].Op.Skip = skip;
                r.Op.Skip = skip;
                grid.Invalidate();
                Totals();
            };
            grid.CellDoubleClick += delegate(object s, DataGridViewCellEventArgs e) { if (e.RowIndex >= 0 && rows[e.RowIndex].Op == null && rows[e.RowIndex].Out == null) Settings(rows[e.RowIndex].Job); };
        }

        void Column(string title, int width)
        {
            DataGridViewTextBoxColumn c = new DataGridViewTextBoxColumn();
            c.HeaderText = title;
            c.SortMode = DataGridViewColumnSortMode.NotSortable;
            if (width == 0) { c.AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill; c.MinimumWidth = Ui.Scale(110); }
            else c.Width = Ui.Scale(width);
            if (title == "Size") c.DefaultCellStyle.Alignment = c.HeaderCell.Style.Alignment = DataGridViewContentAlignment.MiddleRight;
            if (title != "On this PC" && title != "On the NAS") c.DefaultCellStyle.ForeColor = Look.Quiet;
            grid.Columns.Add(c);
        }

        static string Cell(Row r, int column)
        {
            if (r.Out != null) return column == 0 ? r.Out.Rel + (r.Out.IsDir ? "\\" : "") : column == 4 ? "Left out: " + r.Out.Reason : "";
            if (r.Op == null || column == 3) return "";
            SyncOp o = r.Op;
            FileEntry e = column < 3 ? o.Pc : o.Nas;
            bool dir = o.IsDir && column > 3;
            if (e == null && !dir) return "";
            switch (column % 4)
            {
                case 0: return dir ? o.Rel + "\\  (" + o.Count + " files)" : o.Rel;
                case 1: return Fs.SizeText(dir ? o.Size : e.Size);
                default: return dir ? "" : new DateTime(e.Time, DateTimeKind.Utc).ToLocalTime().ToString("g");
            }
        }

        static Kind KindOf(SyncOp o)
        {
            switch (o.Kind)
            {
                case OpKind.Conflict: return Kind.Both;
                case OpKind.RemoveNas:
                case OpKind.RemovePc: return Kind.Remove;
                default: return o.Pc == null || o.Nas == null ? Kind.Add : Kind.Update;
            }
        }

        string Target(SyncJob j)
        {
            DriveConfig d = Drive(j);
            return (d == null ? "?:" : d.Letter + ":") + "\\" + j.Remote;
        }

        string StateText(SyncJob j)
        {
            Live l = Get(j);
            if (l.Text != null) return l.Text;
            if (l.Error != null) return l.Error;
            if (l.Plan != null) return (l.Plan.Warning == null ? "" : l.Plan.Warning + " ") + l.Plan.Summary();
            return j.LastResult ?? "Not compared yet";
        }

        void PaintBand(object s, DataGridViewRowPrePaintEventArgs e)
        {
            Row r = rows[e.RowIndex];
            if (r.Op != null || r.Out != null) return;
            Rectangle b = new Rectangle(0, e.RowBounds.Top, grid.ClientSize.Width, e.RowBounds.Height);
            using (Brush back = new SolidBrush(Look.Band)) e.Graphics.FillRectangle(back, b);
            using (Brush mark = new SolidBrush(r.Job == current ? Look.Blue : Look.Band)) e.Graphics.FillRectangle(mark, b.Left, b.Top, 4, b.Height);
            using (Pen line = new Pen(Look.Line)) e.Graphics.DrawLine(line, b.Left, b.Bottom - 1, b.Right, b.Bottom - 1);
            TextFormatFlags f = TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix;
            string arrow = r.Job.Mode == "twoway" ? "  \u2194  " : "  \u2192  ";
            string left = r.Job.Local + arrow + Target(r.Job);
            Live l = Get(r.Job);
            bool bad = l.Error != null || l.NeedsOk || l.Plan != null && l.Plan.Warning != null;
            Rectangle a = new Rectangle(b.Left + 12, b.Top, b.Width / 2 - 12, b.Height);
            using (Font bold = new Font(Font, FontStyle.Bold)) TextRenderer.DrawText(e.Graphics, left, bold, a, Look.Ink, f);
            TextRenderer.DrawText(e.Graphics, r.Job.ModeLabel + "  \u00b7  " + StateText(r.Job), Font,
                new Rectangle(b.Left + b.Width / 2 + 8, b.Top, b.Width / 2 - 16, b.Height), bad ? Look.Red : Look.Quiet, f | TextFormatFlags.Right);
            e.Handled = true;
        }

        void PaintAction(object s, DataGridViewCellPaintingEventArgs e)
        {
            if (e.RowIndex < 0 || e.ColumnIndex != 3) return;
            Row r = rows[e.RowIndex];
            e.PaintBackground(e.CellBounds, (e.State & DataGridViewElementStates.Selected) != 0);
            e.Handled = true;
            if (r.Op == null) return;
            Kind k = KindOf(r.Op);
            Color c = r.Op.Skip ? Look.Quiet : k == Kind.Add ? Look.Green : k == Kind.Update ? Look.Blue : k == Kind.Remove ? Look.Red : Look.Amber;
            Graphics g = e.Graphics;
            SmoothingMode old = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float u = Font.Height / 16f, x = e.CellBounds.Left + e.CellBounds.Width / 2f, y = e.CellBounds.Top + e.CellBounds.Height / 2f;
            using (Pen p = new Pen(c, 2.2f * u))
            {
                p.StartCap = p.EndCap = LineCap.Round;
                if (r.Op.Skip) g.DrawLine(p, x - 6 * u, y, x + 6 * u, y);
                else if (k == Kind.Remove)
                {
                    g.DrawLine(p, x - 5 * u, y - 5 * u, x + 5 * u, y + 5 * u);
                    g.DrawLine(p, x - 5 * u, y + 5 * u, x + 5 * u, y - 5 * u);
                }
                else
                {
                    bool right = r.Op.Kind != OpKind.ToPc, left = r.Op.Kind != OpKind.ToNas;
                    g.DrawLine(p, x - 9 * u, y, x + 9 * u, y);
                    if (right) g.DrawLines(p, new PointF[] { new PointF(x + 4 * u, y - 5 * u), new PointF(x + 9 * u, y), new PointF(x + 4 * u, y + 5 * u) });
                    if (left) g.DrawLines(p, new PointF[] { new PointF(x - 4 * u, y - 5 * u), new PointF(x - 9 * u, y), new PointF(x - 4 * u, y + 5 * u) });
                }
            }
            g.SmoothingMode = old;
        }

        void FillRows()
        {
            rows.Clear();
            foreach (SyncJob j in config.Syncs)
            {
                Row band = new Row();
                band.Job = j;
                rows.Add(band);
                SyncPlan p = Get(j).Plan;
                if (p == null) continue;
                foreach (SyncOp o in p.Ops)
                    if (chips[(int)KindOf(o)].Checked) { Row r = new Row(); r.Job = j; r.Op = o; rows.Add(r); }
                if (chips[(int)Kind.Out].Checked)
                    foreach (Skipped o in p.Skipped) { Row r = new Row(); r.Job = j; r.Out = o; rows.Add(r); }
            }
            grid.RowCount = 0;
            grid.RowCount = rows.Count;
            grid.ClearSelection();
            empty.Visible = rows.Count == 0;
            if (empty.Visible) empty.BringToFront();
            Totals();
            grid.Invalidate();
        }

        void Totals()
        {
            int[] n = new int[5];
            long bytes = 0;
            int unchanged = 0;
            bool compared = false, todo = false;
            foreach (SyncJob j in config.Syncs)
            {
                SyncPlan p = Get(j).Plan;
                if (p == null) continue;
                compared = true;
                unchanged += p.Unchanged;
                n[(int)Kind.Out] += p.Skipped.Count;
                foreach (SyncOp o in p.Ops)
                {
                    if (o.Skip) continue;
                    todo = true;
                    n[(int)KindOf(o)] += o.Count;
                    if (KindOf(o) != Kind.Remove) bytes += o.Size;
                }
            }
            string[] names = { "New", "Changed", "Remove", "Changed on both", "Left out" };
            for (int i = 0; i < 5; i++) chips[i].Text = names[i] + "  " + n[i].ToString("N0");
            total.Text = compared ? Fs.SizeText(bytes) + " to copy, " + unchanged.ToString("N0") + " already the same" : "";
            compare.Enabled = !Busy && config.Syncs.Count > 0;
            sync.Enabled = !Busy && todo;
            stop.Enabled = AnyRunning;
        }

        // ---- picking folders ---------------------------------------------------

        void Tick2(string path, bool on)
        {
            if (Busy) { Ui.Tell(this, "Wait for the running sync, or press Stop, before changing folders."); return; }
            SyncJob j = FolderTree.JobFor(config, path);
            if (j != null && !string.Equals(j.Local, path, StringComparison.OrdinalIgnoreCase))
            {
                SyncRules.LeaveOut(j, path.Substring(j.Local.Length + 1), !on);
                Get(j).Plan = null;
            }
            else if (j != null) { if (!on) Remove(j); return; }
            else if (on)
            {
                SyncJob inner = config.Syncs.Find(delegate(SyncJob x) { return Advisor.Inside(x.Local, path); });
                if (inner != null) { Ui.Tell(this, "\"" + inner.Local + "\" inside this folder is ticked already. Untick it first if you want the whole folder."); return; }
                j = NewJob(path);
                string error = SyncRules.Check(j, config);
                if (error != null) { Ui.Tell(this, error); return; }
                config.Syncs.Add(j);
            }
            Saved(j);
        }

        /// <summary>A sync with sensible settings and a free place on the NAS.</summary>
        SyncJob NewJob(string path)
        {
            SyncJob j = new SyncJob();
            j.Local = path;
            DriveConfig d = config.Drives.Find(Connected) ?? (config.Drives.Count > 0 ? config.Drives[0] : null);
            j.DriveId = d == null ? null : d.Id;
            string name = Path.GetFileName(path), place = Organizer.SuggestRemote(path, null);
            j.Name = name;
            j.Remote = place;
            for (int i = 2; config.Syncs.Exists(delegate(SyncJob o) { return string.Equals(o.Name, j.Name, StringComparison.OrdinalIgnoreCase); }); i++) j.Name = name + " " + i;
            for (int i = 2; config.Syncs.Exists(delegate(SyncJob o) { return o.DriveId == j.DriveId && (Advisor.Inside(o.Remote, j.Remote) || Advisor.Inside(j.Remote, o.Remote)); }); i++) j.Remote = place + " " + i;
            return j;
        }

        void Saved(SyncJob j)
        {
            Store.Save(config);
            Select(j);
            FillRows();
            tree.RefreshTicks();
        }

        void Select(SyncJob j)
        {
            current = j;
            settings.Enabled = remove.Enabled = j != null && !Busy;
            detail.Text = j == null ? "Select a ticked folder to see where it goes." :
                j.Name + "\nto " + Target(j) + "\n" + j.ModeLabel + ", " + (j.EveryMinutes == 0 ? "when you press Synchronize" :
                    "every " + (j.EveryMinutes == 1440 ? "day" : j.EveryMinutes == 60 ? "hour" : j.EveryMinutes % 60 == 0 ? j.EveryMinutes / 60 + " hours" : j.EveryMinutes + " minutes")) +
                (j.EveryMinutes > 0 && !j.Approved ? "\nStarts after you synchronize it once" : "") +
                (j.LastRun == 0 ? "" : "\nLast: " + new DateTime(j.LastRun, DateTimeKind.Utc).ToLocalTime().ToString("g"));
            grid.Invalidate();
        }

        void Settings(SyncJob j)
        {
            if (j == null || Busy) return;
            using (SyncForm f = new SyncForm(j, config, false))
                if (f.ShowDialog(this) != DialogResult.OK) return;
            Forget(j);
            Saved(j);
        }

        void Remove(SyncJob j)
        {
            if (j == null || Busy || !Ui.Ask(this, "Stop syncing \"" + j.Name + "\"? The files on this PC and on the NAS stay where they are.")) return;
            Drop(j);
        }

        void Drop(SyncJob j)
        {
            config.Syncs.Remove(j);
            SyncEngine.ForgetState(j);
            live.Remove(j.Id);
            Saved(null);
        }

        void Forget(SyncJob j)
        {
            Live l = Get(j);
            l.Plan = null; l.Error = null; l.NeedsOk = false;
        }

        // ---- state ----------------------------------------------------------------

        Live Get(SyncJob j)
        {
            Live l;
            if (!live.TryGetValue(j.Id, out l)) live[j.Id] = l = new Live();
            return l;
        }

        DriveConfig Drive(SyncJob j) { return config.Drives.Find(delegate(DriveConfig d) { return d.Id == j.DriveId; }); }
        bool Connected(DriveConfig d) { return d != null && manager.Get(d.Id).Status == DriveStatus.Connected; }
        bool Busy { get { return AnyRunning; } }
        public bool AnyRunning { get { foreach (Live l in live.Values) if (l.Cancel != null) return true; return false; } }
        public void StopAll() { foreach (Live l in live.Values) if (l.Cancel != null) l.Cancel.Cancel(); }
        public bool UsesDrive(DriveConfig d) { return config.Syncs.Exists(delegate(SyncJob j) { return j.DriveId == d.Id; }); }

        bool wasBusy;
        void Progress()
        {
            bool busy = Busy;
            if (!busy && !wasBusy) return;
            wasBusy = busy;
            bar.Visible = busy;
            foreach (Live l in live.Values)
            {
                if (l.Cancel == null || l.Text == null) continue;
                Match m = Regex.Match(l.Text, "^(\\d+) of (\\d+):");
                bar.Style = m.Success ? ProgressBarStyle.Continuous : ProgressBarStyle.Marquee;
                if (m.Success) { bar.Maximum = int.Parse(m.Groups[2].Value); bar.Value = Math.Min(bar.Maximum, int.Parse(m.Groups[1].Value)); }
                if (l.Text != "Waiting...") total.Text = l.Text.Length > 90 ? l.Text.Substring(0, 90) + "..." : l.Text;
            }
            grid.Invalidate();
            settings.Enabled = remove.Enabled = current != null && !busy;
            compare.Enabled = !busy && config.Syncs.Count > 0;
            stop.Enabled = busy;
            if (busy) sync.Enabled = false; else Totals();
        }

        public void AddJob(SyncJob j)
        {
            if (config.Drives.Count == 0) { Ui.Tell(this, "Add a NAS drive on the Drives tab first."); return; }
            if (Busy) { Ui.Tell(this, "Wait for the running sync first."); return; }
            using (SyncForm f = new SyncForm(j, config, true))
                if (f.ShowDialog(this) != DialogResult.OK) return;
            config.Syncs.Add(j);
            Saved(j);
            Compare(j);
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
            if (Busy) { Ui.Tell(this, "Wait for the running sync to finish first."); return; }
            using (TidyForm f = new TidyForm(config, d)) f.ShowDialog(this);
        }

        // ---- compare and synchronize ------------------------------------------------

        /// <summary>Runs one step for a sync: one at a time, cancellable, with the outcome kept in its Live record.</summary>
        async Task<bool> Step(SyncJob j, Func<Live, string, CancellationToken, Action<string>, Task> body)
        {
            Live l = Get(j);
            if (l.Cancel != null) return false;
            CancellationTokenSource cancel = l.Cancel = new CancellationTokenSource();
            l.Text = "Waiting...";
            l.Error = null;
            Progress();
            bool held = false;
            try
            {
                await one.WaitAsync(cancel.Token);
                held = true;
                DriveConfig d = Drive(j);
                if (!Connected(d)) throw new Exception("The NAS drive is not connected.");
                await body(l, Ui.Root(d), cancel.Token, delegate(string s) { l.Text = s; });
                return true;
            }
            catch (Exception ex)
            {
                l.Plan = null;
                l.Error = cancel.IsCancellationRequested ? "Stopped" : "Error: " + Ui.Message(ex);
                return false;
            }
            finally
            {
                if (held) one.Release();
                l.Cancel = null;
                l.Text = null;
                if (!IsDisposed) { FillRows(); Progress(); Select(current); }
            }
        }

        async Task MakePlan(SyncJob j)
        {
            await Step(j, async delegate(Live l, string root, CancellationToken c, Action<string> progress)
            {
                l.Plan = null;
                l.Plan = await Task.Run(delegate { return SyncEngine.Plan(j, Fs.Join(root, j.Remote), c, progress); });
            });
        }

        async void Compare(SyncJob only)
        {
            foreach (SyncJob j in new List<SyncJob>(config.Syncs))
                if (only == null || j == only)
                {
                    await MakePlan(j);
                    if (Get(j).Error == "Stopped") return;
                }
        }

        async void Synchronize()
        {
            List<SyncJob> ready = config.Syncs.FindAll(delegate(SyncJob j)
            {
                return Get(j).Plan != null && Get(j).Plan.Ops.Exists(delegate(SyncOp o) { return !o.Skip; });
            });
            int removals = 0;
            string warnings = "";
            foreach (SyncJob j in ready)
            {
                foreach (SyncOp o in Get(j).Plan.Ops) if (!o.Skip && KindOf(o) == Kind.Remove) removals += o.Count;
                if (Get(j).Plan.Warning != null) warnings += "\n\n" + j.Name + ": " + Get(j).Plan.Warning;
            }
            if (removals > 0 && !Ui.Ask(this, "This removes " + removals.ToString("N0") + " files (marked with a red X). They are kept for " +
                Holding.KeepDays + " days before they are deleted." + warnings + "\n\nContinue?")) return;
            List<string> problems = new List<string>();
            foreach (SyncJob j in ready)
            {
                j.Approved = true;
                Get(j).NeedsOk = false;
                await Execute(j, problems);
                if (Get(j).Error == "Stopped") break;
            }
            if (problems.Count > 0 && !IsDisposed) Ui.Tell(this, "Finished with " + problems.Count + " problem(s):\n\n" +
                string.Join("\n", problems.GetRange(0, Math.Min(12, problems.Count))));
        }

        async Task Execute(SyncJob j, List<string> problems)
        {
            bool started = await Step(j, async delegate(Live l, string root, CancellationToken c, Action<string> progress)
            {
                SyncPlan p = l.Plan;
                l.Plan = null;
                p.Ops.RemoveAll(delegate(SyncOp o) { return o.Skip; });
                SyncResult r = await Task.Run(delegate { return SyncEngine.Execute(j, p, Fs.Join(root, Holding.FolderName), c, progress); });
                List<string> bad = new List<string>(p.Errors);
                bad.AddRange(r.Errors);
                problems.AddRange(bad);
                j.LastResult = (r.Cancelled ? "Stopped " : "Done ") + DateTime.Now.ToString("g") + ", " + r.Done.ToString("N0") + " changed" +
                    (bad.Count > 0 ? ", " + bad.Count + " problem(s), see log" : "");
                if (r.Cancelled) l.Error = "Stopped";
                Log(j, p, r, bad);
            });
            if (!started && Get(j).Error != null && Get(j).Error != "Stopped") problems.Add(j.Name + ": " + Get(j).Error);
            j.LastRun = DateTime.UtcNow.Ticks;
            Store.Save(config);
        }

        /// <summary>Called every few seconds: starts syncs that are due.</summary>
        public void Tick()
        {
            // A dialog may be moving files around, or a comparison may be on screen; do not work behind the user's back.
            if (Busy || Form.ActiveForm != null && Form.ActiveForm.Modal) return;
            foreach (SyncJob j in config.Syncs)
                if (j.EveryMinutes > 0 && j.Approved && !Get(j).NeedsOk && Get(j).Plan == null && Connected(Drive(j)) &&
                    DateTime.UtcNow >= Get(j).NotBefore &&
                    DateTime.UtcNow.Ticks - j.LastRun >= j.EveryMinutes * TimeSpan.TicksPerMinute) { Unattended(j); return; }
        }

        async void Unattended(SyncJob j)
        {
            Live l = Get(j);
            l.NotBefore = DateTime.UtcNow.AddMinutes(5);
            string distro = Wsl.Distro(j.Local);
            // Opening a WSL folder would start Linux just for this; wait until it is in use.
            if (distro != null && !await Task.Run(delegate { try { return Wsl.IsRunning(distro); } catch (Exception) { return false; } })) return;
            if (Busy) return;
            await MakePlan(j);
            if (l.Plan == null) return;
            if (l.Plan.Warning != null)
            {
                l.NeedsOk = true;
                notify(j.Name, l.Plan.Warning + " Nothing was changed. Open NasDrive to review.");
                return;
            }
            await Execute(j, new List<string>());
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

        // ---- commands from outside (see Control.cs) ----------------------------------

        /// <summary>
        /// Changes settings and compares. It can only start a sync that the user has already looked at and run once with
        /// these same rules, and never one that would trip the removal warning.
        /// </summary>
        public async Task<object> Command(Dictionary<string, object> q)
        {
            string what = Value(q, "do") ?? "list";
            if (what == "list") return Everything();
            if (Busy) throw new Exception("NasDrive is busy with a sync. Try again when it is done.");
            if (what == "folders")
            {
                List<string> f = Lines(q, "folders");
                foreach (string x in f)
                    if (x.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || x.Trim() != x || Junk.IsSystemDir(x)) throw new Exception("\"" + x + "\" is not a folder name.");
                config.NasFolders = f.Count == 0 ? null : f;
                Organizer.Use(config.NasFolders);
                Store.Save(config);
                return Everything();
            }
            if (what == "add")
            {
                string path = Wsl.ToWindows(Value(q, "local") ?? "").TrimEnd('\\');
                SyncJob n = NewJob(path);
                Apply(n, n, q);
                config.Syncs.Add(n);
                Saved(n);
                return Describe(n);
            }
            string name = Value(q, "name");
            SyncJob j = config.Syncs.Find(delegate(SyncJob x) { return string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase); });
            if (j == null) throw new Exception("There is no sync called \"" + name + "\".");
            switch (what)
            {
                case "set":
                    Apply(j, SyncRules.Clone(j), q);
                    Forget(j);
                    Saved(j);
                    return Describe(j);
                case "remove":
                    Drop(j);
                    return Everything();
                case "compare":
                case "sync":
                    await MakePlan(j);
                    Live l = Get(j);
                    if (l.Plan == null) throw new Exception(l.Error);
                    if (what == "sync")
                    {
                        if (!j.Approved) throw new Exception("The user has to look at this sync and press Synchronize once before it can be started from outside. " + l.Plan.Summary());
                        if (l.Plan.Warning != null) throw new Exception(l.Plan.Warning + " The user has to review this in NasDrive.");
                        List<string> bad = new List<string>();
                        await Execute(j, bad);
                        Dictionary<string, object> done = Describe(j);
                        done["problems"] = bad;
                        return done;
                    }
                    Dictionary<string, object> r = Describe(j);
                    r["summary"] = l.Plan.Summary();
                    r["warning"] = l.Plan.Warning;
                    List<string> first = new List<string>();
                    foreach (SyncOp o in l.Plan.Ops) if (first.Count < 100) first.Add(o.Label + ": " + o.Rel);
                    r["changes"] = first;
                    return r;
                default: throw new Exception("Unknown command \"" + what + "\". Use list, add, set, remove, compare, sync or folders.");
            }
        }

        void Apply(SyncJob j, SyncJob e, Dictionary<string, object> q)
        {
            if (Value(q, "newName") != null) e.Name = Value(q, "newName");
            if (Value(q, "local") != null) e.Local = Wsl.ToWindows(Value(q, "local"));
            if (Value(q, "nas") != null) e.Remote = Value(q, "nas");
            if (Value(q, "mode") != null) e.Mode = Value(q, "mode");
            if (Value(q, "code") != null) e.GitMode = Value(q, "code");
            if (Value(q, "everyMinutes") != null) e.EveryMinutes = int.Parse(Value(q, "everyMinutes"));
            if (Value(q, "maxFileMb") != null) e.MaxFileMb = int.Parse(Value(q, "maxFileMb"));
            if (Value(q, "skipDev") != null) e.SkipDev = bool.Parse(Value(q, "skipDev"));
            if (Value(q, "skipSystem") != null) e.SkipSystem = bool.Parse(Value(q, "skipSystem"));
            if (q.ContainsKey("leaveOut")) e.Exclude = Lines(q, "leaveOut");
            string error = SyncRules.Check(e, config);
            if (error != null) throw new Exception(error);
            if (e != j) SyncRules.Commit(j, e);
        }

        static string Value(Dictionary<string, object> q, string key)
        {
            object v;
            return q.TryGetValue(key, out v) && v != null ? v.ToString() : null;
        }

        static List<string> Lines(Dictionary<string, object> q, string key)
        {
            List<string> r = new List<string>();
            object v;
            IEnumerable list = q.TryGetValue(key, out v) && !(v is string) ? v as IEnumerable : null;
            if (list == null) throw new Exception("\"" + key + "\" must be a list.");
            foreach (object x in list) r.Add(Convert.ToString(x));
            return r;
        }

        Dictionary<string, object> Describe(SyncJob j)
        {
            Dictionary<string, object> r = new Dictionary<string, object>();
            r["name"] = j.Name; r["local"] = j.Local; r["nas"] = j.Remote; r["mode"] = j.Mode; r["everyMinutes"] = j.EveryMinutes;
            r["code"] = j.GitMode; r["skipDev"] = j.SkipDev; r["skipSystem"] = j.SkipSystem; r["maxFileMb"] = j.MaxFileMb;
            r["leaveOut"] = j.Exclude; r["approved"] = j.Approved; r["status"] = StateText(j);
            return r;
        }

        object Everything()
        {
            Dictionary<string, object> r = new Dictionary<string, object>();
            List<object> d = new List<object>();
            foreach (DriveConfig x in config.Drives) d.Add(x.Letter + ": " + x.Name + (Connected(x) ? " (connected)" : " (not connected)"));
            r["drives"] = d;
            r["folders"] = Organizer.Categories;
            r["syncs"] = config.Syncs.ConvertAll(new Converter<SyncJob, object>(Describe));
            return r;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) paint.Dispose();
            base.Dispose(disposing);
        }

        /// <summary>For --render: made-up rows, so the layout can be checked without a NAS.</summary>
        public void Sample(SyncPlan p)
        {
            Get(config.Syncs[0]).Plan = p;
            chips[(int)Kind.Out].Checked = true;
            Select(config.Syncs[0]);
            FillRows();
        }
    }
}
