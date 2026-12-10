using System;
using System.Collections.Generic;
using System.Data;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace PatchAdministration
{
    /// <summary>Shows the installers on the patch share and lets the DBA pick the approved patch per SQL version.</summary>
    internal class frmPatchRepo : Form
    {
        readonly TextBox txtRoot = new TextBox { Width = 380 };
        readonly DataGridView dgTargets = new DataGridView(), dgFiles = new DataGridView(), dgUpdates = new DataGridView();
        readonly CheckBox chkMissingOnly = new CheckBox { Text = "Newer than share only", Checked = true, AutoSize = true, Padding = new Padding(8, 5, 0, 0) };
        readonly Label lblIndex = new Label { AutoSize = true, Padding = new Padding(8, 7, 0, 0), ForeColor = Color.DimGray };
        List<SqlRelease> _releases = new List<SqlRelease>();
        readonly Label lblInfo = new Label { Dock = DockStyle.Bottom, Height = 36, ForeColor = Color.DimGray, Padding = new Padding(6, 4, 6, 0) };
        List<PatchFile> _files = new List<PatchFile>();
        Dictionary<int, PatchTarget> _targets = new Dictionary<int, PatchTarget>();
        DataTable _serverVersions;
        public bool Changed { get; private set; }

        public frmPatchRepo()
        {
            Text = "Patch Repository - approved SQL Server patches";
            Icon = frmMain.AppIcon;
            StartPosition = FormStartPosition.CenterParent;
            Size = new Size(1150, 720);
            Font = new Font("Microsoft Sans Serif", 8.25f);
            txtRoot.Text = PatchRepo.Root;

            foreach (var g in new[] { dgTargets, dgFiles })
            {
                g.Dock = DockStyle.Fill; g.ReadOnly = true; g.AllowUserToAddRows = false; g.RowHeadersVisible = false;
                g.SelectionMode = DataGridViewSelectionMode.FullRowSelect; g.MultiSelect = false;
                g.BackgroundColor = SystemColors.Window; g.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.AllCells;
                g.AlternatingRowsDefaultCellStyle.BackColor = Color.FromArgb(245, 248, 252);
            }

            var top = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 34, Padding = new Padding(6, 6, 6, 0) };
            var btnScan = new Button { Text = "&Rescan", Width = 80 };
            var btnOpen = new Button { Text = "&Open Folder", Width = 90 };
            top.Controls.AddRange(new Control[] { new Label { Text = "Repository:", AutoSize = true, Padding = new Padding(0, 5, 0, 0) }, txtRoot, btnScan, btnOpen });

            var grpT = new GroupBox { Text = "Approved patch per SQL version  (servers below target = Behind)", Dock = DockStyle.Fill };
            grpT.Controls.Add(dgTargets);
            var grpF = new GroupBox { Text = "Installers found on the share for the selected version  (newest first)", Dock = DockStyle.Fill };
            grpF.Controls.Add(dgFiles);
            var btns = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 36, Padding = new Padding(4) };
            var btnSet = new Button { Text = "&Set as Approved Target", Width = 150 };
            var btnClear = new Button { Text = "&Clear Target", Width = 100 };
            var btnCmd = new Button { Text = "Copy Patch &Command", Width = 140 };
            btns.Controls.AddRange(new Control[] { btnSet, btnClear, btnCmd });
            grpF.Controls.Add(btns);

            // --- Microsoft updates (CU + security updates) from the public build index
            dgUpdates.Dock = DockStyle.Fill; dgUpdates.ReadOnly = true; dgUpdates.AllowUserToAddRows = false; dgUpdates.RowHeadersVisible = false;
            dgUpdates.SelectionMode = DataGridViewSelectionMode.FullRowSelect; dgUpdates.MultiSelect = true;
            dgUpdates.BackgroundColor = SystemColors.Window; dgUpdates.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.AllCells;
            dgUpdates.AlternatingRowsDefaultCellStyle.BackColor = Color.FromArgb(245, 248, 252);
            var updBtns = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 36, Padding = new Padding(4) };
            var btnRefreshMs = new Button { Text = "Check &Microsoft", Width = 120 };
            var btnDownload = new Button { Text = "&Download Selected to Share", Width = 180 };
            var btnKb = new Button { Text = "Open &KB Article", Width = 110 };
            chkMissingOnly.CheckedChanged += (s, e) => ShowUpdates();
            updBtns.Controls.AddRange(new Control[] { btnRefreshMs, btnDownload, btnKb, chkMissingOnly, lblIndex });
            var pgUpd = new TabPage("Microsoft Updates (CU + Security)");
            pgUpd.Controls.Add(dgUpdates); pgUpd.Controls.Add(updBtns);
            var pgFiles = new TabPage("Installers on Share");
            pgFiles.Controls.Add(grpF);
            var tabs = new TabControl { Dock = DockStyle.Fill };
            tabs.TabPages.Add(pgUpd); tabs.TabPages.Add(pgFiles);
            btnRefreshMs.Click += (s, e) => LoadUpdates(true);
            btnDownload.Click += (s, e) => DownloadSelected();
            btnKb.Click += (s, e) =>
            {
                foreach (DataGridViewRow r in dgUpdates.SelectedRows.Cast<DataGridViewRow>().Take(5))
                    try { System.Diagnostics.Process.Start("https://support.microsoft.com/help/" + Convert.ToString(r.Cells["KB"].Value).Replace("KB", "")); } catch { }
            };
            dgUpdates.CellFormatting += Color_;

            var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterDistance = 230 };
            split.Panel1.Controls.Add(grpT);
            split.Panel2.Controls.Add(tabs);
            var close = new Button { Text = "Close", DialogResult = DialogResult.Cancel, Width = 90 };
            var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, Height = 38, Padding = new Padding(6) };
            bottom.Controls.Add(close);
            Controls.Add(split); Controls.Add(top); Controls.Add(lblInfo); Controls.Add(bottom);
            CancelButton = close;

            btnScan.Click += (s, e) => { PatchRepo.Root = txtRoot.Text.Trim().TrimEnd('\\'); Scan(); };
            btnOpen.Click += (s, e) => { try { System.Diagnostics.Process.Start("explorer.exe", "\"" + txtRoot.Text + "\""); } catch { } };
            dgTargets.SelectionChanged += (s, e) => { ShowFiles(); ShowUpdates(); };
            btnSet.Click += (s, e) => SetTarget();
            btnClear.Click += (s, e) => ClearTarget();
            btnCmd.Click += (s, e) =>
            {
                var f = SelectedFile();
                if (f == null) return;
                Clipboard.SetText(PatchRepo.Command(f.RelPath));
                lblInfo.Text = "Copied: " + PatchRepo.Command(f.RelPath);
            };
            dgTargets.CellFormatting += Color_;
            dgFiles.CellFormatting += Color_;
            Shown += (s, e) => { LoadUpdates(false); Scan(); };
        }

        void LoadUpdates(bool refresh)
        {
            Cursor = Cursors.WaitCursor;
            try
            {
                _releases = UpdateIndex.Load(refresh, out var msg);
                lblIndex.Text = (msg ?? "") +
                    (UpdateIndex.IndexLastUpdated.HasValue ? $"  Build index updated {UpdateIndex.IndexLastUpdated:MM/dd/yyyy}" : "") +
                    (UpdateIndex.CacheTime.HasValue ? $", checked {UpdateIndex.CacheTime:MM/dd HH:mm}" : "");
            }
            finally { Cursor = Cursors.Default; }
            if (_files.Count > 0) BuildTargets(); else ShowUpdates();
        }

        /// <summary>Latest Microsoft releases for the selected version, marked On Share / Approved.</summary>
        void ShowUpdates()
        {
            int m = SelectedMajor();
            _targets.TryGetValue(m, out var t);
            var shareMax = _files.Where(f => f.Major == m).Select(f => f.Build.Build).DefaultIfEmpty(0).Max();
            var dt = new DataTable();
            dt.Columns.Add("Released", typeof(DateTime)); dt.Columns.Add("Type"); dt.Columns.Add("Label"); dt.Columns.Add("KB");
            dt.Columns.Add("Build"); dt.Columns.Add("On Share"); dt.Columns.Add("Status");
            foreach (var r in _releases.Where(r => r.Major == m && !r.Retired).OrderByDescending(r => r.Build))
            {
                bool onShare = _files.Any(f => f.Major == m && (f.Build.Build == r.Build || string.Equals(f.KB, r.KB, StringComparison.OrdinalIgnoreCase)));
                if (chkMissingOnly.Checked && (onShare || r.Build <= shareMax)) continue;
                string status = onShare ? (t != null && t.Build?.Build == r.Build ? "APPROVED" : "")
                              : r.Build > shareMax ? "NEW - not on share" : "older, not on share";
                dt.Rows.Add(r.ReleaseDate.HasValue ? (object)r.ReleaseDate.Value : DBNull.Value, r.Type, r.Label, r.KB, r.Version, onShare ? "Yes" : "No", status);
                if (!chkMissingOnly.Checked && dt.Rows.Count >= 25) break;
            }
            dgUpdates.DataSource = dt;
            if (dgUpdates.Columns.Contains("Released")) dgUpdates.Columns["Released"].DefaultCellStyle.Format = "MM/dd/yyyy";
        }

        void DownloadSelected()
        {
            int m = SelectedMajor();
            var picked = dgUpdates.SelectedRows.Cast<DataGridViewRow>()
                .Select(g => _releases.FirstOrDefault(r => r.Major == m && r.KB == Convert.ToString(g.Cells["KB"].Value)))
                .Where(r => r != null).Distinct().ToList();
            if (picked.Count == 0) return;
            var folder = System.IO.Path.Combine(PatchRepo.Root, UpdateIndex.FolderFor(m, _files));
            if (MessageBox.Show(this,
                    $"Download from the Microsoft Update Catalog into\r\n{folder}\r\n\r\n" +
                    string.Join("\r\n", picked.Select(r => $"  {r.KB}  {r.Label}  ({r.Version})")) +
                    "\r\n\r\nEach file is ~400-900 MB. A PowerShell window shows progress (dbatools Save-DbaKbUpdate).",
                    "Download SQL Updates", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            try { UpdateIndex.Download(picked, _files); }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error); }
        }

        void Scan()
        {
            Cursor = Cursors.WaitCursor;
            lblInfo.Text = "Scanning " + PatchRepo.Root + " ...";
            Application.DoEvents();
            try
            {
                _files = PatchRepo.Scan(out var errors);
                _targets = PatchRepo.LoadTargets();
                try
                {
                    _serverVersions = Db.Query("SELECT SqlVersion FROM patch.Server WHERE Inactive = 0 AND SqlVersion IS NOT NULL");
                }
                catch { _serverVersions = new DataTable(); _serverVersions.Columns.Add("SqlVersion"); }
                BuildTargets();
                lblInfo.Text = $"{_files.Count} installer(s) found in {PatchRepo.Root}" +
                               (errors.Count > 0 ? "   |   " + string.Join("; ", errors.Take(3)) : "") +
                               "\r\nBuild = installer file version = the exact SQL build it installs.";
            }
            finally { Cursor = Cursors.Default; }
        }

        void BuildTargets()
        {
            var dt = new DataTable();
            dt.Columns.Add("Major", typeof(int));
            dt.Columns.Add("Version"); dt.Columns.Add("Approved"); dt.Columns.Add("Approved Build"); dt.Columns.Add("File on Share");
            dt.Columns.Add("Latest on Share"); dt.Columns.Add("Latest from Microsoft"); dt.Columns.Add("Servers", typeof(int)); dt.Columns.Add("Compliant", typeof(int));
            dt.Columns.Add("Behind", typeof(int)); dt.Columns.Add("Approved File"); dt.Columns.Add("Set By");

            var majors = _files.Where(f => f.Major >= 13).Select(f => f.Major)
                .Concat(_targets.Keys)
                .Concat(_serverVersions.Rows.Cast<DataRow>().Select(r => PatchRepo.ParseBuild(Db.Str(r, "SqlVersion"))?.Major ?? 0))
                .Where(m => m > 0).Distinct().OrderByDescending(m => m);
            foreach (var m in majors)
            {
                _targets.TryGetValue(m, out var t);
                var latest = _files.Where(f => f.Major == m).OrderByDescending(f => f.Build).FirstOrDefault();
                var vers = _serverVersions.Rows.Cast<DataRow>().Select(r => Db.Str(r, "SqlVersion")).Where(v => PatchRepo.ParseBuild(v)?.Major == m).ToList();
                int comp = 0, behind = 0;
                foreach (var v in vers)
                {
                    var c = PatchRepo.Compliance(v, _targets, out _);
                    if (c == "Compliant") comp++; else if (c == "Behind") behind++;
                }
                dt.Rows.Add(m, PatchRepo.MajorName(m),
                    t == null ? "(none)" : (string.IsNullOrEmpty(t.TargetLabel) ? t.TargetKB : t.TargetLabel),
                    t?.TargetBuild ?? "",
                    t == null ? "" : File.Exists(PatchRepo.FullPath(t.TargetFile)) ? "OK" : "MISSING",
                    latest == null ? "" : $"{(latest.Label == "" ? latest.KB : latest.Label)} ({latest.BuildText})" + (t != null && latest.Build.CompareTo(t.Build) > 0 ? "  NEWER" : ""),
                    MsLatest(m, latest),
                    vers.Count, comp, behind, t?.TargetFile ?? "", t == null ? "" : $"{t.ModifiedBy} {t.ModifiedDT:MM/dd/yyyy}");
            }
            int keep = SelectedMajor();
            dgTargets.DataSource = dt;
            dgTargets.Columns["Major"].Visible = false;
            foreach (DataGridViewRow r in dgTargets.Rows)
                if (Convert.ToInt32(r.Cells["Major"].Value) == keep) { r.Selected = true; dgTargets.CurrentCell = r.Cells[1]; }
            ShowFiles();
        }

        string MsLatest(int major, PatchFile latestOnShare)
        {
            var ms = _releases.Where(r => r.Major == major && !r.Retired).OrderByDescending(r => r.Build).FirstOrDefault();
            if (ms == null) return "";
            int shareBuild = latestOnShare?.Build.Build ?? 0;
            int newer = _releases.Count(r => r.Major == major && !r.Retired && r.Build > shareBuild);
            return $"{ms.Label} {ms.KB} ({ms.Version}, {ms.ReleaseDate:MM/dd/yyyy})" + (newer > 0 ? $"  {newer} NOT ON SHARE" : "  up to date");
        }

        int SelectedMajor() =>
            dgTargets.CurrentRow?.DataBoundItem is DataRowView v ? Convert.ToInt32(v["Major"]) : -1;

        PatchFile SelectedFile() =>
            dgFiles.CurrentRow?.DataBoundItem is DataRowView v ? _files.FirstOrDefault(f => f.RelPath == Convert.ToString(v["Path"])) : null;

        void ShowFiles()
        {
            int m = SelectedMajor();
            _targets.TryGetValue(m, out var t);
            var dt = new DataTable();
            dt.Columns.Add("Approved"); dt.Columns.Add("Label"); dt.Columns.Add("KB"); dt.Columns.Add("Build");
            dt.Columns.Add("File"); dt.Columns.Add("Size MB", typeof(long)); dt.Columns.Add("Modified", typeof(DateTime)); dt.Columns.Add("Path");
            foreach (var f in _files.Where(f => f.Major == m))
                dt.Rows.Add(t != null && string.Equals(t.TargetFile, f.RelPath, StringComparison.OrdinalIgnoreCase) ? "APPROVED" : "",
                    f.Label, f.KB, f.BuildText, f.FileName, f.SizeMB, f.Modified, f.RelPath);
            dgFiles.DataSource = dt;
        }

        void SetTarget()
        {
            var f = SelectedFile();
            if (f == null) return;
            if (MessageBox.Show(this, $"Approve {f.FileName}\r\nbuild {f.BuildText} as the target patch for {PatchRepo.MajorName(f.Major)}?",
                    "Set Approved Target", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            try { PatchRepo.SaveTarget(f); Changed = true; }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error); }
            _targets = PatchRepo.LoadTargets();
            BuildTargets();
        }

        void ClearTarget()
        {
            int m = SelectedMajor();
            if (m < 0 || !_targets.ContainsKey(m)) return;
            if (MessageBox.Show(this, $"Clear the approved patch for {PatchRepo.MajorName(m)}?", "Clear Target",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            try { PatchRepo.ClearTarget(m); Changed = true; }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error); }
            _targets = PatchRepo.LoadTargets();
            BuildTargets();
        }

        void Color_(object sender, DataGridViewCellFormattingEventArgs e)
        {
            var g = (DataGridView)sender;
            if (e.RowIndex < 0 || e.Value == null) return;
            var col = g.Columns[e.ColumnIndex].Name;
            var v = Convert.ToString(e.Value);
            if ((col == "File on Share" && v == "MISSING") || (col == "Behind" && v != "0") || (col == "Approved" && v == "(none)"))
                { e.CellStyle.BackColor = Color.FromArgb(255, 199, 206); e.CellStyle.ForeColor = Color.FromArgb(156, 0, 6); }
            else if ((col == "File on Share" && v == "OK") || (col == "Approved" && v == "APPROVED"))
                { e.CellStyle.BackColor = Color.FromArgb(198, 239, 206); e.CellStyle.ForeColor = Color.FromArgb(0, 97, 0); }
            else if ((col == "Latest from Microsoft" && v.EndsWith("NOT ON SHARE")) || (col == "Status" && v.StartsWith("NEW")))
                { e.CellStyle.BackColor = Color.FromArgb(255, 235, 156); e.CellStyle.ForeColor = Color.FromArgb(156, 87, 0); }
            else if ((col == "Latest from Microsoft" && v.EndsWith("up to date")) || (col == "On Share" && v == "Yes"))
                { e.CellStyle.BackColor = Color.FromArgb(198, 239, 206); e.CellStyle.ForeColor = Color.FromArgb(0, 97, 0); }
            else if (col == "Type" && (v == "Security Update" || v == "GDR"))
                { e.CellStyle.ForeColor = Color.DarkRed; e.CellStyle.Font = new Font(g.Font, FontStyle.Bold); }
            else if (col == "Latest on Share" && v.EndsWith("NEWER"))
                { e.CellStyle.BackColor = Color.FromArgb(255, 235, 156); e.CellStyle.ForeColor = Color.FromArgb(156, 87, 0); }
        }
    }
}
