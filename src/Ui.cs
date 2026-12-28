using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace NasDrive
{
    static class Program
    {
        public const string AppName = "NasDrive";

        [STAThread]
        static int Main(string[] argv)
        {
            int ctl = Array.IndexOf(argv, "--ctl");
            if (ctl >= 0)
            {
                // "-" reads the command from standard input, which avoids quoting trouble.
                string json = ctl + 1 < argv.Length ? argv[ctl + 1] : "-";
                return Remote.Send(json == "-" ? Console.In.ReadToEnd() : json);
            }
            Run(argv);
            return 0;
        }

        static void Run(string[] argv)
        {
            bool startHidden = Array.IndexOf(argv, "--tray") >= 0;
            bool first;
            using (Mutex mutex = new Mutex(true, "NasDrive.SingleInstance" + Paths.Instance, out first))
            using (EventWaitHandle show = new EventWaitHandle(false, EventResetMode.AutoReset, "NasDrive.ShowWindow" + Paths.Instance))
            {
                if (!first && Array.IndexOf(argv, "--render") < 0)
                {
                    show.Set(); // bring the running copy to the front instead of starting a second one
                    return;
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Paths.Ensure();

                int render = Array.IndexOf(argv, "--render");
                if (render >= 0)
                {
                    // Developer aid: draw the windows to PNG files (off-screen) to check the layout.
                    string dir = argv[render + 1];
                    DriveConfig sample = new DriveConfig();
                    sample.Name = "Media";
                    sample.Address = "\\\\192.168.1.20\\media";
                    sample.Letter = "Z";
                    AppConfig cfg = new AppConfig();
                    cfg.Drives.Add(sample);
                    Snapshot(new MainForm(cfg), Path.Combine(dir, "main.png"));
                    foreach (string proto in new string[] { "smb", "webdav", "sftp", "ftp" })
                    {
                        sample.Protocol = proto;
                        Snapshot(new EditForm(sample, cfg.Drives, true), Path.Combine(dir, "edit-" + proto + ".png"));
                    }
                    SyncJob job = new SyncJob();
                    job.Name = "Pictures"; job.Local = Path.GetTempPath().TrimEnd('\\'); job.DriveId = sample.Id; job.Remote = "Photos\\Pictures";
                    Snapshot(new SyncForm(job, cfg, true), Path.Combine(dir, "sync-edit.png"));
                    cfg.Syncs.Add(job);
                    SyncPlan plan = new SyncPlan();
                    FileEntry older = new FileEntry(), newer = new FileEntry();
                    older.Size = 2100000; older.Time = new DateTime(2026, 5, 4).Ticks;
                    newer.Size = 2400000; newer.Time = new DateTime(2026, 6, 1).Ticks;
                    OpKind[] kinds = { OpKind.RemoveNas, OpKind.ToNas, OpKind.ToNas, OpKind.ToPc, OpKind.Conflict, OpKind.ToNas };
                    string[] files = { "Old trip", "Beach\\IMG_0001.jpg", "Beach\\IMG_0002.jpg", "Edited\\cover.psd", "notes.txt", "screen recording.mov" };
                    for (int i = 0; i < kinds.Length; i++)
                    {
                        SyncOp op = new SyncOp();
                        op.Kind = kinds[i]; op.Rel = files[i]; op.Size = 2400000;
                        if (i == 0) { op.IsDir = true; op.Count = 12; }
                        if (i > 0 && i != 3) op.Pc = newer;
                        if (i > 1 && i < 5) op.Nas = older;
                        op.Skip = i == 5;
                        plan.Ops.Add(op);
                    }
                    Skipped left = new Skipped();
                    left.Rel = "site\\node_modules"; left.IsDir = true; left.Reason = "can be recreated by its tool";
                    plan.Skipped.Add(left);
                    plan.Unchanged = 1204;
                    plan.Removals = 12;
                    Snapshot(new SyncPanelPreview(cfg, plan), Path.Combine(dir, "sync-tab.png"));
                    sample.Letter = "B"; // not a real drive, so these only show their layout
                    Snapshot(new SuggestForm(cfg, sample), Path.Combine(dir, "suggest.png"));
                    Snapshot(new TidyForm(cfg, sample), Path.Combine(dir, "tidy.png"));
                    Snapshot(new ChooseForm(Path.GetPathRoot(Environment.SystemDirectory) + "Windows\\Web", new string[] { "*.iso" }), Path.Combine(dir, "choose.png"));
                    return;
                }

                MainForm form = new MainForm(Store.Load());
                IntPtr unused = form.Handle; // create the window handle so BeginInvoke works while hidden

                Thread listener = new Thread(delegate()
                {
                    while (true)
                    {
                        show.WaitOne();
                        try { form.BeginInvoke(new Action(form.ShowWindow)); } catch (Exception) { return; }
                    }
                });
                listener.IsBackground = true;
                listener.Start();

                Remote.Listen(form.Command);
                if (!startHidden) form.ShowWindow();
                form.AutoConnectAll();
                Application.Run();
                GC.KeepAlive(mutex);
            }
        }

        static void Snapshot(Form f, string file)
        {
            f.StartPosition = FormStartPosition.Manual;
            f.Location = new Point(-30000, -30000);
            f.ShowInTaskbar = false;
            f.Show();
            Application.DoEvents();
            using (Bitmap b = new Bitmap(f.Width, f.Height))
            {
                f.DrawToBitmap(b, new Rectangle(0, 0, f.Width, f.Height));
                b.Save(file, System.Drawing.Imaging.ImageFormat.Png);
            }
            f.Dispose();
        }

        public static Icon MakeIcon()
        {
            using (Bitmap b = new Bitmap(32, 32))
            {
                using (Graphics g = Graphics.FromImage(b))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.Clear(Color.Transparent);
                    using (Brush body = new SolidBrush(Color.FromArgb(38, 110, 200)))
                    using (Brush slot = new SolidBrush(Color.FromArgb(225, 236, 250)))
                    using (Brush led = new SolidBrush(Color.FromArgb(90, 220, 120)))
                    {
                        g.FillRectangle(body, 3, 5, 26, 22);
                        g.FillRectangle(slot, 6, 8, 20, 4);
                        g.FillRectangle(slot, 6, 14, 20, 4);
                        g.FillEllipse(led, 21, 20, 5, 5);
                    }
                }
                return Icon.FromHandle(b.GetHicon());
            }
        }
    }

    /// <summary>Only for --render.</summary>
    class SyncPanelPreview : Form
    {
        public SyncPanelPreview(AppConfig cfg, SyncPlan plan)
        {
            Ui.Dialog(this, Program.AppName, Ui.Scale(1180), Ui.Scale(680));
            SyncPanel p = new SyncPanel(cfg, new MountManager(), delegate { });
            Controls.Add(p);
            p.Sample(plan);
        }
    }

    class MainForm : Form
    {
        readonly AppConfig config;
        readonly MountManager manager = new MountManager();
        readonly ListView list = new ListView();
        readonly Label status = new Label();
        readonly CheckBox startWithWindows = new CheckBox();
        readonly NotifyIcon tray = new NotifyIcon();
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        readonly Dictionary<string, DriveStatus> lastStatus = new Dictionary<string, DriveStatus>();
        Button btnEdit, btnRemove, btnConnect, btnDisconnect, btnOpen, btnRefresh;
        readonly SyncPanel syncs;
        bool exiting;
        bool installing;

        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

        public MainForm(AppConfig cfg)
        {
            config = cfg;
            Text = Program.AppName;
            Icon = Program.MakeIcon();
            Font = SystemFonts.MessageBoxFont;
            AutoScaleMode = AutoScaleMode.Font;
            StartPosition = FormStartPosition.CenterScreen;
            Size area = Screen.PrimaryScreen.WorkingArea.Size;
            ClientSize = new Size(Math.Min(Ui.Scale(1180), area.Width * 9 / 10), Math.Min(Ui.Scale(700), area.Height * 85 / 100));
            MinimumSize = new Size(Math.Min(Ui.Scale(760), ClientSize.Width), Math.Min(Ui.Scale(420), ClientSize.Height));

            FlowLayoutPanel bar = new FlowLayoutPanel();
            bar.Dock = DockStyle.Top;
            bar.AutoSize = true;
            bar.Padding = new Padding(6);
            bar.Controls.Add(MakeButton("Add...", delegate { AddDrive(); }));
            btnEdit = MakeButton("Edit...", delegate { EditDrive(); });
            btnRemove = MakeButton("Remove", delegate { RemoveDrive(); });
            btnConnect = MakeButton("Connect", delegate { ConnectDrive(Selected()); });
            btnDisconnect = MakeButton("Disconnect", delegate { DisconnectDrive(Selected()); });
            btnOpen = MakeButton("Open", delegate { OpenDrive(Selected()); });
            btnRefresh = MakeButton("Refresh", delegate { RefreshDrive(Selected()); });
            bar.Controls.AddRange(new Control[] { btnEdit, btnRemove, btnConnect, btnDisconnect, btnOpen, btnRefresh });

            list.Dock = DockStyle.Fill;
            list.View = View.Details;
            list.FullRowSelect = true;
            list.HideSelection = false;
            list.MultiSelect = false;
            list.Columns.Add("Name", 150);
            list.Columns.Add("Drive", 60);
            list.Columns.Add("Type", 70);
            list.Columns.Add("Address", 230);
            list.Columns.Add("Status", 230);
            list.SelectedIndexChanged += delegate { UpdateButtons(); };
            list.DoubleClick += delegate
            {
                DriveConfig d = Selected();
                if (d == null) return;
                if (manager.Get(d.Id).Status == DriveStatus.Connected) OpenDrive(d); else ConnectDrive(d);
            };

            TableLayoutPanel bottom = new TableLayoutPanel();
            bottom.Dock = DockStyle.Bottom;
            bottom.AutoSize = true;
            bottom.ColumnCount = 2;
            bottom.Padding = new Padding(6);
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            startWithWindows.Text = "Start with Windows";
            startWithWindows.AutoSize = true;
            startWithWindows.Checked = IsAutoStart();
            startWithWindows.CheckedChanged += delegate { SetAutoStart(startWithWindows.Checked); };
            status.AutoSize = true;
            status.Anchor = AnchorStyles.Right;
            status.ForeColor = SystemColors.GrayText;
            bottom.Controls.Add(startWithWindows, 0, 0);
            bottom.Controls.Add(status, 1, 0);

            syncs = new SyncPanel(config, manager, delegate(string title, string text)
            {
                if (!Visible) tray.ShowBalloonTip(5000, title, text, ToolTipIcon.Warning);
            });
            TabControl tabs = new TabControl();
            tabs.Dock = DockStyle.Fill;
            tabs.TabPages.Add("Drives");
            tabs.TabPages.Add("Folder sync");
            tabs.TabPages[0].Controls.Add(list);
            tabs.TabPages[0].Controls.Add(bar);
            tabs.TabPages[1].Controls.Add(syncs);
            if (config.Drives.Count > 0) tabs.SelectedIndex = 1;
            Controls.Add(tabs);
            Controls.Add(bottom);

            tray.Icon = Icon;
            tray.Text = Program.AppName;
            tray.Visible = true;
            tray.DoubleClick += delegate { ShowWindow(); };
            ContextMenuStrip menu = new ContextMenuStrip();
            menu.Opening += delegate { BuildTrayMenu(menu); };
            menu.Items.Add("Open " + Program.AppName); // placeholder so the menu can open the first time
            tray.ContextMenuStrip = menu;

            manager.Changed += delegate
            {
                try { BeginInvoke(new Action(RefreshList)); } catch (Exception) { }
            };
            timer.Interval = 3000;
            timer.Tick += delegate
            {
                foreach (DriveConfig d in manager.Tick(config.Drives)) StartConnect(d, false);
                syncs.Tick();
                ShareWithWsl();
            };
            timer.Start();

            RefreshList();
        }

        /// <summary>Runs a command from outside on the window's own thread.</summary>
        public Task<object> Command(Dictionary<string, object> q)
        {
            TaskCompletionSource<object> done = new TaskCompletionSource<object>();
            BeginInvoke(new Action(async delegate
            {
                try
                {
                    if (exiting || ActiveForm != null && ActiveForm.Modal) throw new Exception("A NasDrive window is waiting for an answer. Close it first.");
                    done.SetResult(await syncs.Command(q));
                }
                catch (Exception ex) { done.SetException(ex); }
            }));
            return done.Task;
        }

        DateTime nextWsl;
        bool sharing;

        /// <summary>WSL distributions come and go, so check once a minute that connected drives are visible in them.</summary>
        async void ShareWithWsl()
        {
            if (sharing || exiting || DateTime.UtcNow < nextWsl) return;
            List<string> letters = new List<string>();
            foreach (DriveConfig d in config.Drives)
                if (d.InWsl && manager.Get(d.Id).Status == DriveStatus.Connected) letters.Add(d.Letter);
            if (letters.Count == 0) return;
            sharing = true;
            await Task.Run(delegate { try { foreach (string l in letters) Wsl.Mount(l); } catch (Exception) { } });
            nextWsl = DateTime.UtcNow.AddMinutes(1);
            sharing = false;
        }

        static void HideFromWsl(DriveConfig d)
        {
            try { if (d.InWsl) Wsl.Unmount(d.Letter); } catch (Exception) { }
        }

        Button MakeButton(string text, EventHandler onClick)
        {
            Button b = new Button();
            b.Text = text;
            b.AutoSize = true;
            b.Margin = new Padding(3);
            b.Click += onClick;
            return b;
        }

        public void ShowWindow()
        {
            Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!exiting && e.CloseReason == CloseReason.UserClosing)
            {
                // Closing the window keeps the drives connected; Exit is in the tray menu.
                e.Cancel = true;
                Hide();
                return;
            }
            base.OnFormClosing(e);
        }

        // ---- list -------------------------------------------------------

        DriveConfig Selected()
        {
            if (list.SelectedItems.Count == 0) return null;
            return list.SelectedItems[0].Tag as DriveConfig;
        }

        static string StatusText(MountState s)
        {
            switch (s.Status)
            {
                case DriveStatus.Connected: return "Connected";
                case DriveStatus.Connecting: return "Connecting...";
                case DriveStatus.Error: return "Error: " + s.Error;
                default: return "Disconnected";
            }
        }

        void RefreshList()
        {
            if (list.Items.Count != config.Drives.Count)
            {
                string keep = Selected() == null ? null : Selected().Id;
                list.Items.Clear();
                foreach (DriveConfig d in config.Drives)
                {
                    ListViewItem it = new ListViewItem(new string[] { "", "", "", "", "" });
                    it.Tag = d;
                    it.Selected = d.Id == keep;
                    list.Items.Add(it);
                }
            }
            for (int i = 0; i < config.Drives.Count; i++)
            {
                DriveConfig d = config.Drives[i];
                MountState s = manager.Get(d.Id);
                ListViewItem it = list.Items[i];
                it.Tag = d;
                string[] cells = { d.Name, d.Letter + ":", d.ProtocolLabel, d.DisplayAddress, StatusText(s) };
                for (int c = 0; c < cells.Length; c++)
                    if (it.SubItems[c].Text != cells[c]) it.SubItems[c].Text = cells[c];

                DriveStatus prev;
                bool had = lastStatus.TryGetValue(d.Id, out prev);
                if (had && prev != s.Status && s.Status == DriveStatus.Error && !Visible)
                    tray.ShowBalloonTip(5000, d.Name + " (" + d.Letter + ":)", s.Error ?? "Error", ToolTipIcon.Warning);
                lastStatus[d.Id] = s.Status;
            }
            UpdateButtons();
        }

        void UpdateButtons()
        {
            DriveConfig d = Selected();
            DriveStatus st = d == null ? DriveStatus.Disconnected : manager.Get(d.Id).Status;
            bool idle = st == DriveStatus.Disconnected || st == DriveStatus.Error;
            btnEdit.Enabled = d != null;
            btnRemove.Enabled = d != null;
            btnConnect.Enabled = d != null && idle;
            btnDisconnect.Enabled = d != null && (!idle || manager.Get(d.Id).Want);
            btnOpen.Enabled = d != null && st == DriveStatus.Connected;
            btnRefresh.Enabled = d != null && st == DriveStatus.Connected && !d.IsNative;
        }

        void SetStatus(string text)
        {
            status.Text = text ?? "";
        }

        // ---- actions ----------------------------------------------------

        void AddDrive()
        {
            using (EditForm f = new EditForm(new DriveConfig(), config.Drives, true))
            {
                if (f.ShowDialog(this) != DialogResult.OK) return;
                config.Drives.Add(f.Drive);
                Store.Save(config);
                RefreshList();
                list.Items[list.Items.Count - 1].Selected = true;
                ConnectDrive(f.Drive);
            }
        }

        async void EditDrive()
        {
            DriveConfig d = Selected();
            if (d == null) return;
            DriveStatus st = manager.Get(d.Id).Status;
            if (st != DriveStatus.Disconnected && st != DriveStatus.Error || manager.Get(d.Id).Want)
            {
                if (MessageBox.Show(this, "\"" + d.Name + "\" has to be disconnected before it can be edited. Disconnect now?",
                    Program.AppName, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
                if (!await DisconnectAsync(d)) return;
            }
            using (EditForm f = new EditForm(d, config.Drives, false))
            {
                if (f.ShowDialog(this) != DialogResult.OK) return;
                Store.Save(config);
                RefreshList();
            }
        }

        async void RemoveDrive()
        {
            DriveConfig d = Selected();
            if (d == null) return;
            if (syncs.UsesDrive(d)) { Ui.Tell(this, "A folder sync uses this drive. Remove it on the Folder sync tab first."); return; }
            if (MessageBox.Show(this, "Remove \"" + d.Name + "\"? Nothing on the NAS is deleted.", Program.AppName,
                MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            if (!await DisconnectAsync(d)) return;
            config.Drives.Remove(d);
            Store.Save(config);
            manager.Forget(d.Id);
            lastStatus.Remove(d.Id);
            try { Directory.Delete(Path.Combine(Paths.Cache, d.Id), true); } catch (Exception) { }
            RefreshList();
        }

        void StartConnect(DriveConfig d, bool manual)
        {
            Task.Run(delegate { manager.Connect(d, manual); });
        }

        async void ConnectDrive(DriveConfig d)
        {
            if (d == null) return;
            if (!d.IsNative && !await EnsureHelpers()) return;
            StartConnect(d, true);
        }

        /// <summary>First use of a WebDAV/SFTP/FTP drive: offers to fetch rclone and WinFsp.</summary>
        async Task<bool> EnsureHelpers()
        {
            if (installing) return false;
            installing = true;
            try
            {
                if (Deps.FindRclone() == null)
                {
                    if (MessageBox.Show(this,
                        "WebDAV, SFTP and FTP drives use the free, open-source rclone engine.\n\n" +
                        "Download it now from rclone.org (about 25 MB, one time, no installer)?",
                        Program.AppName, MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK) return false;
                    SetStatus("Downloading rclone...");
                    string err = await Task.Run(delegate
                    {
                        try { Deps.DownloadRclone(); return (string)null; }
                        catch (Exception ex) { return ex.Message; }
                    });
                    SetStatus(null);
                    if (err != null)
                    {
                        MessageBox.Show(this, "Could not download rclone: " + err, Program.AppName, MessageBoxButtons.OK, MessageBoxIcon.Error);
                        return false;
                    }
                }
                if (!Deps.HasWinFsp())
                {
                    if (MessageBox.Show(this,
                        "Showing a WebDAV, SFTP or FTP server as a drive letter needs the free, open-source WinFsp driver.\n\n" +
                        "Install it now? Windows will ask for administrator permission once.",
                        Program.AppName, MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK) return false;
                    SetStatus("Installing WinFsp...");
                    bool ran = await Task.Run(delegate { return Deps.InstallWinFsp(); });
                    SetStatus(null);
                    if (!Deps.HasWinFsp())
                    {
                        if (!ran) try { Process.Start("https://winfsp.dev/rel/"); } catch (Exception) { }
                        MessageBox.Show(this, ran
                            ? "WinFsp was not installed. Try Connect again, or install it from https://winfsp.dev/rel/."
                            : "Could not run winget. Install WinFsp from the page that just opened, then click Connect again.",
                            Program.AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        return false;
                    }
                }
                return true;
            }
            finally { installing = false; }
        }

        /// <summary>Returns false if the user chose to keep the drive connected.</summary>
        async Task<bool> DisconnectAsync(DriveConfig d)
        {
            MountState s = manager.Get(d.Id);
            if (s.Status == DriveStatus.Connected)
            {
                int pending = await Task.Run(delegate { return manager.PendingUploads(d); });
                if (pending > 0 && MessageBox.Show(this,
                    pending + " file(s) on \"" + d.Name + "\" are still being uploaded to the NAS.\n\n" +
                    "Disconnect anyway? The uploads resume the next time this drive is connected.",
                    Program.AppName, MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) return false;
            }
            await Task.Run(delegate { if (s.Status == DriveStatus.Connected) HideFromWsl(d); manager.Disconnect(d); });
            RefreshList();
            return true;
        }

        async void DisconnectDrive(DriveConfig d)
        {
            if (d != null) await DisconnectAsync(d);
        }

        void OpenDrive(DriveConfig d)
        {
            if (d == null) return;
            try { Process.Start("explorer.exe", d.Letter + ":\\"); } catch (Exception) { }
        }

        void RefreshDrive(DriveConfig d)
        {
            if (d == null) return;
            Task.Run(delegate { manager.Refresh(d); });
        }

        public void AutoConnectAll()
        {
            bool helpers = Deps.FindRclone() != null && Deps.HasWinFsp();
            foreach (DriveConfig d in config.Drives)
                if (d.AutoConnect && (d.IsNative || helpers)) StartConnect(d, false);
        }

        // ---- tray -------------------------------------------------------

        void BuildTrayMenu(ContextMenuStrip menu)
        {
            menu.Items.Clear();
            foreach (DriveConfig d0 in config.Drives)
            {
                DriveConfig d = d0;
                MountState s = manager.Get(d.Id);
                bool idle = s.Status == DriveStatus.Disconnected || s.Status == DriveStatus.Error;
                ToolStripMenuItem item = new ToolStripMenuItem(d.Name + " (" + d.Letter + ":)");
                item.Checked = s.Status == DriveStatus.Connected;
                item.Click += delegate { if (idle) ConnectDrive(d); else DisconnectDrive(d); };
                menu.Items.Add(item);
            }
            if (config.Drives.Count > 0) menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Open " + Program.AppName, null, delegate { ShowWindow(); });
            menu.Items.Add("Exit", null, delegate { ExitApp(); });
        }

        async void ExitApp()
        {
            if (exiting) return;
            int pending = 0;
            List<DriveConfig> drives = new List<DriveConfig>(config.Drives);
            await Task.Run(delegate
            {
                foreach (DriveConfig d in drives)
                {
                    int n = manager.PendingUploads(d);
                    if (n > 0) pending += n;
                }
            });
            if (pending > 0 && MessageBox.Show(this,
                pending + " file(s) are still being uploaded to the NAS.\n\nExit anyway? The uploads resume the next time the drive is connected.",
                Program.AppName, MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) return;

            if (syncs.AnyRunning && !Ui.Ask(this, "A folder sync is running. Stop it and exit? The rest is done next time.")) return;

            exiting = true;
            timer.Stop();
            SetStatus("Disconnecting...");
            syncs.StopAll();
            for (int i = 0; i < 50 && syncs.AnyRunning; i++) await Task.Delay(200);
            await Task.Run(delegate
            {
                List<Task> all = new List<Task>();
                foreach (DriveConfig d0 in drives)
                {
                    DriveConfig d = d0;
                    MountState s = manager.Get(d.Id);
                    if (s.Status == DriveStatus.Disconnected && !s.Want) continue;
                    all.Add(Task.Run(delegate { if (s.Status == DriveStatus.Connected) HideFromWsl(d); manager.Disconnect(d); }));
                }
                Task.WaitAll(all.ToArray(), 15000);
            });
            tray.Visible = false;
            tray.Dispose();
            Application.Exit();
        }

        // ---- autostart --------------------------------------------------

        static bool IsAutoStart()
        {
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey))
                return k != null && k.GetValue(Program.AppName) != null;
        }

        static void SetAutoStart(bool on)
        {
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (on) k.SetValue(Program.AppName, "\"" + Application.ExecutablePath + "\" --tray");
                else k.DeleteValue(Program.AppName, false);
            }
        }
    }

    class EditForm : Form
    {
        public DriveConfig Drive { get; private set; }
        readonly List<DriveConfig> all;

        static readonly string[] Protocols = { "smb", "webdav", "sftp", "ftp" };
        static readonly string[] ProtocolNames = {
            "Windows share (SMB)", "WebDAV", "SFTP (SSH)", "FTP / FTPS" };
        static readonly string[] Vendors = { "other", "nextcloud", "owncloud" };
        static readonly string[] TlsModes = { "none", "explicit", "implicit" };
        static readonly string[] TlsNames = { "None (plain FTP)", "Explicit TLS (FTPES)", "Implicit TLS (FTPS)" };

        readonly TableLayoutPanel grid = new TableLayoutPanel();
        readonly TextBox name = new TextBox();
        readonly ComboBox protocol = new ComboBox();
        readonly TextBox address = new TextBox();
        readonly Label hint = new Label();
        readonly TextBox port = new TextBox();
        readonly TextBox folder = new TextBox();
        readonly TextBox user = new TextBox();
        readonly TextBox password = new TextBox();
        readonly TextBox keyFile = new TextBox();
        readonly ComboBox vendor = new ComboBox();
        readonly ComboBox tls = new ComboBox();
        readonly CheckBox selfSigned = new CheckBox();
        readonly ComboBox letter = new ComboBox();
        readonly CheckBox auto = new CheckBox();
        readonly CheckBox readOnly = new CheckBox();
        readonly CheckBox inWsl = new CheckBox();
        readonly NumericUpDown cache = new NumericUpDown();
        readonly Button test = new Button();
        readonly Label testResult = new Label();
        readonly Dictionary<Control, Label> labels = new Dictionary<Control, Label>();
        Control keyRow;

        public EditForm(DriveConfig drive, List<DriveConfig> allDrives, bool isNew)
        {
            Drive = drive;
            all = allDrives;
            Text = isNew ? "Add drive" : "Edit drive";
            Font = SystemFonts.MessageBoxFont;
            AutoScaleMode = AutoScaleMode.Font;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Padding = new Padding(10);

            grid.ColumnCount = 2;
            grid.AutoSize = true;
            grid.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            grid.Dock = DockStyle.Fill;
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            protocol.DropDownStyle = ComboBoxStyle.DropDownList;
            protocol.Items.AddRange(ProtocolNames);
            vendor.DropDownStyle = ComboBoxStyle.DropDownList;
            vendor.Items.AddRange(new object[] { "Generic (Synology, QNAP, ...)", "Nextcloud", "ownCloud" });
            tls.DropDownStyle = ComboBoxStyle.DropDownList;
            tls.Items.AddRange(TlsNames);
            letter.DropDownStyle = ComboBoxStyle.DropDownList;
            password.UseSystemPasswordChar = true;
            hint.AutoSize = true;
            hint.ForeColor = SystemColors.GrayText;
            hint.Margin = new Padding(3, 0, 3, 6);
            selfSigned.Text = "Allow self-signed certificate";
            selfSigned.AutoSize = true;
            auto.Text = "Connect automatically when " + Program.AppName + " starts";
            auto.AutoSize = true;
            readOnly.Text = "Read-only";
            readOnly.AutoSize = true;
            cache.Minimum = 1;
            cache.Maximum = 500;
            cache.Width = 70;

            Button browse = new Button();
            browse.Text = "...";
            browse.AutoSize = true;
            browse.Click += delegate
            {
                using (OpenFileDialog dlg = new OpenFileDialog())
                {
                    dlg.Title = "Private key file";
                    if (dlg.ShowDialog(this) == DialogResult.OK) keyFile.Text = dlg.FileName;
                }
            };
            FlowLayoutPanel keyPanel = new FlowLayoutPanel();
            keyPanel.AutoSize = true;
            keyPanel.Margin = new Padding(0);
            keyFile.Width = 290;
            keyPanel.Controls.Add(keyFile);
            keyPanel.Controls.Add(browse);
            keyRow = keyPanel;

            AddRow("Name", name);
            AddRow("Type", protocol);
            AddRow("Address", address);
            AddRow("", hint);
            AddRow("Port", port);
            AddRow("Folder on NAS", folder);
            AddRow("User name", user);
            AddRow("Password", password);
            AddRow("Private key (optional)", keyRow);
            AddRow("Server type", vendor);
            AddRow("Encryption", tls);
            AddRow("", selfSigned);
            AddRow("Drive letter", letter);
            AddRow("Local cache limit (GB)", cache);
            AddRow("", auto);
            AddRow("", readOnly);
            inWsl.Text = "Also show it inside WSL (Z: becomes /mnt/z)";
            inWsl.AutoSize = true;
            AddRow("", inWsl);
            ShowRow(inWsl, Wsl.Distros().Count > 0);

            FlowLayoutPanel buttons = new FlowLayoutPanel();
            buttons.AutoSize = true;
            buttons.Dock = DockStyle.Fill;
            buttons.Margin = new Padding(0, 10, 0, 0);
            test.Text = "Test connection";
            test.AutoSize = true;
            test.Click += delegate { RunTest(); };
            Button ok = new Button();
            ok.Text = "Save";
            ok.AutoSize = true;
            ok.Click += delegate { if (Apply(Drive, true)) { DialogResult = DialogResult.OK; Close(); } };
            Button cancel = new Button();
            cancel.Text = "Cancel";
            cancel.AutoSize = true;
            cancel.DialogResult = DialogResult.Cancel;
            buttons.Controls.AddRange(new Control[] { ok, cancel, test });
            int row = grid.RowCount++;
            grid.Controls.Add(buttons, 0, row);
            grid.SetColumnSpan(buttons, 2);

            testResult.AutoSize = true;
            testResult.MaximumSize = new Size(480, 0);
            row = grid.RowCount++;
            grid.Controls.Add(testResult, 0, row);
            grid.SetColumnSpan(testResult, 2);

            Controls.Add(grid);
            AcceptButton = ok;
            CancelButton = cancel;

            // ---- load values ----
            name.Text = drive.Name;
            protocol.SelectedIndex = Math.Max(0, Array.IndexOf(Protocols, drive.Protocol));
            address.Text = drive.Address;
            port.Text = drive.Port > 0 ? drive.Port.ToString() : "";
            folder.Text = drive.RemotePath;
            user.Text = drive.User;
            password.Text = Secret.Unprotect(drive.PasswordEnc);
            keyFile.Text = drive.KeyFile;
            vendor.SelectedIndex = Math.Max(0, Array.IndexOf(Vendors, drive.Vendor));
            tls.SelectedIndex = Math.Max(0, Array.IndexOf(TlsModes, drive.FtpTls));
            selfSigned.Checked = drive.AllowSelfSigned;
            auto.Checked = drive.AutoConnect;
            readOnly.Checked = drive.ReadOnly;
            inWsl.Checked = drive.InWsl;
            cache.Value = Math.Min(cache.Maximum, Math.Max(cache.Minimum, drive.CacheGb));

            for (char c = 'Z'; c >= 'D'; c--)
            {
                string l = c.ToString();
                bool own = l == drive.Letter;
                bool taken = MountManager.LetterInUse(l);
                foreach (DriveConfig o in all)
                    if (o.Id != drive.Id && o.Letter == l) taken = true;
                if (own || !taken) letter.Items.Add(l + ":");
            }
            int li = string.IsNullOrEmpty(drive.Letter) ? -1 : letter.Items.IndexOf(drive.Letter + ":");
            if (letter.Items.Count > 0) letter.SelectedIndex = Math.Max(0, li);

            protocol.SelectedIndexChanged += delegate { UpdateFields(); };
            UpdateFields();
        }

        void AddRow(string label, Control c)
        {
            int row = grid.RowCount++;
            Label l = new Label();
            l.Text = label;
            l.AutoSize = true;
            l.Anchor = AnchorStyles.Left;
            l.Margin = new Padding(3, 6, 12, 6);
            if (c is TextBox || c is ComboBox) c.Width = 330;
            c.Anchor = AnchorStyles.Left;
            grid.Controls.Add(l, 0, row);
            grid.Controls.Add(c, 1, row);
            labels[c] = l;
        }

        void ShowRow(Control c, bool visible)
        {
            c.Visible = visible;
            labels[c].Visible = visible;
        }

        string Proto { get { return Protocols[Math.Max(0, protocol.SelectedIndex)]; } }

        void UpdateFields()
        {
            string p = Proto;
            bool hostBased = p == "sftp" || p == "ftp";
            switch (p)
            {
                case "smb": hint.Text = "Fastest on a home network. Example: \\\\192.168.1.20\\media"; break;
                case "webdav": hint.Text = "Example: https://192.168.1.20:5006/home"; break;
                default: hint.Text = "Example: 192.168.1.20   or   mynas.local"; break;
            }
            ShowRow(port, hostBased);
            ShowRow(folder, hostBased);
            ShowRow(keyRow, p == "sftp");
            ShowRow(vendor, p == "webdav");
            ShowRow(tls, p == "ftp");
            ShowRow(selfSigned, p == "webdav" || p == "ftp");
            ShowRow(cache, p != "smb");
            ShowRow(readOnly, p != "smb");
            testResult.Text = "";
        }

        bool Fail(Control c, string message)
        {
            MessageBox.Show(this, message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            c.Focus();
            return false;
        }

        /// <summary>Validates the form and copies it into <paramref name="d"/>.</summary>
        bool Apply(DriveConfig d, bool checkName)
        {
            string p = Proto;
            string n = name.Text.Trim();
            string a = address.Text.Trim();
            if (checkName)
            {
                if (n.Length == 0) return Fail(name, "Give the drive a name.");
                foreach (DriveConfig o in all)
                    if (o.Id != Drive.Id && string.Equals(o.Name, n, StringComparison.OrdinalIgnoreCase))
                        return Fail(name, "Another drive already uses that name.");
            }
            if (a.Length == 0) return Fail(address, "Enter the address of the NAS.");
            if (p == "smb")
            {
                a = SmbNative.Normalize(a);
                if (a == null) return Fail(address, "A Windows share address needs the NAS and the share name, like \\\\nas\\share.");
            }
            else if (p == "webdav")
            {
                if (!a.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                    !a.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    return Fail(address, "A WebDAV address starts with http:// or https://.");
            }
            else if (a.Contains("/") || a.Contains("\\"))
                return Fail(address, "Enter only the NAS name or IP address here; the folder goes in \"Folder on NAS\".");
            int portNumber = 0;
            if (port.Visible && port.Text.Trim().Length > 0 &&
                (!int.TryParse(port.Text.Trim(), out portNumber) || portNumber < 1 || portNumber > 65535))
                return Fail(port, "The port must be a number between 1 and 65535 (leave it empty for the default).");
            if (letter.SelectedItem == null) return Fail(letter, "No free drive letter is available.");

            d.Name = n;
            d.Protocol = p;
            d.Address = a;
            d.Port = portNumber;
            d.RemotePath = folder.Text.Trim();
            d.User = user.Text.Trim();
            d.PasswordEnc = Secret.Protect(password.Text);
            d.KeyFile = keyFile.Text.Trim();
            d.Vendor = Vendors[Math.Max(0, vendor.SelectedIndex)];
            d.FtpTls = TlsModes[Math.Max(0, tls.SelectedIndex)];
            d.AllowSelfSigned = selfSigned.Checked;
            d.Letter = letter.SelectedItem.ToString().Substring(0, 1);
            d.AutoConnect = auto.Checked;
            d.ReadOnly = readOnly.Checked;
            d.InWsl = inWsl.Checked;
            d.CacheGb = (int)cache.Value;
            return true;
        }

        async void RunTest()
        {
            DriveConfig probe = new DriveConfig();
            probe.Id = Drive.Id;
            if (!Apply(probe, false)) return;
            if (!probe.IsNative && Deps.FindRclone() == null)
            {
                testResult.ForeColor = SystemColors.GrayText;
                testResult.Text = "Testing this type becomes available after the first Connect (it downloads the engine).";
                return;
            }
            test.Enabled = false;
            testResult.ForeColor = SystemColors.GrayText;
            testResult.Text = "Testing...";
            string err = await Task.Run(delegate
            {
                try { return probe.IsNative ? SmbNative.Test(probe) : Rclone.Test(probe); }
                catch (Exception ex) { return ex.Message; }
            });
            if (IsDisposed) return;
            test.Enabled = true;
            testResult.ForeColor = err == null ? Color.Green : Color.Firebrick;
            testResult.Text = err == null ? "Connection works." : err;
        }
    }
}
