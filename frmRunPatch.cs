using System;
using System.Collections.Generic;
using System.Data;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace PatchAdministration
{
    /// <summary>Confirm + options for patching the selected servers now or at their schedule window.</summary>
    internal class frmRunPatch : Form
    {
        readonly List<DataRow> _rows;
        readonly Dictionary<int, PatchTarget> _targets;
        readonly DataGridView dg = new DataGridView();
        readonly RadioButton rbNow = new RadioButton { Text = "Patch &now", AutoSize = true, Checked = true };
        readonly RadioButton rbWindow = new RadioButton { Text = "At each server's next &schedule window", AutoSize = true };
        readonly RadioButton rbAt = new RadioButton { Text = "&At:", AutoSize = true };
        readonly DateTimePicker dtpAt = new DateTimePicker { Format = DateTimePickerFormat.Custom, CustomFormat = "MM/dd/yyyy HH:mm", Width = 140 };
        readonly CheckBox chkRestart = new CheckBox { Text = "Allow server &restart only when the installer requires it (exit 3010) - no restart otherwise", AutoSize = true };
        readonly CheckBox chkPrimary = new CheckBox { Text = "Allow patching AG &PRIMARY replicas (not recommended - fail over first)", AutoSize = true };
        readonly ComboBox cboBackup = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 330 };
        readonly ComboBox cboAlert = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 330 };
        readonly NumericUpDown numParallel = new NumericUpDown { Minimum = 1, Maximum = 20, Width = 50 };
        readonly NumericUpDown numLead = new NumericUpDown { Minimum = 0, Maximum = 720, Increment = 5, Width = 55 };
        readonly Label lblLead = new Label { AutoSize = true, Padding = new Padding(0, 4, 0, 0) };
        static readonly string[] BackupCodes = { "AdHoc", "None" };      // pre-patch backup: Ad hoc job only (Rubrik removed 12/02/2026)
        static readonly string[] AlertCodes = { "Mail", "Page", "None" };
        static string _lastBackup = "AdHoc", _lastAlert = "Mail";    // remembered while the app is open
        readonly CheckBox chkIntegrity = new CheckBox { Text = "&Integrity check after patching (DBCC CHECKDB WITH PHYSICAL_ONLY on every database; errors are mailed to the DBA DL, no page)", AutoSize = true, Checked = true };
        readonly Dictionary<int, Task<BackupEstimate.Result>> _est = new Dictionary<int, Task<BackupEstimate.Result>>();
        readonly CheckBox chkAgFailover = new CheckBox { Text = "AlwaysOn: patch &secondaries first, then FAIL OVER automatically (synchronous, no data loss) and patch the old primary", AutoSize = true, Checked = true };
        readonly FlowLayoutPanel agPanel = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Margin = new Padding(16, 0, 0, 0) };
        readonly Dictionary<string, ComboBox> _agKeep = new Dictionary<string, ComboBox>(StringComparer.OrdinalIgnoreCase);
        readonly DataTable _allServers;
        FlowLayoutPanel _opts;
        Dictionary<string, AgPairs.Ag> _ags = new Dictionary<string, AgPairs.Ag>();
        readonly Label lblInfo = new Label { AutoSize = false, Height = 70, Dock = DockStyle.Bottom, ForeColor = Color.DarkRed, Padding = new Padding(8, 4, 8, 0) };
        // mails sent by the runner when the run finishes
        readonly CheckBox chkReport = new CheckBox { Text = "Send the &DBA summary report to:", AutoSize = true, Checked = true, Margin = new Padding(3, 5, 3, 0) };
        readonly TextBox txtReportTo = new TextBox { Width = 420 };
        readonly DataGridView dgOwners = new DataGridView();
        readonly Dictionary<string, string> _ownerWas = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, List<int>> _appServers = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);

        public List<int> CreatedRuns { get; } = new List<int>();

        /// <param name="runNow">true = "Run Now" confirm pop-up: no schedule options, starts immediately.</param>
        public frmRunPatch(List<DataRow> rows, Dictionary<int, PatchTarget> targets, bool runNow = false, DataTable allServers = null)
        {
            _rows = rows; _targets = targets; _allServers = allServers;
            Text = runNow ? $"Run Now - confirm patching {rows.Count} server(s)" : $"Run Patch - {rows.Count} server(s)";
            Icon = frmMain.AppIcon;
            StartPosition = FormStartPosition.CenterParent;
            Size = new Size(1150, 820);
            Font = new Font("Microsoft Sans Serif", 8.25f);
            dtpAt.Value = DateTime.Now.AddMinutes(30);

            dg.Dock = DockStyle.Fill; dg.ReadOnly = true; dg.AllowUserToAddRows = false; dg.RowHeadersVisible = false;
            dg.BackgroundColor = SystemColors.Window; dg.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.AllCells;
            dg.SelectionMode = DataGridViewSelectionMode.FullRowSelect;

            var opts = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 223, FlowDirection = FlowDirection.TopDown, Padding = new Padding(8) };
            var whenRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
            whenRow.Controls.AddRange(new Control[] { rbNow, rbWindow, rbAt, dtpAt });
            cboBackup.Items.AddRange(new object[] { "Ad hoc backup job (" + Db.Setting("AdHocBackupJob", "DBA - Backup - Ad hoc") + ")", "No backup" });
            cboAlert.Items.AddRange(new object[] { "Mail the DBA DL (" + Db.Setting("AlertMailTo", "sql-alerts@example.com") + ")",
                                                   "Mail + page on-call DBA (" + Db.Setting("PageDbaJob", "Page DBA") + " job)", "Log only - no alert" });
            cboBackup.SelectedIndex = Math.Max(0, Array.IndexOf(BackupCodes, _lastBackup));
            cboAlert.SelectedIndex = Array.IndexOf(AlertCodes, _lastAlert);
            Control Row(string label, Control c)
            {
                var p = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 2, 0, 0) };
                p.Controls.Add(new Label { Text = label, Width = 190, TextAlign = ContentAlignment.MiddleLeft, Height = 22 });
                p.Controls.Add(c);
                return p;
            }
            numLead.Value = Math.Min(numLead.Maximum, Math.Max(0, Db.SettingInt("BackupLeadMin", 30)));
            var backupRow = (FlowLayoutPanel)Row("Pre-patch &backup (must succeed):", cboBackup);
            var leadBox = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(12, 0, 0, 0) };
            leadBox.Controls.Add(new Label { Text = "start", AutoSize = true, Padding = new Padding(0, 4, 0, 0) });
            leadBox.Controls.Add(numLead);
            leadBox.Controls.Add(lblLead);
            backupRow.Controls.Add(leadBox);
            numParallel.Value = Math.Min(numParallel.Maximum, Math.Max(1, Db.SettingInt("PatchParallelism", 4)));
            var parRow = (FlowLayoutPanel)Row("Patch at the &same time:", numParallel);
            parRow.Controls.Add(new Label { Text = "servers  (never two instances on one host, never two replicas of the same AG; AG primaries after their secondaries)", AutoSize = true, ForeColor = Color.DimGray, Padding = new Padding(4, 5, 0, 0) });
            opts.Controls.AddRange(new Control[] { whenRow, parRow, chkRestart, chkPrimary, chkAgFailover, agPanel, backupRow, Row("If SQL health &FAILS after patch:", cboAlert), chkIntegrity });
            _opts = opts;
            chkAgFailover.CheckedChanged += (s, e) => { agPanel.Enabled = chkAgFailover.Checked; Fill(); };
            void SyncLead()
            {
                bool sched = !rbNow.Checked && cboBackup.SelectedIndex >= 0 && BackupCodes[cboBackup.SelectedIndex] != "None";
                leadBox.Visible = sched;
                lblLead.Text = "min before the window at least - big servers start earlier (size estimate x 1.5)";
            }
            rbNow.CheckedChanged += (s, e) => { SyncLead(); Fill(); };
            rbWindow.CheckedChanged += (s, e) => Fill();
            rbAt.CheckedChanged += (s, e) => Fill();
            numLead.ValueChanged += (s, e) => Fill();
            numParallel.ValueChanged += (s, e) => Fill();
            cboBackup.SelectedIndexChanged += (s, e) => { SyncLead(); Fill(); };
            SyncLead();

            var btns = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, Height = 40, Padding = new Padding(6) };
            var ok = new Button { Text = "&Start / Schedule", Width = 120 };
            var cancel = new Button { Text = "Cancel", Width = 90, DialogResult = DialogResult.Cancel };
            btns.Controls.AddRange(new Control[] { cancel, ok });
            var mails = BuildMailsPanel();
            Controls.Add(dg); Controls.Add(lblInfo); Controls.Add(opts); Controls.Add(mails); Controls.Add(btns);
            CancelButton = cancel;
            if (runNow)
            {
                whenRow.Visible = false;
                rbNow.Checked = true;
                opts.Height = 173;
                ok.Text = "&Run Now";
                ok.Font = new Font(Font, FontStyle.Bold);
                AcceptButton = null;     // never start with a stray Enter
            }

            ok.Click += (s, e) => Go();
            dtpAt.ValueChanged += (s, e) => rbAt.Checked = true;
            chkPrimary.CheckedChanged += (s, e) => Fill();
            chkRestart.CheckedChanged += (s, e) => Fill();
            dg.CellFormatting += (s, e) =>
            {
                if (e.RowIndex < 0 || dg.Columns[e.ColumnIndex].Name != "Will") return;
                var v = Convert.ToString(e.Value);
                e.CellStyle.ForeColor = v.Contains("warning") ? Color.DarkOrange : v.StartsWith("Patch") ? Color.DarkGreen : Color.DarkRed;
                e.CellStyle.Font = new Font(dg.Font, FontStyle.Bold);
            };
            Load += (s, e) => { SetupAgs(); FillOwners(); StartEstimates(); Fill(); };
        }

        /// <summary>"When the run finishes": DBA summary address + one row per application for the app owners' addresses.</summary>
        Control BuildMailsPanel()
        {
            var box = new GroupBox { Text = "When the run finishes - mails", Dock = DockStyle.Bottom, Height = 190, Padding = new Padding(8, 4, 8, 6) };
            var top = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 28, WrapContents = false };
            txtReportTo.Text = PatchRuns.ReportMailTo;
            chkReport.CheckedChanged += (s, e) => txtReportTo.Enabled = chkReport.Checked;
            top.Controls.AddRange(new Control[] { chkReport, txtReportTo,
                new Label { Text = "(results, backups, health and every database, for the DBAs)", AutoSize = true, ForeColor = Color.DimGray, Margin = new Padding(6, 6, 0, 0) } });
            var lbl = new Label
            {
                Dock = DockStyle.Top, Height = 34, ForeColor = Color.DimGray, Padding = new Padding(2, 4, 0, 0),
                Text = "App owners: enter their addresses per application (separate with ;). They get \"patched - all databases online - please check your application\" " +
                       "only when every server of that application is patched and all its databases are online; otherwise nothing goes to them and the DBA summary says why. " +
                       $"Cc / Reply-To: {PatchRuns.AppOwnerCc}. Addresses are remembered for next time."
            };
            dgOwners.Dock = DockStyle.Fill; dgOwners.AllowUserToAddRows = false; dgOwners.AllowUserToDeleteRows = false; dgOwners.RowHeadersVisible = false;
            dgOwners.BackgroundColor = SystemColors.Window; dgOwners.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
            dgOwners.EditMode = DataGridViewEditMode.EditOnEnter; dgOwners.SelectionMode = DataGridViewSelectionMode.CellSelect;
            dgOwners.Columns.Add(new DataGridViewCheckBoxColumn { Name = "Notify", HeaderText = "Notify", FillWeight = 8 });
            dgOwners.Columns.Add(new DataGridViewTextBoxColumn { Name = "App", HeaderText = "Application", ReadOnly = true, FillWeight = 22 });
            dgOwners.Columns.Add(new DataGridViewTextBoxColumn { Name = "Servers", HeaderText = "Servers in this run", ReadOnly = true, FillWeight = 30 });
            dgOwners.Columns.Add(new DataGridViewTextBoxColumn { Name = "Emails", HeaderText = "App owner emails (separate with ;)", FillWeight = 40 });
            dgOwners.Columns["App"].DefaultCellStyle.BackColor = dgOwners.Columns["Servers"].DefaultCellStyle.BackColor = Color.FromArgb(245, 245, 245);
            dgOwners.CurrentCellDirtyStateChanged += (s, e) => { if (dgOwners.IsCurrentCellDirty && dgOwners.CurrentCell is DataGridViewCheckBoxCell) dgOwners.CommitEdit(DataGridViewDataErrorContexts.Commit); };
            dgOwners.CellEndEdit += (s, e) =>
            {
                if (dgOwners.Columns[e.ColumnIndex].Name != "Emails") return;
                var row = dgOwners.Rows[e.RowIndex];
                row.Cells["Notify"].Value = !string.IsNullOrWhiteSpace(Convert.ToString(row.Cells["Emails"].Value));
            };
            box.Controls.Add(dgOwners); box.Controls.Add(lbl); box.Controls.Add(top);
            return box;
        }

        static string AppKey(DataRow r) => Db.Str(r, "Application").Trim() == "" ? "(no application) " + Db.Str(r, "ServerName") : Db.Str(r, "Application").Trim();

        void FillOwners()
        {
            dgOwners.Rows.Clear(); _ownerWas.Clear(); _appServers.Clear();
            var saved = new Dictionary<int, string>();
            try
            {
                var ids = string.Join(",", _rows.Select(r => Convert.ToInt32(r["server_id"])));
                if (ids != "")
                    foreach (DataRow r in Db.Query($"SELECT server_id, AppOwnerEmail FROM patch.Server WHERE server_id IN ({ids}) AND AppOwnerEmail IS NOT NULL").Rows)
                        saved[Convert.ToInt32(r["server_id"])] = Db.Str(r, "AppOwnerEmail");
            }
            catch { }
            foreach (var g in _rows.GroupBy(AppKey).OrderBy(g => g.Key))
            {
                var ids = g.Select(r => Convert.ToInt32(r["server_id"])).ToList();
                _appServers[g.Key] = ids;
                var mail = ids.Select(i => saved.TryGetValue(i, out var m) ? m : "").FirstOrDefault(m => m != "") ?? "";
                _ownerWas[g.Key] = mail;
                var names = string.Join(", ", g.Select(r => Db.Str(r, "ServerName") + (Verdict(r, out _).StartsWith("Patch") ? "" : " (skipped)")));
                dgOwners.Rows.Add(mail != "", g.Key, names, mail);
            }
            var h = 24 + 23 * Math.Max(1, Math.Min(4, dgOwners.Rows.Count));
            dgOwners.Parent.Height = 28 + 34 + h + 22;
        }

        static readonly System.Text.RegularExpressions.Regex MailRx = new System.Text.RegularExpressions.Regex(@"^[^@\s;,<>""]+@[^@\s;,<>""]+\.[^@\s;,<>""]+$");

        /// <summary>"a@x.org; b@x.org" -> normalised list, or null + bad entries.</summary>
        static string CleanMails(string text, out List<string> bad)
        {
            var parts = (text ?? "").Split(new[] { ';', ',', ' ', '\r', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries).Select(p => p.Trim()).ToList();
            bad = parts.Where(p => !MailRx.IsMatch(p)).ToList();
            return string.Join("; ", parts.Distinct(StringComparer.OrdinalIgnoreCase));
        }

        /// <summary>Reads the mails section. Returns false (and shows why) when an address is wrong.</summary>
        bool ReadMails(out string reportTo, out List<PatchRuns.OwnerNotify> notify)
        {
            reportTo = null; notify = new List<PatchRuns.OwnerNotify>();
            dgOwners.EndEdit();
            var problems = new List<string>();
            if (chkReport.Checked)
            {
                reportTo = CleanMails(txtReportTo.Text, out var bad);
                if (reportTo == "") problems.Add("DBA summary report: no address (untick it to send none)");
                if (bad.Count > 0) problems.Add("DBA summary report: " + string.Join(", ", bad));
            }
            foreach (DataGridViewRow row in dgOwners.Rows)
            {
                var app = Convert.ToString(row.Cells["App"].Value);
                var mails = CleanMails(Convert.ToString(row.Cells["Emails"].Value), out var bad);
                if (bad.Count > 0) { problems.Add(app + ": " + string.Join(", ", bad)); continue; }
                if (row.Cells["Notify"].Value is bool b && b)
                {
                    if (mails == "") { problems.Add(app + ": Notify is ticked but there is no address"); continue; }
                    notify.Add(new PatchRuns.OwnerNotify { Application = app, MailTo = mails, ServerIds = _appServers[app] });
                }
            }
            if (problems.Count == 0) return true;
            MessageBox.Show(this, "Please fix these mail addresses:\r\n\r\n" + string.Join("\r\n", problems), Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }

        /// <summary>Remembers changed owner addresses on the servers (prefilled next time).</summary>
        void SaveOwnerEmails()
        {
            foreach (DataGridViewRow row in dgOwners.Rows)
            {
                var app = Convert.ToString(row.Cells["App"].Value);
                var mails = CleanMails(Convert.ToString(row.Cells["Emails"].Value), out _);
                if (_ownerWas.TryGetValue(app, out var was) && string.Equals(was, mails, StringComparison.OrdinalIgnoreCase)) continue;
                try { PatchRuns.SaveOwnerEmails(_appServers[app], mails); } catch { }
            }
        }

        /// <summary>AG pairs: offer to add the partner replicas, then one "keep primary on" choice per AG.</summary>
        void SetupAgs()
        {
            try { _ags = AgPairs.Load(); } catch { _ags = new Dictionary<string, AgPairs.Ag>(); }
            var inRun = new HashSet<int>(_rows.Select(r => Convert.ToInt32(r["server_id"])));
            var myAgs = _rows.SelectMany(r => AgPairs.Of(_ags, Convert.ToInt32(r["server_id"]))).GroupBy(a => a.Name).Select(g => g.First()).ToList();
            if (_allServers != null && myAgs.Count > 0)
            {
                var missing = myAgs.SelectMany(a => a.ServerId.Values).Distinct().Where(id => !inRun.Contains(id))
                                   .Select(id => _allServers.Rows.Cast<DataRow>().FirstOrDefault(r => Convert.ToInt32(r["server_id"]) == id))
                                   .Where(r => r != null).ToList();
                if (missing.Count > 0 && MessageBox.Show(this,
                        "These servers are AlwaysOn partners of the selected server(s) but are not in this run:\r\n\r\n" +
                        string.Join("\r\n", missing.Select(r => "  " + Db.Str(r, "ServerName") + "  (" + Db.Str(r, "AGRole") + ")")) +
                        "\r\n\r\nAdd them so the whole AG is patched as a pair (secondaries first, then failover, then the old primary)?",
                        "AlwaysOn Pair", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                {
                    _rows.AddRange(missing);
                    Text = Text.Replace(Regex(Text), _rows.Count.ToString());
                }
            }
            myAgs = _rows.SelectMany(r => AgPairs.Of(_ags, Convert.ToInt32(r["server_id"]))).GroupBy(a => a.Name).Select(g => g.First()).OrderBy(a => a.Name).ToList();
            agPanel.Controls.Clear(); _agKeep.Clear();
            foreach (var ag in myAgs)
            {
                var cbo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 330 };
                var items = new List<Choice> { new Choice(ag.Primary, $"Original primary ({(ag.Primary == "" ? "unknown" : ag.Primary)}) - fail back") };
                foreach (var rep in ag.Replicas.Where(x => !x.Equals(ag.Primary, StringComparison.OrdinalIgnoreCase)))
                    items.Add(new Choice(rep, rep + (ag.Mode.TryGetValue(rep, out var m) && m != "SYNCHRONOUS_COMMIT" ? " (async - not allowed)" : "")));
                items.Add(new Choice("", "Leave wherever it ends up"));
                cbo.Items.AddRange(items.Cast<object>().ToArray());           // plain items: selectable right away (no data binding)
                string pref = null;                                           // null = original, "" = leave, else replica
                try { pref = AgPairs.Preference(ag.Name); } catch { }
                var idx = pref == null ? 0 : items.FindIndex(i => i.Value.Equals(pref, StringComparison.OrdinalIgnoreCase));
                cbo.SelectedIndex = idx < 0 ? 0 : idx;
                var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 1, 0, 1) };
                row.Controls.Add(new Label { Text = $"{ag.Name} - keep primary on:", Width = 230, TextAlign = ContentAlignment.MiddleLeft, Height = 22 });
                row.Controls.Add(cbo);
                agPanel.Controls.Add(row);
                _agKeep[ag.Name] = cbo;
            }
            chkAgFailover.Visible = agPanel.Visible = myAgs.Count > 0;
            if (myAgs.Count > 0) { _opts.Height += 24 + 26 * myAgs.Count; Height += 24 + 26 * myAgs.Count; }
        }

        sealed class Choice
        {
            public readonly string Value, Text;
            public Choice(string value, string text) { Value = value ?? ""; Text = text; }
            public override string ToString() => Text;
        }

        static string Regex(string title) => System.Text.RegularExpressions.Regex.Match(title, @"\d+").Value;

        /// <summary>AG -> (original primary, keep primary or "") for the AGs touched by these servers.</summary>
        Dictionary<string, Tuple<string, string>> AgChoices(IEnumerable<DataRow> servers)
        {
            var d = new Dictionary<string, Tuple<string, string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var ag in servers.SelectMany(r => AgPairs.Of(_ags, Convert.ToInt32(r["server_id"]))))
            {
                if (d.ContainsKey(ag.Name) || !_agKeep.TryGetValue(ag.Name, out var cbo)) continue;
                d[ag.Name] = Tuple.Create(ag.Primary, (cbo.SelectedItem as Choice)?.Value ?? ag.Primary);
            }
            return d;
        }

        bool IsAgPrimary(DataRow r) => Db.Str(r, "AGRole").Contains("PRIMARY") || Db.Str(r, "PatchReadiness").StartsWith("PRIMARY");

        /// <summary>Backup size / time per server, measured on the server itself (runs in the background, grid refreshes).</summary>
        void StartEstimates()
        {
            foreach (var r in _rows)
            {
                int id = Convert.ToInt32(r["server_id"]);
                if (_est.ContainsKey(id)) continue;
                var t = BackupEstimate.RunAsync(Db.Str(r, "ServerName"));
                _est[id] = t;
                t.ContinueWith(_ => { try { if (IsHandleCreated && !IsDisposed) BeginInvoke((Action)Fill); } catch { } });
            }
        }

        BackupEstimate.Result Est(DataRow r) =>
            _est.TryGetValue(Convert.ToInt32(r["server_id"]), out var t) && t.IsCompleted ? t.Result : null;

        DateTime? WindowOf(DataRow r) =>
            rbNow.Checked ? (DateTime?)null : rbAt.Checked ? dtpAt.Value : r["NextPatch"] == DBNull.Value ? (DateTime?)null : (DateTime)r["NextPatch"];

        string BackupStartText(DataRow r)
        {
            var method = cboBackup.SelectedIndex < 0 ? "None" : BackupCodes[cboBackup.SelectedIndex];
            if (method == "None") return "(no backup)";
            if (rbNow.Checked) return "now, then patch";
            var w = WindowOf(r);
            if (w == null) return "";
            var e = Est(r);
            if (method == "AdHoc" && e == null) return "estimating...";
            var lead = BackupEstimate.LeadMinutes(e, (int)numLead.Value);
            var at = w.Value.AddMinutes(-lead);
            return at.ToString("ddd HH:mm") + $" ({lead} min before)" + (at < DateTime.Now ? " - LATE, patch waits" : "");
        }

        string Verdict(DataRow r, out PatchTarget t)
        {
            var comp = PatchRepo.Compliance(Db.Str(r, "SqlVersion"), _targets, out t);
            if (Db.IsAdminHost(Db.Str(r, "HostName")) || Db.IsAdminHost(Db.Str(r, "ServerName")))
                return "Skip - hosts the Admin DB this app runs on (patch it by hand, out of hours)";
            if (t == null) return Db.Str(r, "SqlVersion") == "" ? "Skip - version unknown, run a check first" : "Skip - no approved patch for this version";
            if (comp == "Compliant" || comp == "Newer") return "Skip - already on/after target";
            if (Db.Str(r, "Connectivity") != "OK") return "Skip - last check: " + Db.Str(r, "Connectivity");
            if (IsAgPrimary(r) && chkAgFailover.Checked && chkAgFailover.Visible) return "Patch - after failing over to a patched secondary";
            if (Db.Str(r, "PatchReadiness").StartsWith("PRIMARY") && !chkPrimary.Checked) return "Runner will skip - AG PRIMARY";
            if (Db.Str(r, "PatchReadiness").StartsWith("AG NOT HEALTHY")) return "Skip - AG not healthy";
            if (Db.Get<bool?>(r, "RebootPending") == true) return "Patch (warning: reboot already pending)";
            return "Patch";
        }

        void Fill()
        {
            var dt = new DataTable();
            foreach (var c in new[] { "Will", "Server", "Environment", "Version", "Approved Patch", "Readiness", "Next Window", "Backup Size / Time", "Backup Starts" }) dt.Columns.Add(c);
            foreach (var r in _rows)
            {
                var v = Verdict(r, out var t);
                var e = Est(r);
                dt.Rows.Add(v, Db.Str(r, "ServerName"), Db.Str(r, "Environment"), $"{Db.Str(r, "SqlVersion")} {Db.Str(r, "UpdateLevel")}",
                    PatchRepo.TargetText(t), Db.Str(r, "PatchReadiness"),
                    r["NextPatch"] == DBNull.Value ? "(no schedule)" : ((DateTime)r["NextPatch"]).ToString("ddd MM/dd/yyyy HH:mm"),
                    e == null ? "estimating..." : e.Error != null ? "unknown: " + e.Error : $"{e.SizeGB:0.#} GB ~ {e.Minutes} min ({e.SpeedBasis})",
                    BackupStartText(r));
            }
            int keep = dg.FirstDisplayedScrollingRowIndex;
            dg.DataSource = dt;
            if (keep > 0 && keep < dg.Rows.Count) dg.FirstDisplayedScrollingRowIndex = keep;
            lblInfo.Text = "Each server runs the approved installer straight from " + PatchRepo.Root + " (setup /quiet /Action=Patch /InstanceName=<instance>) over WinRM, " +
                           "then the build is verified. You'll be asked for the PATCH ACCOUNT (local admin + WinRM on the servers, read on the share); SQL checks use " + Db.CurrentUser + ".\r\n" +
                           $"Up to {numParallel.Value} server(s) are patched at the same time, each in its own PowerShell window (one per host, one replica per AG). Scheduled runs need this PC on and you logged on at that time.";
        }

        void Go()
        {
            var patchable = _rows.Where(r => Verdict(r, out _).StartsWith("Patch")).ToList();
            if (patchable.Count == 0) { MessageBox.Show(this, "None of the selected servers can be patched (see the 'Will' column).", Text, MessageBoxButtons.OK, MessageBoxIcon.Information); return; }

            string when = rbNow.Checked ? "NOW" : rbAt.Checked ? dtpAt.Value.ToString("ddd MM/dd/yyyy HH:mm") : "at each server's next schedule window";
            if (rbAt.Checked && dtpAt.Value <= DateTime.Now) { MessageBox.Show(this, "Pick a time in the future.", Text); return; }
            if (rbWindow.Checked && patchable.Any(r => r["NextPatch"] == DBNull.Value))
            {
                MessageBox.Show(this, "These servers have no upcoming schedule window:\r\n" + string.Join("\r\n", patchable.Where(r => r["NextPatch"] == DBNull.Value).Select(r => Db.Str(r, "ServerName"))), Text);
                return;
            }
            if (!ReadMails(out var reportTo, out var notify)) return;
            var patchIds = new HashSet<int>(patchable.Select(r => Convert.ToInt32(r["server_id"])));
            var notifyNow = notify.Where(n => n.ServerIds.Any(patchIds.Contains)).ToList();
            string mailText = "\r\n\r\nWhen the run finishes:" +
                (reportTo == null ? "\r\n  no DBA summary report" : $"\r\n  DBA summary report to {reportTo}") +
                (notifyNow.Count == 0 ? "\r\n  no app owner mails" :
                    string.Concat(notifyNow.Select(n => $"\r\n  {n.Application} owners: {n.MailTo}  (if patched + all databases online)")));
            var backup = BackupCodes[cboBackup.SelectedIndex];
            var alert = AlertCodes[cboAlert.SelectedIndex];
            _lastBackup = backup; _lastAlert = alert;
            // the per-server lead times need the size estimates - wait for any still running (they time out after ~10 s)
            if (_est.Values.Any(t => !t.IsCompleted))
            {
                Cursor = Cursors.WaitCursor;
                try { Task.WaitAll(_est.Values.ToArray(), TimeSpan.FromSeconds(90)); } catch { }
                Cursor = Cursors.Default;
                Fill();
            }
            var estimates = patchable.ToDictionary(r => Convert.ToInt32(r["server_id"]), r => Est(r));
            bool agFo = chkAgFailover.Visible && chkAgFailover.Checked;
            var agAll = agFo ? AgChoices(patchable) : new Dictionary<string, Tuple<string, string>>();
            if (agFo && !rbNow.Checked && rbWindow.Checked)
            {
                // an AG split over different windows -> the primary's run can't fail over to a secondary that isn't patched yet
                var split = agAll.Keys.Where(ag => patchable.Where(r => AgPairs.Of(_ags, Convert.ToInt32(r["server_id"])).Any(a => a.Name == ag))
                                                            .Select(r => r["NextPatch"]).Distinct().Count() > 1).ToList();
                if (split.Count > 0 && MessageBox.Show(this, "These AGs have replicas in DIFFERENT schedule windows:\r\n  " + string.Join("\r\n  ", split) +
                        "\r\n\r\nThe primary is only patched (after failover) if a secondary was patched in an earlier window. Continue?",
                        Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            }
            string agText = !agFo || agAll.Count == 0 ? "" :
                "\r\n\r\nAlwaysOn (secondaries first, automatic failover, then the old primary):\r\n" +
                string.Join("\r\n", agAll.Select(a => $"  {a.Key}: primary now {a.Value.Item1}; at the end keep it on " +
                                                      (a.Value.Item2 == "" ? "wherever it ends up" : a.Value.Item2)));
            // production: no pre-patch backup or an already pending reboot needs a deliberate second "yes"
            bool IsProd(DataRow r) { var e = Db.Str(r, "Environment"); return e.IndexOf("prod", StringComparison.OrdinalIgnoreCase) >= 0 && !e.StartsWith("Non", StringComparison.OrdinalIgnoreCase); }
            var prodRows = patchable.Where(IsProd).ToList();
            var prodPending = prodRows.Where(r => Db.Get<bool?>(r, "RebootPending") == true).ToList();
            if (prodRows.Count > 0 && (backup == "None" || prodPending.Count > 0))
            {
                var w = new System.Text.StringBuilder($"{prodRows.Count} PRODUCTION server(s) in this run:\r\n" +
                    string.Join("\r\n", prodRows.Take(10).Select(r => "  " + Db.Str(r, "ServerName"))) + (prodRows.Count > 10 ? "\r\n  ..." : "") + "\r\n");
                if (backup == "None") w.Append("\r\n- NO pre-patch backup: if the patch damages a database there is no fresh backup to restore.");
                if (prodPending.Count > 0) w.Append($"\r\n- Reboot ALREADY pending on: {string.Join(", ", prodPending.Select(r => Db.Str(r, "ServerName")))} - the install may need a restart you did not plan for.");
                w.Append("\r\n\r\nApplications using these servers will be down while SQL restarts. Is this an agreed change window?\r\n\r\nContinue anyway?");
                if (MessageBox.Show(this, w.ToString(), "Production - confirm", MessageBoxButtons.YesNo, MessageBoxIcon.Stop, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            }
            var longest = patchable.Select(Est).Where(e => e != null && e.Error == null).OrderByDescending(e => e.Minutes).FirstOrDefault();
            if (MessageBox.Show(this,
                    $"Patch {patchable.Count} server(s) {when}, up to {numParallel.Value} at the same time?\r\n\r\n" + string.Join("\r\n", patchable.Take(15).Select(r => "  " + Db.Str(r, "ServerName"))) +
                    (patchable.Count > 15 ? "\r\n  ..." : "") +
                    $"\r\n\r\nPre-patch backup: {cboBackup.Text}" +
                    (backup == "None" ? "" : rbNow.Checked ? "  - runs first, then the patch" : $"  - starts at least {numLead.Value} min before the window (see 'Backup Starts'), the patch waits for it") +
                    (backup == "None" || longest == null ? "" : $"\r\nLargest: {longest.Server} {longest.SizeGB:0.#} GB, about {longest.Minutes} min") +
                    (backup == "None" ? "" : "\r\nSystem databases are backed up (copy-only) right before install. A server whose backup fails is NOT patched.") +
                    (chkIntegrity.Checked ? "\r\nAfter patching: DBCC CHECKDB WITH PHYSICAL_ONLY on every database." : "") +
                    agText +
                    $"\r\nSQL health is checked before and after; if it FAILS: {cboAlert.Text}" +
                    mailText +
                    $"\r\n\r\nSQL Server services on these servers WILL be stopped and restarted.{(chkRestart.Checked ? "\r\nThe server(s) may be REBOOTED." : "")}",
                    "Confirm Patch", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;

            // patch account pop-up: used on the servers for WinRM, reading the DBA share and restart
            var tmpCred = PatchRuns.PendingCredFile;
            try { System.IO.File.Delete(tmpCred); } catch { }
            bool haveCred = frmCredential.Ask(this, patchable.Count == 1 ? Db.Str(patchable[0], "ServerName") : patchable.Count + " servers", tmpCred);
            if (!haveCred && MessageBox.Show(this, $"No patch account entered.\r\nRun as {Db.CurrentUser}? It needs local admin + WinRM on every server, " +
                    "and without an account the servers cannot read the share (installer will be copied to C$ instead).",
                    "Run Patch", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

            try
            {
                SaveOwnerEmails();
                if (rbNow.Checked)
                {
                    foreach (var a in agAll) AgPairs.SavePreference(a.Key, a.Value.Item2 == a.Value.Item1 ? null : a.Value.Item2);
                    int id = PatchRuns.Create(patchable, _targets, null, chkRestart.Checked, chkPrimary.Checked, backup, alert, null, chkIntegrity.Checked, agFo, agAll, reportTo, notify, (int)numParallel.Value);
                    CreatedRuns.Add(id);
                    PatchRuns.SaveEstimates(id, estimates);
                    PatchRuns.CopyCredential(tmpCred, id);
                    PatchRuns.StartNow(id);
                }
                else
                {
                    var groups = rbAt.Checked
                        ? new[] { new { At = dtpAt.Value, Rows = patchable } }.ToList()
                        : patchable.GroupBy(r => (DateTime)r["NextPatch"]).Select(g => new { At = g.Key, Rows = g.ToList() }).ToList();
                    var lead = (int)numLead.Value;
                    var problems = new List<string>();
                    foreach (var g in groups)
                    {
                        var agG = agFo ? AgChoices(g.Rows) : null;
                        if (agG != null) foreach (var a in agG) AgPairs.SavePreference(a.Key, a.Value.Item2 == a.Value.Item1 ? null : a.Value.Item2);
                        int id = PatchRuns.Create(g.Rows, _targets, g.At, chkRestart.Checked, chkPrimary.Checked, backup, alert, backup == "None" ? (int?)null : lead, chkIntegrity.Checked, agFo, agG, reportTo, notify, (int)numParallel.Value);
                        CreatedRuns.Add(id);
                        PatchRuns.SaveEstimates(id, estimates);
                        PatchRuns.CopyCredential(tmpCred, id);
                        PatchRuns.Schedule(id, g.At);
                        if (backup != "None")
                            problems.AddRange(PatchRuns.ScheduleBackups(id, backup, g.At, lead, estimates).Select(p => $"Run {id}: {p}"));
                    }
                    if (problems.Count > 0)
                        MessageBox.Show(this, "The patch run(s) are scheduled, but some pre-patch backups could not be scheduled:\r\n\r\n" + string.Join("\r\n", problems),
                            "Pre-patch Backup", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                DialogResult = DialogResult.OK;
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Could not start the patch run!\r\n\r\n" + ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally { try { System.IO.File.Delete(tmpCred); } catch { } }
        }
    }
}
