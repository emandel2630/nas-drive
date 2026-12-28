using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Windows.Forms;

namespace NasDrive
{
    /// <summary>Which folders on this PC deserve a place on the NAS, and which local copies are no longer needed.</summary>
    class SuggestForm : WorkForm
    {
        readonly AppConfig config;
        readonly DriveConfig drive;
        readonly ListView list = Ui.List("Folder", 230, "Verdict", 75, "Why", 260, "Size", 75, "On the NAS", 105, "Last changed", 110, "Would go to", 170);
        readonly List<Suggestion> found = new List<Suggestion>();
        NasIndex index;
        /// <summary>A sync the user asked to set up; the caller opens it.</summary>
        public SyncJob Chosen;

        public SuggestForm(AppConfig cfg, DriveConfig d)
        {
            config = cfg; drive = d;
            Ui.Dialog(this, "Suggestions for this PC", 1060, 540);
            list.MultiSelect = false;
            Actions = Ui.Bar(DockStyle.Top,
                Ui.Button("Look again", delegate { Look(true); }),
                Ui.Button("Ask Claude", delegate { Ask(); }),
                Ui.Button("Copy to NAS...", delegate { CopyThis(); }),
                Ui.Button("Free up space...", delegate { Free(); }),
                Ui.Button("Open folder", delegate { if (Selected() != null) Process.Start("explorer.exe", "\"" + Selected().Folder + "\""); }),
                Stop);
            Controls.Add(list);
            Controls.Add(Ui.Bar(DockStyle.Top, Ui.Note("Nothing is copied or removed until you choose it. \"On the NAS\" compares names and sizes; " +
                "\"Free up space\" compares the full content first.", 940)));
            Controls.Add(Actions);
            Controls.Add(Status);
            Shown += delegate { Look(false); };
        }

        Suggestion Selected() { return list.SelectedItems.Count == 0 ? null : (Suggestion)list.SelectedItems[0].Tag; }

        async void Look(bool again)
        {
            List<Suggestion> r = new List<Suggestion>();
            string note = null;
            bool ok = await Work(delegate(CancellationToken c)
            {
                index = NasIndex.Load(drive.Id, Ui.Root(drive), again, c, Report);
                List<string> folders = Advisor.Candidates(config);
                int failed = 0;
                for (int i = 0; i < folders.Count; i++)
                {
                    c.ThrowIfCancellationRequested();
                    Report("Looking at " + (i + 1) + " of " + folders.Count + ": " + folders[i]);
                    try
                    {
                        Suggestion s = Advisor.Look(folders[i], index, config, c);
                        if (s.Files > 0) r.Add(s);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception) { failed++; }
                }
                note = r.Count + " folders. NAS list from " + index.Built.ToString("g") + "." + (failed > 0 ? " " + failed + " could not be read." : "");
            });
            if (!ok) return;
            found.Clear();
            found.AddRange(r);
            Fill();
            Status.Text = note;
        }

        void Fill()
        {
            Dictionary<string, int> rank = new Dictionary<string, int>();
            rank["yes"] = 0; rank["maybe"] = 1; rank["no"] = 2;
            found.Sort(delegate(Suggestion a, Suggestion b)
            {
                int x = rank[a.Verdict].CompareTo(rank[b.Verdict]);
                return x != 0 ? x : b.Size.CompareTo(a.Size);
            });
            list.BeginUpdate();
            list.Items.Clear();
            foreach (Suggestion s in found)
            {
                ListViewItem it = new ListViewItem(new string[] {
                    s.Folder, s.Verdict == "yes" ? "Copy" : s.Verdict == "maybe" ? "Maybe" : "Skip", s.Reason, Fs.SizeText(s.Size),
                    s.Size == 0 ? "" : 100 * s.OnNasSize / s.Size + "%", s.Newest.ToLocalTime().ToString("yyyy-MM-dd"), s.Verdict == "no" ? "" : s.Remote });
                it.Tag = s;
                if (s.Verdict == "yes") it.ForeColor = Color.DarkGreen;
                if (s.Verdict == "no") it.ForeColor = SystemColors.GrayText;
                list.Items.Add(it);
            }
            list.EndUpdate();
        }

        async void Ask()
        {
            if (found.Count == 0) { Ui.Tell(this, "Wait for the list first."); return; }
            if (!Ui.Ask(this, "Ask Claude for a second opinion on these " + found.Count + " folders?\n\n" +
                "Sent to Anthropic through your Claude account: each folder's name and location, size, file types, number of files and last change. " +
                "File names and file contents are not sent.")) return;
            string answer = null;
            string prompt = Advisor.Prompt(found);
            bool ok = await Work(delegate(CancellationToken c) { Report("Asking Claude..."); answer = Advisor.AskClaude(prompt, c); });
            if (!ok) return;
            try { Status.Text = "Claude looked at " + Advisor.ApplyAnswer(found, answer) + " folders."; }
            catch (Exception ex) { Status.Text = ex.Message; }
            Fill();
        }

        void CopyThis()
        {
            Suggestion s = Selected();
            if (s == null) { Ui.Tell(this, "Select a folder first."); return; }
            SyncJob j = new SyncJob();
            j.Local = s.Folder;
            j.Name = Path.GetFileName(s.Folder);
            j.DriveId = drive.Id;
            j.Remote = s.Remote;
            Chosen = j;
            Close();
        }

        async void Free()
        {
            Suggestion s = Selected();
            if (s == null) { Ui.Tell(this, "Select a folder first."); return; }
            string why = s.KeepLocal ?? Advisor.WhyKeepLocal(s.Folder, config);
            if (why != null) { Ui.Tell(this, "Files here have to stay: " + why + "."); return; }
            if (s.OnNasFiles == 0) { Ui.Tell(this, "None of these files are on the NAS yet. Copy the folder first."); return; }
            if (!Ui.Ask(this, "Compare " + s.OnNasFiles + " files (" + Fs.SizeText(s.OnNasSize) + ") with their copies on the NAS?\n\n" +
                "This reads every file on both sides, so away from home it downloads about that much. Nothing is removed yet.")) return;
            SpaceSaver.Check check = null;
            if (!await Work(delegate(CancellationToken c) { check = SpaceSaver.Verify(s.Folder, Ui.Root(drive), index, c, Report); })) return;
            if (check.Same.Count == 0) { Ui.Tell(this, "No identical copies were found on the NAS. Nothing was removed."); return; }
            if (!Ui.Ask(this, check.Same.Count + " files (" + Fs.SizeText(check.Size) + ") are identical on the NAS. " +
                check.NotOnNas + " others are not and will stay here.\n\n" +
                (SpaceSaver.HasBin(s.Folder)
                    ? "Move the identical ones to the Recycle Bin? After you empty it, the NAS has the only copy unless you keep another backup."
                    : "Move the identical ones to \"" + Holding.LocalRoot + "\"? They are deleted there after " + Holding.KeepDays +
                        " days. Then the NAS has the only copy unless you keep another backup."))) return;
            int gone = 0;
            await Work(delegate(CancellationToken c) { gone = SpaceSaver.Recycle(s.Folder, check, Report); });
            Ui.Tell(this, gone + " of " + check.Same.Count + " files were moved. " + (SpaceSaver.HasBin(s.Folder)
                ? "Empty the Recycle Bin to get the space back." : "Their space is freed after " + Holding.KeepDays + " days, or when you delete that folder yourself."));
            Look(false);
        }
    }

    /// <summary>Clears clutter already on the NAS and sorts its top level into a few folders.</summary>
    class TidyForm : WorkForm
    {
        const string Stay = "(leave here)";
        readonly AppConfig config;
        readonly DriveConfig drive;
        readonly ListView clutter = Ui.List("Folder", 420, "What it is", 260, "Files", 70, "Size", 80);
        readonly DataGridView items = new DataGridView();
        readonly TabControl tabs = new TabControl();

        string Root { get { return Ui.Root(drive); } }

        public TidyForm(AppConfig cfg, DriveConfig d)
        {
            config = cfg; drive = d;
            Ui.Dialog(this, "Tidy " + d.Name + " (" + d.Letter + ":)", 900, 540);
            clutter.CheckBoxes = true;
            items.Dock = DockStyle.Fill;
            items.AllowUserToAddRows = items.AllowUserToDeleteRows = items.RowHeadersVisible = false;
            items.BackgroundColor = SystemColors.Window;
            items.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize;
            items.EditMode = DataGridViewEditMode.EditOnEnter;
            items.Columns.Add("item", "At the top of the drive");
            items.Columns[0].ReadOnly = true;
            items.Columns[0].Width = 450;
            DataGridViewComboBoxColumn to = new DataGridViewComboBoxColumn();
            to.HeaderText = "Move into";
            to.Width = 200;
            to.Items.Add(Stay);
            to.Items.AddRange(Organizer.Categories);
            items.Columns.Add(to);
            tabs.Dock = DockStyle.Fill;
            tabs.TabPages.Add("Organize");
            tabs.TabPages.Add("Clutter");
            tabs.TabPages[0].Controls.Add(items);
            tabs.TabPages[1].Controls.Add(clutter);
            Actions = Ui.Bar(DockStyle.Top,
                Ui.Button("Move into folders", delegate { Move2(); }),
                Ui.Button("Undo last move", delegate { Undo(); }),
                Ui.Button("Find clutter", delegate { Find(); }),
                Ui.Button("Remove ticked clutter", delegate { RemoveTicked(); }),
                Ui.Button("Empty removed files...", delegate { Empty(); }),
                Stop);
            Controls.Add(tabs);
            Controls.Add(Actions);
            Controls.Add(Status);
            Shown += delegate { LoadItems(); };
        }

        async void LoadItems()
        {
            List<string[]> rows = new List<string[]>();
            bool ok = await Work(delegate(CancellationToken c)
            {
                Report("Reading the top of the drive...");
                foreach (FileEntry e in Fs.List(Root + "\\"))
                {
                    // Hidden items, the category folders themselves and folders that a sync writes to stay put.
                    if (e.IsLink || (e.Attributes & 6) != 0 || e.Name[0] == '.' || e.Name.StartsWith("~$") || Junk.IsSystemDir(e.Name) ||
                        Array.Exists(Organizer.Categories, delegate(string x) { return string.Equals(x, e.Name, StringComparison.OrdinalIgnoreCase); }) ||
                        config.Syncs.Exists(delegate(SyncJob j) { return j.DriveId == drive.Id && Advisor.Inside(j.Remote, e.Name); })) continue;
                    rows.Add(new string[] { e.Name, Organizer.Guess(e.Name, e.IsDir) ?? Stay });
                }
            });
            if (!ok) return;
            items.Rows.Clear();
            foreach (string[] r in rows) items.Rows.Add(r[0], r[1]);
            Status.Text = rows.Count + " items. The guesses come from the names only; change any that are wrong before moving.";
        }

        async void Move2()
        {
            tabs.SelectedIndex = 0;
            items.EndEdit();
            Dictionary<string, string> moves = new Dictionary<string, string>();
            foreach (DataGridViewRow r in items.Rows)
                if ((string)r.Cells[1].Value != Stay) moves[(string)r.Cells[0].Value] = (string)r.Cells[1].Value;
            if (moves.Count == 0) { Ui.Tell(this, "Choose a folder for at least one item."); return; }
            if (!Ui.Ask(this, "Move " + moves.Count + " items into folders?\n\nNothing is deleted, and \"Undo last move\" puts them back. " +
                "Shortcuts and apps that point to the old locations will need updating.")) return;
            List<string> errors = null;
            if (await Work(delegate(CancellationToken c) { errors = Organizer.Apply(Root, drive.Id, moves, delegate(string s) { Report("Moving " + s); }); })) Problems(errors);
            LoadItems();
        }

        async void Undo()
        {
            if (!Organizer.CanUndo(drive.Id)) { Ui.Tell(this, "There is nothing to undo."); return; }
            List<string> errors = null;
            if (await Work(delegate(CancellationToken c) { Report("Moving things back..."); errors = Organizer.Undo(Root, drive.Id); })) Problems(errors);
            LoadItems();
        }

        async void Find()
        {
            tabs.SelectedIndex = 1;
            clutter.Items.Clear();
            List<Clutter> found = null;
            if (!await Work(delegate(CancellationToken c) { found = ClutterFinder.Find(Root, c, Report); })) return;
            long size = 0;
            foreach (Clutter c in found)
            {
                ListViewItem it = new ListViewItem(new string[] { c.Rel, c.Reason, c.Files.ToString(), Fs.SizeText(c.Size) });
                it.Tag = c;
                it.Checked = c.Safe;
                clutter.Items.Add(it);
                if (c.Safe) size += c.Size;
            }
            Status.Text = found.Count == 0 ? "No clutter found." :
                "Ticked: things that can be recreated (" + Fs.SizeText(size) + "). Unticked ones may hold work that exists nowhere else.";
        }

        async void RemoveTicked()
        {
            tabs.SelectedIndex = 1;
            List<Clutter> chosen = new List<Clutter>();
            foreach (ListViewItem it in clutter.CheckedItems) chosen.Add((Clutter)it.Tag);
            if (chosen.Count == 0) { Ui.Tell(this, "Press Find clutter, then tick what should go."); return; }
            if (!Ui.Ask(this, "Remove " + chosen.Count + " ticked items from the NAS?\n\nThey wait " + Holding.KeepDays + " days in \"" +
                Holding.FolderName + "\" and are then deleted. Their space is freed at that point, or when you press \"Empty removed files\".")) return;
            List<string> errors = new List<string>();
            await Work(delegate(CancellationToken c)
            {
                foreach (Clutter x in chosen)
                    foreach (string rel in x.Paths)
                    {
                        c.ThrowIfCancellationRequested();
                        Report("Removing " + rel);
                        try { Holding.SetAside(Fs.Join(Root, rel), Fs.Join(Root, Holding.FolderName), "clutter", rel); }
                        catch (IOException ex) { errors.Add(rel + ": " + ex.Message); }
                    }
            });
            Problems(errors);
            Find();
        }

        async void Empty()
        {
            string h = Fs.Join(Root, Holding.FolderName);
            if (!Ui.Ask(this, "Permanently delete everything in \"" + h + "\" now? This cannot be undone.")) return;
            if (await Work(delegate(CancellationToken c) { Report("Deleting removed files..."); if (Fs.DirExists(h)) Fs.DeleteTree(h); }))
                Status.Text = "Removed files were deleted.";
        }

        void Problems(List<string> errors)
        {
            if (errors != null && errors.Count > 0)
                Ui.Tell(this, errors.Count + " could not be done:\n\n" + string.Join("\n", errors.GetRange(0, Math.Min(12, errors.Count))));
        }
    }
}
