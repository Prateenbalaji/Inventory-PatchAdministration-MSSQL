using System;
using System.Collections.Generic;
using System.Data;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace PatchAdministration
{
    internal class frmMain : Form
    {
        public static Icon AppIcon;

        readonly MenuStrip menu = new MenuStrip();
        readonly ToolStrip tools = new ToolStrip { GripStyle = ToolStripGripStyle.Hidden, ImageScalingSize = new Size(16, 16) };
        readonly StatusStrip status = new StatusStrip();
        readonly ToolStripStatusLabel lblEnv = new ToolStripStatusLabel(), lblUser = new ToolStripStatusLabel(), lblCount = new ToolStripStatusLabel { Spring = true, TextAlign = ContentAlignment.MiddleLeft }, lblBusy = new ToolStripStatusLabel();
        readonly ToolStripProgressBar progress = new ToolStripProgressBar { Visible = false, Width = 200 };
        readonly ToolStripTextBox txtFilter = new ToolStripTextBox { Width = 180, ToolTipText = "Filter servers" };
        readonly ToolStripComboBox cboEnvFilter = new ToolStripComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 110 };
        readonly ToolStripComboBox cboVersionFilter = new ToolStripComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 110, ToolTipText = "SQL Server version" };
        readonly ToolStripComboBox cboAppFilter = new ToolStripComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 160, ToolTipText = "Application" };
        readonly ToolStripButton btnProblems = new ToolStripButton("Problems only") { CheckOnClick = true };
        readonly ToolStripButton btnInactive = new ToolStripButton("Show inactive") { CheckOnClick = true };

        readonly TabControl tabsMain = new TabControl { Dock = DockStyle.Fill };
        readonly DataGridView dgServers = NewGrid();
        readonly DataGridView dgAg = NewGrid();
        readonly DataGridView dgLog = NewGrid();
        readonly TextBox txtDetail = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, Dock = DockStyle.Fill, Font = new Font("Consolas", 9f), BackColor = SystemColors.Window };

        DataTable _servers;
        Dictionary<int, PatchTarget> _targets = new Dictionary<int, PatchTarget>();
        /// <summary>Newest CU per major version from the public build index (Microsoft releases, cached a day); filled in the background.</summary>
        static Dictionary<int, SqlRelease> _latestCu = new Dictionary<int, SqlRelease>();
        readonly DataGridView dgRuns = NewGrid(), dgRunServers = NewGrid();
        readonly TextBox txtRunLog = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, Dock = DockStyle.Fill, Font = new Font("Consolas", 8.5f), BackColor = SystemColors.Window };
        readonly CheckBox chkAutoRefresh = new CheckBox { Text = "Auto-refresh every 5 s", Checked = true, AutoSize = true, Padding = new Padding(8, 4, 0, 0) };
        readonly System.Windows.Forms.Timer runTimer = new System.Windows.Forms.Timer { Interval = 5000 };
        int _shownRun = -1;
        bool _busy;
        CancellationTokenSource _cts;

        public frmMain()
        {
            try { AppIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
            Icon = AppIcon;
            Text = "Patch Administration";
            Size = new Size(1400, 860);
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Microsoft Sans Serif", 8.25f);

            BuildMenu();
            BuildToolbar();
            BuildBody();

            status.Items.AddRange(new ToolStripItem[] { lblEnv, new ToolStripSeparator(), lblUser, new ToolStripSeparator(), lblCount, lblBusy, progress });
            Controls.Add(tabsMain);
            Controls.Add(tools);
            Controls.Add(menu);
            Controls.Add(status);
            MainMenuStrip = menu;

            KeyPreview = true;
            KeyDown += (s, e) => { if (e.KeyCode == Keys.Escape && _busy) { _cts?.Cancel(); e.Handled = true; } };
            Shown += (s, e) => Startup();
            Shown += (s, e) => LoadLatestCu();
            FormClosing += (s, e) => _cts?.Cancel();
        }

        // ------------------------------------------------------------------ layout
        static DataGridView NewGrid()
        {
            var g = new DataGridView
            {
                Dock = DockStyle.Fill,
                AllowUserToAddRows = false,
                AllowUserToDeleteRows = false,
                ReadOnly = true,
                SelectionMode = DataGridViewSelectionMode.FullRowSelect,
                RowHeadersVisible = false,
                AutoGenerateColumns = false,
                BackgroundColor = SystemColors.Window,
                BorderStyle = BorderStyle.None,
                AllowUserToResizeRows = false,
            };
            g.AlternatingRowsDefaultCellStyle.BackColor = Color.FromArgb(245, 248, 252);
            g.RowTemplate.Height = 20;
            return g;
        }

        static void Col(DataGridView g, string prop, string header, int width, string format = null, bool fill = false)
        {
            var c = new DataGridViewTextBoxColumn { DataPropertyName = prop, Name = prop, HeaderText = header, Width = width, SortMode = DataGridViewColumnSortMode.Automatic };
            if (format != null) c.DefaultCellStyle.Format = format;
            if (fill) c.AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
            g.Columns.Add(c);
        }

        void BuildMenu()
        {
            ToolStripMenuItem M(string text, Action a, Keys k = Keys.None)
            {
                var i = new ToolStripMenuItem(text);
                if (a != null) i.Click += (s, e) => a();
                if (k != Keys.None) i.ShortcutKeys = k;
                return i;
            }
            var file = new ToolStripMenuItem("&File");
            file.DropDownItems.AddRange(new ToolStripItem[]
            {
                M("&Refresh", RefreshAll, Keys.F5),
                M("&Export to CSV...", ExportCsv, Keys.Control | Keys.E),
                new ToolStripSeparator(),
                M("E&xit", Close),
            });
            var srv = new ToolStripMenuItem("&Servers");
            srv.DropDownItems.AddRange(new ToolStripItem[]
            {
                M("&Add Server...", AddServer, Keys.Control | Keys.N),
                M("&Import from Inventory...", ImportServers, Keys.Control | Keys.I),
                M("&View\\Edit Server...", EditServer, Keys.Control | Keys.O),
                M("&Delete Server", DeleteServer, Keys.Control | Keys.D),
                new ToolStripSeparator(),
                M("&Copy Server Name", () => { var r = SelectedRows().FirstOrDefault(); if (r != null) Clipboard.SetText(Db.Str(r, "ServerName")); }),
            });
            var chk = new ToolStripMenuItem("&Checks");
            chk.DropDownItems.AddRange(new ToolStripItem[]
            {
                M("Verify &Connectivity (selected)", () => RunChecks(SelectedRows(), false), Keys.F6),
                M("Check Connectivity + &AG (selected)", () => RunChecks(SelectedRows(), true), Keys.F7),
                M("Check &Reboot Pending (selected)...", () => CheckRebootPending(SelectedRows()), Keys.Control | Keys.B),
                M("SQL &Health Check (selected)", () => RunHealthCheck(SelectedRows()), Keys.Control | Keys.H),
                M("SQL Health Check - All Visi&ble", () => RunHealthCheck(VisibleRows())),
                new ToolStripSeparator(),
                M("Verify Connectivity - All &Visible", () => RunChecks(VisibleRows(), false)),
                M("Check Connectivity + AG - All V&isible", () => RunChecks(VisibleRows(), true), Keys.F8),
                new ToolStripSeparator(),
                M("&Stop Checks  (Esc)", () => _cts?.Cancel()),
            });
            var sch = new ToolStripMenuItem("Sc&hedule");
            sch.DropDownItems.AddRange(new ToolStripItem[]
            {
                M("&Edit Patch Schedule...", EditSchedule, Keys.Control | Keys.S),
                M("&Mark as Patched", MarkPatched, Keys.Control | Keys.P),
                new ToolStripSeparator(),
                M("Patch &Repository / Approved Patches...", OpenRepo, Keys.Control | Keys.R),
                M("Copy Patch &Command (selected)", CopyPatchCommand),
            });
            var patch = new ToolStripMenuItem("&Patch");
            patch.DropDownItems.AddRange(new ToolStripItem[]
            {
                M("Run &Now (selected)...", RunNow, Keys.Control | Keys.Shift | Keys.N),
                M("&Run Patch / Schedule (selected)...", RunPatch, Keys.Control | Keys.Shift | Keys.P),
                M("Patch R&uns / Progress", () => { tabsMain.SelectedIndex = 1; LoadRuns(); }, Keys.F9),
                M("&Cancel Selected Run", CancelRun),
                M("Reboot &Windows Now (selected)...", RebootNow),
                M("View Run Re&port (selected run)", ViewRunReport),
                M("&Send Summary Report (finished run)...", EmailRunReport),
                M("Notify App &Owners (finished run)...", NotifyOwners),
            });
            var admin = new ToolStripMenuItem("Ad&min");
            var env = new ToolStripMenuItem("Change En&vironment");
            env.DropDownItems.Add(M("&Production  (" + Db.ProdServer + ")", () => SwitchEnv(Db.ProdServer)));
            env.DropDownItems.Add(M("&Test  (" + Db.TestServer + ")", () => SwitchEnv(Db.TestServer)));
            admin.DropDownItems.AddRange(new ToolStripItem[]
            {
                env,
                new ToolStripSeparator(),
                M("&Create / Upgrade Patch Tables...", CreateSchema),
            });
            var help = new ToolStripMenuItem("&Help");
            help.DropDownItems.Add(M("&About", () => MessageBox.Show(this,
                "Patch Administration " + Application.ProductVersion + "\r\n\r\nAdmin DB: " + Db.Server + " / " + Db.Database,
                "About", MessageBoxButtons.OK, MessageBoxIcon.Information)));
            menu.Items.AddRange(new ToolStripItem[] { file, srv, chk, sch, patch, admin, help });
        }

        void BuildToolbar()
        {
            ToolStripButton B(string text, string tip, Action a)
            {
                var b = new ToolStripButton(text) { ToolTipText = tip, DisplayStyle = ToolStripItemDisplayStyle.Text };
                b.Click += (s, e) => a();
                return b;
            }
            tools.Items.AddRange(new ToolStripItem[]
            {
                B("Add", "Add server", AddServer),
                B("Import", "Import servers from Inventory", ImportServers),
                B("Edit", "View / edit server", EditServer),
                new ToolStripSeparator(),
                B("Verify Connectivity", "Ping / port / SQL login for selected servers (F6)", () => RunChecks(SelectedRows(), false)),
                B("Check AG", "Connectivity + AlwaysOn AG health for selected servers (F7)", () => RunChecks(SelectedRows(), true)),
                B("Check All", "Connectivity + AG for every visible server (F8)", () => RunChecks(VisibleRows(), true)),
                B("Health Check", "SQL health: services, databases, error log, AG sync - read-only (Ctrl+H)", () => RunHealthCheck(SelectedRows())),
                B("Check Reboot","Is a Windows reboot pending on the selected servers? Reads only - nothing is patched or restarted (Ctrl+B)", () => CheckRebootPending(SelectedRows())),
                RebootNowButton(),
                new ToolStripSeparator(),
                B("Schedule", "Edit patch schedule (Ctrl+S)", EditSchedule),
                B("Mark Patched", "Record that the selected servers were patched", MarkPatched),
                B("Patch Repository", "Approved CU per SQL version from " + PatchRepo.Root + " (Ctrl+R)", OpenRepo),
                RunNowButton(),
                B("Run Patch...", "Patch now or schedule at the servers' window (Ctrl+Shift+P)", RunPatch),
                B("Progress", "Patch runs and live progress (F9)", () => { tabsMain.SelectedIndex = 1; LoadRuns(); }),
                new ToolStripSeparator(),
                B("Refresh", "Reload (F5)", RefreshAll),
                new ToolStripSeparator(),
                new ToolStripLabel("Search:"), txtFilter,
                new ToolStripLabel("Env:"), cboEnvFilter,
                new ToolStripLabel("Version:"), cboVersionFilter,
                new ToolStripLabel("App:"), cboAppFilter,
                btnProblems, btnInactive,
            });
            txtFilter.TextChanged += (s, e) => ApplyFilter();
            cboEnvFilter.SelectedIndexChanged += (s, e) => ApplyFilter();
            cboVersionFilter.SelectedIndexChanged += (s, e) => ApplyFilter();
            cboAppFilter.SelectedIndexChanged += (s, e) => ApplyFilter();
            btnProblems.CheckedChanged += (s, e) => ApplyFilter();
            btnInactive.CheckedChanged += (s, e) => ApplyFilter();
        }

        ToolStripButton RebootNowButton()
        {
            var b = new ToolStripButton("Reboot Now")
            {
                ToolTipText = "Restart Windows on the selected servers now - several at once, never two replicas of the same AG together - and wait for each to come back (asks twice for production / AG primaries)",
                DisplayStyle = ToolStripItemDisplayStyle.Text,
                Font = new Font(Font, FontStyle.Bold),
                ForeColor = Color.DarkOrange,
            };
            b.Click += (s, e) => RebootNow();
            return b;
        }

        ToolStripButton RunNowButton()
        {
            var b = new ToolStripButton("Run Now")
            {
                ToolTipText = "Patch the selected servers now - confirm, enter the patch account, watch progress (Ctrl+Shift+N)",
                DisplayStyle = ToolStripItemDisplayStyle.Text,
                Font = new Font(Font, FontStyle.Bold),
                ForeColor = Color.DarkRed,
            };
            b.Click += (s, e) => RunNow();
            return b;
        }

        void BuildBody()
        {
            // --- Servers grid
            Col(dgServers, "ServerName", "Server / Instance", 190);
            Col(dgServers, "Environment", "Environment", 85);
            Col(dgServers, "Connectivity", "Connectivity", 90);
            Col(dgServers, "LastCheckDT", "Last Checked", 110, "MM/dd/yyyy HH:mm");
            Col(dgServers, "AGNames", "Availability Group(s)", 140);
            Col(dgServers, "AGRole", "AG Role", 80);
            Col(dgServers, "AGHealth", "AG Health", 110);
            Col(dgServers, "PatchReadiness", "Patch Readiness", 250);
            Col(dgServers, "ScheduleText", "Schedule", 230);
            Col(dgServers, "LastPatchedDT", "Last Patched", 110, "MM/dd/yyyy HH:mm");
            Col(dgServers, "HealthStatus", "SQL Health", 65);
            Col(dgServers, "HealthDT", "Health Checked", 110, "MM/dd/yyyy HH:mm");
            Col(dgServers, "RebootText", "Reboot Pending", 75);
            Col(dgServers, "SqlRelease", "SQL Version", 75);
            Col(dgServers, "SqlVersion", "Build", 95);
            Col(dgServers, "CurrentCU", "Current CU", 70);
            Col(dgServers, "LatestCU", "Latest CU", 90);
            Col(dgServers, "TargetText", "Approved Patch", 130);
            Col(dgServers, "Compliance", "Compliance", 80);
            Col(dgServers, "PatchFile", "Patch File from Server", 120);
            Col(dgServers, "Application", "Application", 150, fill: true);
            dgServers.CellFormatting += GridColoring;
            dgServers.SelectionChanged += (s, e) => ShowDetail();
            dgServers.CellDoubleClick += (s, e) => { if (e.RowIndex >= 0) EditServer(); };
            dgServers.MultiSelect = true;

            var ctx = new ContextMenuStrip();
            ctx.Items.Add("&Verify Connectivity", null, (s, e) => RunChecks(SelectedRows(), false));
            ctx.Items.Add("Check Connectivity + &AG", null, (s, e) => RunChecks(SelectedRows(), true));
            ctx.Items.Add("Check &Reboot Pending...", null, (s, e) => CheckRebootPending(SelectedRows()));
            ctx.Items.Add("SQL &Health Check", null, (s, e) => RunHealthCheck(SelectedRows()));
            ctx.Items.Add("Reboot Windows &Now...", null, (s, e) => RebootNow());
            ctx.Items.Add(new ToolStripSeparator());
            ctx.Items.Add("Edit &Schedule...", null, (s, e) => EditSchedule());
            ctx.Items.Add("&Mark as Patched", null, (s, e) => MarkPatched());
            ctx.Items.Add("Copy &Patch Command", null, (s, e) => CopyPatchCommand());
            ctx.Items.Add("Run &Now...", null, (s, e) => RunNow());
            ctx.Items.Add("&Run Patch / Schedule...", null, (s, e) => RunPatch());
            ctx.Items.Add(new ToolStripSeparator());
            ctx.Items.Add("&View\\Edit Server...", null, (s, e) => EditServer());
            ctx.Items.Add("&Copy Server Name", null, (s, e) => { var r = SelectedRows().FirstOrDefault(); if (r != null) Clipboard.SetText(Db.Str(r, "ServerName")); });
            ctx.Items.Add("&Delete Server", null, (s, e) => DeleteServer());
            dgServers.ContextMenuStrip = ctx;
            dgServers.CellMouseDown += (s, e) =>
            {
                if (e.Button == MouseButtons.Right && e.RowIndex >= 0 && !dgServers.Rows[e.RowIndex].Selected)
                {
                    dgServers.ClearSelection();
                    dgServers.Rows[e.RowIndex].Selected = true;
                }
            };

            // --- detail tabs (bottom)
            Col(dgAg, "AGName", "Availability Group", 150);
            Col(dgAg, "ReplicaServer", "Replica", 170);
            Col(dgAg, "Role", "Role", 85);
            Col(dgAg, "AvailabilityMode", "Availability Mode", 140);
            Col(dgAg, "FailoverMode", "Failover", 80);
            Col(dgAg, "SyncHealth", "Sync Health", 120);
            Col(dgAg, "ConnectedState", "Connected", 90);
            Col(dgAg, "DbCount", "DBs", 45);
            Col(dgAg, "DbNotSynced", "Not Synced", 75);
            Col(dgAg, "MaxLogSendQueueKB", "Log Send Q (KB)", 105, "N0");
            Col(dgAg, "MaxRedoQueueKB", "Redo Q (KB)", 90, "N0");
            Col(dgAg, "Listener", "Listener", 150);
            Col(dgAg, "CheckDT", "Checked", 110, "MM/dd/yyyy HH:mm", fill: true);
            dgAg.CellFormatting += GridColoring;

            Col(dgLog, "CheckDT", "Check DT", 120, "MM/dd/yyyy HH:mm:ss");
            Col(dgLog, "CheckType", "Type", 110);
            Col(dgLog, "Result", "Result", 60);
            Col(dgLog, "CheckedBy", "By", 120);
            Col(dgLog, "FirstLine", "Detail", 300, fill: true);
            dgLog.CellFormatting += GridColoring;
            dgLog.CellDoubleClick += (s, e) =>
            {
                if (e.RowIndex >= 0 && dgLog.Rows[e.RowIndex].DataBoundItem is DataRowView v)
                    MessageBox.Show(this, Db.Str(v.Row, "Detail"), "Check Detail", MessageBoxButtons.OK, MessageBoxIcon.Information);
            };

            var bottomTabs = new TabControl { Dock = DockStyle.Fill };
            bottomTabs.TabPages.Add(new TabPage("Server Detail") { Controls = { txtDetail } });
            bottomTabs.TabPages.Add(new TabPage("AG Replicas") { Controls = { dgAg } });
            bottomTabs.TabPages.Add(new TabPage("Check History") { Controls = { dgLog } });

            var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterDistance = 470 };
            split.Panel1.Controls.Add(dgServers);
            split.Panel2.Controls.Add(bottomTabs);
            var pgServers = new TabPage("Servers");
            pgServers.Controls.Add(split);

            tabsMain.TabPages.Add(pgServers);

            // --- Patch runs / live progress
            Col(dgRuns, "run_id", "Run", 45);
            Col(dgRuns, "Status", "Status", 75);
            Col(dgRuns, "Progress", "Progress", 160);
            Col(dgRuns, "ScheduledDT", "Scheduled", 120, "ddd MM/dd HH:mm");
            Col(dgRuns, "StartedDT", "Started", 110, "MM/dd HH:mm:ss");
            Col(dgRuns, "EndedDT", "Ended", 110, "MM/dd HH:mm:ss");
            Col(dgRuns, "CreatedBy", "By", 110);
            Col(dgRuns, "BackupMethod", "Backup", 60);
            Col(dgRuns, "AlertMode", "Alert", 50);
            Col(dgRuns, "Servers", "Servers", 300, fill: true);
            Col(dgRunServers, "Seq", "#", 30);
            Col(dgRunServers, "ServerName", "Server", 190);
            Col(dgRunServers, "Status", "Status", 80);
            Col(dgRunServers, "Step", "Current Step", 420, fill: true);
            Col(dgRunServers, "TargetText", "Target", 130);
            Col(dgRunServers, "BuildBefore", "Build Before", 95);
            Col(dgRunServers, "BuildAfter", "Build After", 95);
            Col(dgRunServers, "PreHealth", "Health Before", 55);
            Col(dgRunServers, "BackupStatus", "Pre-patch Backup", 150);
            Col(dgRunServers, "Failover", "AG Failover", 150);
            Col(dgRunServers, "SystemBackup", "System DB Backup", 110);
            Col(dgRunServers, "PostHealth", "Health After", 55);
            Col(dgRunServers, "DbHealth", "Databases After", 150);
            Col(dgRunServers, "IntegrityStatus", "Integrity (CHECKDB)", 150);
            Col(dgRunServers, "Elapsed", "Elapsed", 65);
            Col(dgRunServers, "LastUpdateDT", "Updated", 70, "HH:mm:ss");
            dgRuns.CellFormatting += GridColoring;
            dgRunServers.CellFormatting += GridColoring;
            dgRuns.SelectionChanged += (s, e) => { if (CurrentRunId() != _shownRun) ShowRun(); };

            var runTop = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 32, Padding = new Padding(4, 4, 4, 0) };
            var bRefresh = new Button { Text = "&Refresh", Width = 80 };
            var bCancel = new Button { Text = "&Cancel Run", Width = 90 };
            bRefresh.Click += (s, e) => LoadRuns();
            bCancel.Click += (s, e) => CancelRun();
            var bReport = new Button { Text = "View Re&port", Width = 90 };
            bMail = new Button { Text = "&Send Summary Report...", Width = 150, Enabled = false };
            bOwners = new Button { Text = "Notify App &Owners...", Width = 135, Enabled = false };
            bReport.Click += (s, e) => ViewRunReport();
            bMail.Click += (s, e) => EmailRunReport();
            bOwners.Click += (s, e) => NotifyOwners();
            // only a finished run can be sent
            dgRuns.SelectionChanged += (s, e) => UpdateReportButton();
            dgRuns.DataBindingComplete += (s, e) => UpdateReportButton();
            runTop.Controls.AddRange(new Control[] { bRefresh, bCancel, bReport, bMail, bOwners, chkAutoRefresh,
                new Label { Text = "   Steps: Prechecks > Copying > Installing > Restarting > Verifying > Done. Runs are executed by PatchRunner.ps1 (minimised PowerShell window).", AutoSize = true, Padding = new Padding(0, 6, 0, 0), ForeColor = Color.DimGray } });
            var runSplit2 = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterDistance = 200 };
            runSplit2.Panel1.Controls.Add(dgRunServers);
            runSplit2.Panel2.Controls.Add(txtRunLog);
            var runSplit = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterDistance = 180 };
            runSplit.Panel1.Controls.Add(dgRuns);
            runSplit.Panel2.Controls.Add(runSplit2);
            var pgRuns = new TabPage("Patch Runs / Progress");
            pgRuns.Controls.Add(runSplit);
            pgRuns.Controls.Add(runTop);
            tabsMain.TabPages.Add(pgRuns);
            tabsMain.SelectedIndexChanged += (s, e) => { if (tabsMain.SelectedIndex == 1) LoadRuns(); };
            runTimer.Tick += (s, e) => { if (chkAutoRefresh.Checked && tabsMain.SelectedIndex == 1 && Visible) LoadRuns(); };
            runTimer.Start();
        }

        // ------------------------------------------------------------------ data
        void Startup()
        {
            UpdateStatus();
            try
            {
                if (!Db.PatchSchemaExists())
                {
                    if (MessageBox.Show(this,
                            $"The patch tables (schema 'patch') were not found in {Db.Database} on {Db.Server}.\r\n\r\nCreate them now?\r\n(Runs SQL\\01_CreatePatchSchema.sql - you need CREATE TABLE rights.)",
                            "Patch Administration", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                        CreateSchema(false);
                }
                else if (!Db.PatchSchemaCurrent())
                {
                    if (MessageBox.Show(this,
                            $"The patch tables in {Db.Database} on {Db.Server} need an upgrade for this version\r\n(approved patches + patch-file reachability).\r\n\r\nUpgrade now? Existing data is kept.",
                            "Patch Administration", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                        CreateSchema(false);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"Cannot connect to {Db.Server} / {Db.Database}.\r\n\r\n{ex.Message}", "Connection", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            RefreshAll();
        }

        void RefreshAll()
        {
            if (_busy) return;
            int? keep = SelectedRows().Select(r => (int?)Convert.ToInt32(r["server_id"])).FirstOrDefault();
            try
            {
                Cursor = Cursors.WaitCursor;
                var dt = Db.Query(@"
SELECT  s.*,
        sc.schedule_id, sc.PatchGroup, sc.ScheduleType, sc.OffsetDays, sc.WeekOfMonth, sc.WeekDay, sc.OneTimeDate, sc.StartTime,
        sc.DurationMin, sc.PatchOrder, sc.IsEnabled, sc.Notes AS ScheduleNotes
FROM    patch.Server s
LEFT JOIN patch.Schedule sc ON sc.server_id = s.server_id
ORDER BY s.ServerName");
                dt.Columns.Add("Connectivity", typeof(string));
                dt.Columns.Add("ScheduleText", typeof(string));
                dt.Columns.Add("NextPatch", typeof(DateTime));
                dt.Columns.Add("Problem", typeof(bool));
                dt.Columns.Add("TargetText", typeof(string));
                dt.Columns.Add("Compliance", typeof(string));
                dt.Columns.Add("PatchFile", typeof(string));
                dt.Columns.Add("RebootText", typeof(string));
                dt.Columns.Add("SqlRelease", typeof(string));
                dt.Columns.Add("CurrentCU", typeof(string));
                dt.Columns.Add("LatestCU", typeof(string));
                dt.Columns.Add("OnLatest", typeof(bool));
                _targets = PatchRepo.LoadTargets();
                foreach (DataRow r in dt.Rows) Compute(r, _targets);
                _servers = dt;
                dgServers.DataSource = new BindingSource { DataSource = _servers };

                FillCombo(cboEnvFilter, dt.Rows.Cast<DataRow>().Select(r => Db.Str(r, "Environment")));
                FillCombo(cboVersionFilter, dt.Rows.Cast<DataRow>().Select(r => Db.Str(r, "SqlRelease")));
                FillCombo(cboAppFilter, dt.Rows.Cast<DataRow>().Select(r => Db.Str(r, "Application").Trim()));
                ApplyFilter();
                if (keep.HasValue) SelectServer(keep.Value, false);
            }
            catch (Exception ex)
            {
                lblCount.Text = "Error loading servers: " + ex.Message;
            }
            finally { Cursor = Cursors.Default; UpdateStatus(); }
        }

        static void FillCombo(ToolStripComboBox cbo, IEnumerable<string> values)
        {
            var cur = cbo.Text;
            cbo.Items.Clear();
            cbo.Items.Add("(All)");
            foreach (var v in values.Where(v => v != "").Distinct().OrderBy(v => v)) cbo.Items.Add(v);
            cbo.SelectedItem = cbo.Items.Contains(cur) ? cur : "(All)";
        }

        /// <summary>Current CU (from the last check) and the newest CU Microsoft has released for that version.</summary>
        static void SetCu(DataRow r)
        {
            var cu = Db.Str(r, "UpdateLevel");
            var pl = Db.Str(r, "ProductLevel");
            r["CurrentCU"] = cu != "" ? cu : pl;                      // RTM / SP when no CU installed
            var b = PatchRepo.ParseBuild(Db.Str(r, "SqlVersion"));
            if (b == null || !_latestCu.TryGetValue(b.Major, out var latest)) { r["LatestCU"] = ""; r["OnLatest"] = DBNull.Value; return; }
            bool on = b.Build >= latest.Build;
            r["LatestCU"] = on ? latest.Label + " - up to date" : latest.Label + (latest.ReleaseDate.HasValue ? " (" + latest.ReleaseDate.Value.ToString("MM/dd/yy") + ")" : "");
            r["OnLatest"] = on;
        }

        void LoadLatestCu()
        {
            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    var rel = UpdateIndex.Load(false, out _);
                    return rel.Where(x => x.Type == "CU" && !x.Retired).GroupBy(x => x.Major).ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.Build).First());
                }
                catch { return null; }
            }).ContinueWith(t =>
            {
                if (t.Result == null || t.Result.Count == 0 || IsDisposed) return;
                try
                {
                    BeginInvoke((Action)(() =>
                    {
                        _latestCu = t.Result;
                        if (_servers == null) return;
                        foreach (DataRow r in _servers.Rows) SetCu(r);
                        dgServers.Invalidate();
                    }));
                }
                catch { }
            });
        }

        static void Compute(DataRow r, Dictionary<int, PatchTarget> targets)
        {
            var comp = PatchRepo.Compliance(Db.Str(r, "SqlVersion"), targets, out var tgt);
            r["Compliance"] = Db.Str(r, "SqlVersion") == "" ? "" : comp;
            r["TargetText"] = PatchRepo.TargetText(tgt);
            var pfok = Db.Get<bool?>(r, "PatchFileOK");
            var pfmsg = Db.Str(r, "PatchFileCheck");
            int colon = pfmsg.IndexOf(':');
            r["PatchFile"] = pfok == true ? "OK"
                           : pfok == false ? (colon > 0 && colon < 20 ? pfmsg.Substring(0, colon) : "NOT REACHABLE")
                           : tgt == null ? "" : "Not checked";
            var rp = Db.Get<bool?>(r, "RebootPending");
            r["RebootText"] = rp == true ? "PENDING" : rp == false ? "No" : "";

            string conn;
            if (r["LastCheckDT"] == DBNull.Value) conn = "Not checked";
            else if (Db.Get<bool?>(r, "SqlOK") == true) conn = "OK";
            else if (Db.Get<bool?>(r, "DnsOK") == false) conn = "DNS FAIL";
            else if (Db.Get<bool?>(r, "PingOK") == false && Db.Get<bool?>(r, "PortOK") != true) conn = "UNREACHABLE";
            else if (Db.Get<bool?>(r, "PortOK") == false) conn = "PORT CLOSED";
            else conn = "SQL FAIL";
            r["Connectivity"] = conn;

            var s = ScheduleInfo.FromRow(r);
            r["ScheduleText"] = s == null ? "(no schedule)" : ScheduleCalc.Describe(s);
            var maj = PatchRepo.ParseBuild(Db.Str(r, "SqlVersion"))?.Major;
            r["SqlRelease"] = maj.HasValue ? PatchRepo.MajorName(maj.Value) : "";
            SetCu(r);
            var next = ScheduleCalc.NextOne(s, DateTime.Now);       // not shown; Run Patch "at each server's next window" uses it
            r["NextPatch"] = next.HasValue ? (object)next.Value : DBNull.Value;


            var health = Db.Str(r, "AGHealth");
            r["Problem"] = (conn != "OK" && conn != "Not checked") || (health != "" && health != "HEALTHY")
                           || comp == "Behind" || (pfok == false && !pfmsg.StartsWith("NO ACCESS"));
        }

        void ApplyFilter()
        {
            if (_servers == null) return;
            var parts = new List<string>();
            var f = txtFilter.Text.Trim().Replace("'", "''").Replace("[", "[[]").Replace("%", "[%]").Replace("*", "[*]");
            if (f != "")
                parts.Add($"(ServerName LIKE '%{f}%' OR HostName LIKE '%{f}%' OR Application LIKE '%{f}%' OR AGNames LIKE '%{f}%' OR Environment LIKE '%{f}%' OR Notes LIKE '%{f}%')");
            if (cboEnvFilter.SelectedIndex > 0) parts.Add($"Environment = '{cboEnvFilter.Text.Replace("'", "''")}'");
            if (cboVersionFilter.SelectedIndex > 0) parts.Add($"SqlRelease = '{cboVersionFilter.Text.Replace("'", "''")}'");
            if (cboAppFilter.SelectedIndex > 0) parts.Add($"TRIM(Application) = '{cboAppFilter.Text.Replace("'", "''")}'");
            if (btnProblems.Checked) parts.Add("Problem = true");
            if (!btnInactive.Checked) parts.Add("Inactive = false");
            _servers.DefaultView.RowFilter = string.Join(" AND ", parts);
            UpdateStatus();
        }

        static HashSet<string> Split(string s) =>
            new HashSet<string>((s ?? "").Split(',').Select(x => x.Trim()).Where(x => x != ""), StringComparer.OrdinalIgnoreCase);

        void ShowDetail()
        {
            var r = SelectedRows().FirstOrDefault();
            if (r == null) { txtDetail.Text = ""; dgAg.DataSource = null; dgLog.DataSource = null; return; }
            int id = Convert.ToInt32(r["server_id"]);
            var sb = new StringBuilder();
            void L(string k, object v) => sb.AppendLine($"{k,-18}: {v}");
            L("Server / Instance", r["ServerName"]);
            L("Host", r["HostName"]);
            L("Environment", r["Environment"]);
            L("Application", r["Application"]);
            L("Inventory ID", r["instance_id"]);
            L("Inactive", Db.Get(r, "Inactive", false) ? "Yes" : "No");
            sb.AppendLine();
            L("Connectivity", r["Connectivity"]);
            L("Last Checked", r["LastCheckDT"] == DBNull.Value ? "" : ((DateTime)r["LastCheckDT"]).ToString("MM/dd/yyyy HH:mm"));
            L("SQL Server", r["SqlServerName"]);
            L("Version", $"{r["SqlVersion"]} {r["ProductLevel"]} {r["UpdateLevel"]}");
            L("Latest CU", r["LatestCU"]);
            L("Edition", r["Edition"]);
            L("SQL Started", r["SqlStartDT"] == DBNull.Value ? "" : ((DateTime)r["SqlStartDT"]).ToString("MM/dd/yyyy HH:mm"));
            L("HADR / FCI", $"{(Db.Get<bool?>(r, "IsHadrEnabled") == true ? "HADR enabled" : "HADR off")} / {(Db.Get<bool?>(r, "IsClustered") == true ? "Clustered" : "Not clustered")}");
            L("AG(s)", r["AGNames"]);
            L("AG Role / Health", $"{r["AGRole"]} / {r["AGHealth"]}");
            L("Patch Readiness", r["PatchReadiness"]);
            L("Approved Patch", r["TargetText"]);
            L("Compliance", r["Compliance"]);
            L("Patch File", Db.Str(r, "PatchFileCheck"));
            var maj = PatchRepo.ParseBuild(Db.Str(r, "SqlVersion"))?.Major ?? 0;
            if (_targets.TryGetValue(maj, out var tg)) L("Patch Command", PatchRepo.Command(tg.TargetFile));
            sb.AppendLine();

            L("Schedule", r["ScheduleText"]);

            L("Last Patched", r["LastPatchedDT"] == DBNull.Value ? "" : ((DateTime)r["LastPatchedDT"]).ToString("MM/dd/yyyy HH:mm") + "  by " + r["LastPatchedBy"]);
            if (Db.Str(r, "HealthStatus") != "")
                L("SQL Health", Db.Str(r, "HealthStatus") + "  (" + ((DateTime)r["HealthDT"]).ToString("MM/dd/yyyy HH:mm") + ")  " + Db.Str(r, "HealthSummary"));
            if (Db.Str(r, "RebootText") != "")
                L("Reboot Pending", Db.Str(r, "RebootText") + (Db.Str(r, "RebootPendingReason") != "" ? " - " + Db.Str(r, "RebootPendingReason") : "") +
                    (r.Table.Columns.Contains("RebootCheckDT") && r["RebootCheckDT"] != DBNull.Value ? "  (as of " + ((DateTime)r["RebootCheckDT"]).ToString("MM/dd/yyyy HH:mm") + ")" : ""));
            if (Db.Str(r, "ScheduleNotes") != "") L("Schedule Notes", r["ScheduleNotes"]);
            if (Db.Str(r, "Notes") != "") { sb.AppendLine(); sb.AppendLine("Notes:"); sb.AppendLine(Db.Str(r, "Notes")); }
            if (Db.Str(r, "CheckMessage") != "") { sb.AppendLine(); sb.AppendLine("Last check output:"); sb.AppendLine(Db.Str(r, "CheckMessage")); }
            txtDetail.Text = sb.ToString().Replace("\r\n", "\n").Replace("\n", "\r\n");

            try
            {
                dgAg.DataSource = Db.Query("SELECT * FROM patch.AGReplicaStatus WHERE server_id = @id ORDER BY AGName, CASE Role WHEN 'PRIMARY' THEN 0 ELSE 1 END, ReplicaServer", Db.P("@id", id));
                dgLog.DataSource = Db.Query(@"SELECT TOP (200) CheckDT, CheckType, CASE WHEN Success = 1 THEN 'OK' ELSE 'FAIL' END AS Result, CheckedBy,
                                                   LEFT(REPLACE(REPLACE(Detail, CHAR(13), ' '), CHAR(10), ' | '), 400) AS FirstLine, Detail
                                              FROM patch.CheckLog WHERE server_id = @id ORDER BY CheckDT DESC", Db.P("@id", id));
            }
            catch { }
        }

        // ------------------------------------------------------------------ checks
        async void RunChecks(List<DataRow> rows, bool includeAg)
        {
            if (_busy || rows.Count == 0) return;
            _busy = true;
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            var work = rows.Select(r => new { Id = Convert.ToInt32(r["server_id"]), Name = Db.Str(r, "ServerName") }).ToList();
            progress.Maximum = work.Count; progress.Value = 0; progress.Visible = true;
            int done = 0, failed = 0;
            lblBusy.Text = $"{(includeAg ? "Checking connectivity + AG" : "Verifying connectivity")}: 0 / {work.Count}  (Esc to stop)";

            var targets = PatchRepo.LoadTargets();
            var gate = new SemaphoreSlim(Math.Max(1, Db.SettingInt("CheckParallelism", 8)));
            var tasks = work.Select(async w =>
            {
                await gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (token.IsCancellationRequested) return;
                    var res = await Checks.RunAsync(w.Id, w.Name, includeAg, targets).ConfigureAwait(false);
                    try { Checks.Save(res); } catch (Exception ex) { res.Log.AppendLine("SAVE FAILED: " + ex.Message); }
                    if (!res.Connected) Interlocked.Increment(ref failed);
                }
                finally
                {
                    gate.Release();
                    int n = Interlocked.Increment(ref done);
                    BeginInvoke((Action)(() =>
                    {
                        progress.Value = Math.Min(n, progress.Maximum);
                        lblBusy.Text = $"{(includeAg ? "Checking connectivity + AG" : "Verifying connectivity")}: {n} / {work.Count}  (Esc to stop)";
                    }));
                }
            }).ToList();

            try { await Task.WhenAll(tasks); }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "Check Error", MessageBoxButtons.OK, MessageBoxIcon.Error); }

            progress.Visible = false;
            lblBusy.Text = token.IsCancellationRequested
                ? $"Checks stopped after {done} of {work.Count}."
                : $"Checked {work.Count} server(s) at {DateTime.Now:HH:mm}: {work.Count - failed} reachable, {failed} failed.";
            _busy = false;
            RefreshAll();
        }

        /// <summary>SQL health check (services, databases, error log, AG) on the selected servers - read-only.</summary>
        async void RunHealthCheck(List<DataRow> rows)
        {
            if (_busy || rows.Count == 0) return;
            _busy = true;
            var work = rows.Select(r => new { Id = Convert.ToInt32(r["server_id"]), Name = Db.Str(r, "ServerName") }).ToList();
            progress.Maximum = work.Count; progress.Value = 0; progress.Visible = true;
            int done = 0;
            lblBusy.Text = $"SQL health check: 0 / {work.Count}";
            var results = new List<HealthCheck.Result>();
            var gate = new SemaphoreSlim(Math.Max(1, Db.SettingInt("CheckParallelism", 8)));
            var tasks = work.Select(async w =>
            {
                await gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    var res = await HealthCheck.RunAsync(w.Id, w.Name).ConfigureAwait(false);
                    try { HealthCheck.Save(res); } catch (Exception ex) { res.Summary += " (SAVE FAILED: " + ex.Message + ")"; }
                    lock (results) results.Add(res);
                }
                finally
                {
                    gate.Release();
                    int n = Interlocked.Increment(ref done);
                    BeginInvoke((Action)(() => { progress.Value = Math.Min(n, progress.Maximum); lblBusy.Text = $"SQL health check: {n} / {work.Count}"; }));
                }
            }).ToList();
            try { await Task.WhenAll(tasks); }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "Health Check", MessageBoxButtons.OK, MessageBoxIcon.Error); }
            progress.Visible = false;
            _busy = false;
            int fail = results.Count(x => x.Status == "FAIL"), warn = results.Count(x => x.Status == "WARN");
            lblBusy.Text = $"Health check {DateTime.Now:HH:mm}: {results.Count - fail - warn} OK, {warn} WARN, {fail} FAIL.";
            RefreshAll();
            HealthCheck.Show(this, results);
        }

        /// <summary>Checks for a pending Windows reboot on the selected servers - nothing is patched or restarted.</summary>
        bool _rebooting;

        /// <summary>
        /// Reboot Now: restarts Windows on the selected servers' hosts, one at a time, waiting for each to come back.
        /// Refuses servers in an active patch run; warns about AG primaries, other instances on the same host and production.
        /// </summary>
        async void RebootNow()
        {
            var rows = SelectedRows();
            if (rows.Count == 0) return;
            if (_rebooting) { MessageBox.Show(this, "A reboot is already in progress - see the status bar.", "Reboot Now", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }

            // one entry per Windows host
            var hosts = rows.GroupBy(r => RebootCheck.HostOf(r), StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
            var hostNames = new HashSet<string>(hosts.Select(RebootCheck.HostOf), StringComparer.OrdinalIgnoreCase);
            var allOnHosts = _servers.Rows.Cast<DataRow>().Where(r => hostNames.Contains(RebootCheck.HostOf(r))).ToList();

            // never the server that hosts the Admin DB (the reboot tracking and the whole app depend on it)
            var adminHosts = hosts.Where(h => Db.IsAdminHost(RebootCheck.HostOf(h))).Select(RebootCheck.HostOf).ToList();
            if (adminHosts.Count > 0)
            {
                MessageBox.Show(this, $"Not restarted - {string.Join(", ", adminHosts)} hosts the Admin DB this app runs on ({Db.Server}).\r\n\r\n" +
                    "Restarting it takes the app, the Inventory and the DBA jobs down. Restart it by hand, out of hours.", "Reboot Now", MessageBoxButtons.OK, MessageBoxIcon.Stop);
                return;
            }

            // never in the middle of a patch run
            try
            {
                var ids = string.Join(",", allOnHosts.Select(r => Convert.ToInt32(r["server_id"])));
                var busy = Db.Query($@"SELECT rs.ServerName, r.run_id, r.Status FROM patch.PatchRunServer rs JOIN patch.PatchRun r ON r.run_id = rs.run_id
                                       WHERE rs.server_id IN ({ids}) AND r.Status IN ('Running','Scheduled','Queued')
                                         AND rs.Status NOT IN ('Done','Skipped','Failed','Cancelled')");
                if (busy.Rows.Count > 0)
                {
                    MessageBox.Show(this, "Not restarted - these servers are in a patch run that has not finished:\r\n\r\n" +
                        string.Join("\r\n", busy.Rows.Cast<DataRow>().Select(b => $"  {Db.Str(b, "ServerName")}  (run {b["run_id"]}, {Db.Str(b, "Status")})")) +
                        "\r\n\r\nWait for the run to finish or cancel it first.", "Reboot Now", MessageBoxButtons.OK, MessageBoxIcon.Stop);
                    return;
                }
            }
            catch (Exception ex) { MessageBox.Show(this, "Could not check for active patch runs: " + ex.Message, "Reboot Now", MessageBoxButtons.OK, MessageBoxIcon.Error); return; }

            var sb = new StringBuilder();
            sb.AppendLine($"RESTART WINDOWS on {hosts.Count} server(s) now?");
            int par = Math.Max(1, Db.SettingInt("RebootParallelism", 4));
            sb.AppendLine($"Up to {par} restart at the same time; servers that share an AG are never down together.");
            sb.AppendLine();
            foreach (var h in hosts)
            {
                var name = RebootCheck.HostOf(h);
                var inst = allOnHosts.Where(r => RebootCheck.HostOf(r).Equals(name, StringComparison.OrdinalIgnoreCase)).Select(r => Db.Str(r, "ServerName")).ToList();
                var pend = allOnHosts.Any(r => RebootCheck.HostOf(r).Equals(name, StringComparison.OrdinalIgnoreCase) && Db.Str(r, "RebootText") == "PENDING");
                sb.AppendLine($"  {name}  [{Db.Str(h, "Environment")}]{(pend ? "  reboot pending" : "")}");
                if (inst.Count > 1) sb.AppendLine($"      every instance on it goes down: {string.Join(", ", inst)}");
            }
            var primaries = allOnHosts.Where(r => Db.Str(r, "AGRole").Contains("PRIMARY")).ToList();
            if (primaries.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("WARNING - AG PRIMARY replica(s): the AG fails over or its databases are unavailable while the server restarts:");
                foreach (var p in primaries) sb.AppendLine($"  {Db.Str(p, "ServerName")}  ({Db.Str(p, "AGNames")})");
                sb.AppendLine("Fail the AG over to the other replica first if applications are using it.");
            }
            var prod = hosts.Where(h => { var e = Db.Str(h, "Environment"); return e.IndexOf("prod", StringComparison.OrdinalIgnoreCase) >= 0 && !e.StartsWith("Non", StringComparison.OrdinalIgnoreCase); }).ToList();
            if (prod.Count > 0) { sb.AppendLine(); sb.AppendLine($"WARNING - {prod.Count} PRODUCTION server(s)."); }
            sb.AppendLine();
            sb.AppendLine("Applications connected to these servers will be disconnected.");
            if (MessageBox.Show(this, sb.ToString(), "Reboot Now", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            if ((primaries.Count > 0 || prod.Count > 0) &&
                MessageBox.Show(this, (prod.Count > 0 ? "Production servers: " + string.Join(", ", prod.Select(RebootCheck.HostOf)) + "\r\n" : "") +
                                      (primaries.Count > 0 ? "AG primaries: " + string.Join(", ", primaries.Select(p => Db.Str(p, "ServerName"))) + "\r\n" : "") +
                                      "\r\nAre you sure? This restarts them NOW.", "Reboot Now - confirm again",
                                MessageBoxButtons.YesNo, MessageBoxIcon.Stop, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;

            if (!frmCredential.Ask(this, $"restarting {hosts.Count} server(s) (needs local admin + WinRM)", RebootCheck.RebootCredFile) &&
                MessageBox.Show(this, $"No patch account entered. Restart as {Db.CurrentUser}? It needs local admin + WinRM on the servers.",
                                "Reboot Now", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

            _rebooting = true;
            lblBusy.Text = "Reboot Now: starting...";
            List<RebootCheck.Result> res = null;
            try
            {
                // AGs of every instance on each host: hosts sharing an AG are never restarted together
                var agsByHost = hosts.ToDictionary(h => RebootCheck.HostOf(h), h => new HashSet<string>(
                    allOnHosts.Where(r => RebootCheck.HostOf(r).Equals(RebootCheck.HostOf(h), StringComparison.OrdinalIgnoreCase))
                              .SelectMany(r => Db.Str(r, "AGNames").Split(',')).Select(a => a.Trim()).Where(a => a != ""),
                    StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
                res = await RebootCheck.RebootAsync(hosts, h => agsByHost[RebootCheck.HostOf(h)], par, RebootCheck.RebootCredFile,
                    msg => { try { BeginInvoke((Action)(() => lblBusy.Text = "Reboot Now: " + msg)); } catch { } });
            }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "Reboot Now", MessageBoxButtons.OK, MessageBoxIcon.Error); }
            finally { _rebooting = false; }
            if (res == null) return;
            int ok = res.Count(r => r.Status == "OK");
            lblBusy.Text = $"Reboot Now {DateTime.Now:HH:mm}: {ok} of {res.Count} restarted.";
            RefreshAll();
            MessageBox.Show(this, string.Join("\r\n\r\n", res.Select(r => $"{(r.Status == "OK" ? "OK   " : "FAIL ")} {r.Server}\r\n      {r.Detail}")),
                $"Reboot Now - {ok} of {res.Count} restarted", MessageBoxButtons.OK, ok == res.Count ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
        }

        async void CheckRebootPending(List<DataRow> rows)
        {
            if (_busy || rows.Count == 0) return;
            if (!frmCredential.Ask(this, $"checking for a pending reboot on {rows.Count} server(s) (remote registry read over WinRM, nothing is changed)", RebootCheck.CredFile)) return;
            _busy = true;
            progress.Style = ProgressBarStyle.Marquee; progress.Visible = true;
            lblBusy.Text = $"Checking pending reboot on {rows.Count} server(s)...";
            Cursor = Cursors.AppStarting;
            List<RebootCheck.Result> res = null;
            try { res = await RebootCheck.RunAsync(rows, RebootCheck.CredFile); }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "Check Reboot Pending", MessageBoxButtons.OK, MessageBoxIcon.Error); }
            finally
            {
                progress.Visible = false; progress.Style = ProgressBarStyle.Blocks;
                Cursor = Cursors.Default;
                _busy = false;
            }
            if (res == null) return;
            int pend = res.Count(x => x.Status == "PENDING"), err = res.Count(x => x.Status == "ERROR");
            lblBusy.Text = $"Reboot check {DateTime.Now:HH:mm}: {pend} pending, {res.Count - pend - err} clear, {err} failed.";
            RefreshAll();
            var sb = new System.Text.StringBuilder();
            foreach (var x in res.OrderBy(x => x.Status == "PENDING" ? 0 : x.Status == "ERROR" ? 1 : 2).ThenBy(x => x.Server))
                sb.AppendLine($"{(x.Status == "NO" ? "OK     " : x.Status.PadRight(8))} {x.Server}\r\n           {x.Detail}");
            MessageBox.Show(this, sb.ToString(), $"Reboot Pending - {pend} of {res.Count} server(s)", MessageBoxButtons.OK,
                pend > 0 || err > 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
        }

        // ------------------------------------------------------------------ actions
        List<DataRow> SelectedRows() =>
            dgServers.SelectedRows.Cast<DataGridViewRow>()
                .Select(g => (g.DataBoundItem as DataRowView)?.Row).Where(r => r != null).ToList();

        List<DataRow> VisibleRows() =>
            _servers == null ? new List<DataRow>() : _servers.DefaultView.Cast<DataRowView>().Select(v => v.Row).ToList();

        void SelectServer(int id, bool switchTab = true)
        {
            if (switchTab) tabsMain.SelectedIndex = 0;
            foreach (DataGridViewRow g in dgServers.Rows)
            {
                if (g.DataBoundItem is DataRowView v && Convert.ToInt32(v["server_id"]) == id)
                {
                    dgServers.ClearSelection();
                    g.Selected = true;
                    dgServers.CurrentCell = g.Cells[0];
                    return;
                }
            }
        }

        void AddServer()
        {
            using (var f = new frmServer(null)) if (f.ShowDialog(this) == DialogResult.OK) RefreshAll();
        }

        void ImportServers()
        {
            using (var f = new frmImport()) { f.ShowDialog(this); if (f.Imported > 0) RefreshAll(); }
        }

        void EditServer()
        {
            var r = SelectedRows().FirstOrDefault();
            if (r == null) return;
            using (var f = new frmServer(Convert.ToInt32(r["server_id"]))) if (f.ShowDialog(this) == DialogResult.OK) RefreshAll();
        }

        void DeleteServer()
        {
            var rows = SelectedRows();
            if (rows.Count == 0) return;
            var names = string.Join(", ", rows.Take(5).Select(r => Db.Str(r, "ServerName"))) + (rows.Count > 5 ? $" ... (+{rows.Count - 5})" : "");
            if (MessageBox.Show(this, $"Are you sure you want to delete {names} from patching?\r\n\r\nIts schedule, AG snapshot and check history are deleted too.",
                    "Delete Server?", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            try
            {
                foreach (var r in rows) Db.Exec("DELETE patch.Server WHERE server_id = @id", Db.P("@id", r["server_id"]));
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Error Deleting Server!\r\n\r\n" + ex.Message, "Delete", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            RefreshAll();
        }

        void EditSchedule()
        {
            var rows = SelectedRows();
            if (rows.Count == 0) return;
            var title = rows.Count == 1 ? Db.Str(rows[0], "ServerName") : $"{rows.Count} servers";
            using (var f = new frmSchedule(rows.Select(r => Convert.ToInt32(r["server_id"])), title))
                if (f.ShowDialog(this) == DialogResult.OK) RefreshAll();
        }

        void MarkPatched()
        {
            var rows = SelectedRows();
            if (rows.Count == 0) return;
            if (MessageBox.Show(this, $"Record {rows.Count} server(s) as patched now?\r\n\r\nTip: run 'Check AG' afterwards to capture the new version / CU.",
                    "Mark as Patched", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            try
            {
                foreach (var r in rows)
                {
                    Db.Exec(@"UPDATE patch.Server   SET LastPatchedDT = SYSDATETIME(), LastPatchedBy = @user WHERE server_id = @id;
                              UPDATE patch.Schedule SET LastPatchedDT = SYSDATETIME(), LastPatchedBy = @user WHERE server_id = @id;
                              INSERT patch.CheckLog (server_id, CheckType, Success, Detail) VALUES (@id, 'Patched', 1, @d);",
                        Db.P("@id", r["server_id"]), Db.P("@user", Db.CurrentUser),
                        Db.P("@d", $"Marked as patched by {Db.CurrentUser}. Version before: {Db.Str(r, "SqlVersion")} {Db.Str(r, "UpdateLevel")}"));
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "Mark as Patched", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            RefreshAll();
        }

        // ------------------------------------------------------------------ patch runs
        void RunPatch() => RunPatch(false);

        /// <summary>Run Now: confirm pop-up (servers, target, readiness) -> patch account pop-up -> start immediately.</summary>
        void RunNow() => RunPatch(true);

        void RunPatch(bool runNow)
        {
            var rows = SelectedRows();
            if (rows.Count == 0) { MessageBox.Show(this, "Select the server(s) to patch first.", "Run Patch"); return; }
            if (_targets.Count == 0)
            {
                MessageBox.Show(this, "No approved patches yet. Open Schedule > Patch Repository (Ctrl+R) and set an approved target per SQL version.", "Run Patch", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            using (var f = new frmRunPatch(rows, _targets, runNow, _servers))
            {
                if (f.ShowDialog(this) != DialogResult.OK) return;
                tabsMain.SelectedIndex = 1;
                LoadRuns(f.CreatedRuns.LastOrDefault());
            }
        }

        int CurrentRunId() => dgRuns.CurrentRow?.DataBoundItem is DataRowView v ? Convert.ToInt32(v["run_id"]) : -1;

        Button bMail, bOwners;

        /// <summary>The run selected on the Patch Runs tab; when none, opens that tab and says so (menu items are used from any tab).</summary>
        int PickedRun(string what)
        {
            int id = CurrentRunId();
            if (id >= 0) return id;
            tabsMain.SelectedIndex = 1;
            LoadRuns();
            MessageBox.Show(this, $"Select a patch run in the Patch Runs list first, then use {what} again.", what, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return -1;
        }

        void NotifyOwners()
        {
            int id = PickedRun("Notify App Owners");
            if (id < 0) return;
            if (!RunFinished(CurrentRunStatus()))
            {
                MessageBox.Show(this, $"Run {id} is {CurrentRunStatus()}. App owners can be notified once it has finished.", "Notify App Owners", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            try { using (var f = new frmNotifyOwners(id)) f.ShowDialog(this); }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "Notify App Owners", MessageBoxButtons.OK, MessageBoxIcon.Error); }
        }
        string CurrentRunStatus() => dgRuns.CurrentRow?.DataBoundItem is DataRowView v ? Convert.ToString(v["Status"]) : "";
        static bool RunFinished(string status) => status == "Done" || status == "Failed" || status == "Cancelled";

        void UpdateReportButton()
        {
            if (bMail == null) return;
            var st = CurrentRunStatus();
            bMail.Enabled = RunFinished(st);
            if (bOwners != null) bOwners.Enabled = RunFinished(st);
            _tip.SetToolTip(bMail, bMail.Enabled ? "Mail the HTML summary of this run" : "Available when the run has finished (now: " + (st == "" ? "no run selected" : st) + ")");
        }
        readonly ToolTip _tip = new ToolTip();

        void LoadRuns(int selectRun = -1)
        {
            try
            {
                int keep = selectRun > 0 ? selectRun : CurrentRunId();
                var dt = Db.Query(@"
SELECT TOP (100) r.run_id, r.Status, r.ScheduledDT, r.StartedDT, r.EndedDT, r.CreatedBy, r.BackupMethod, r.AlertMode,
       CAST(SUM(CASE WHEN s.Status IN ('Done','Skipped','Failed','Cancelled') THEN 1 ELSE 0 END) AS varchar(10)) + ' / ' + CAST(COUNT(s.run_server_id) AS varchar(10)) + ' finished'
         + CASE WHEN SUM(CASE WHEN s.Status = 'Failed' THEN 1 ELSE 0 END) > 0 THEN ', ' + CAST(SUM(CASE WHEN s.Status = 'Failed' THEN 1 ELSE 0 END) AS varchar(10)) + ' failed' ELSE '' END AS Progress,
       STUFF((SELECT ', ' + x.ServerName FROM patch.PatchRunServer x WHERE x.run_id = r.run_id ORDER BY x.Seq FOR XML PATH('')), 1, 2, '') AS Servers
FROM patch.PatchRun r LEFT JOIN patch.PatchRunServer s ON s.run_id = r.run_id
GROUP BY r.run_id, r.Status, r.ScheduledDT, r.StartedDT, r.EndedDT, r.CreatedBy, r.BackupMethod, r.AlertMode
ORDER BY r.run_id DESC");
                dgRuns.DataSource = dt;
                foreach (DataGridViewRow g in dgRuns.Rows)
                    if (g.DataBoundItem is DataRowView v && Convert.ToInt32(v["run_id"]) == keep) { dgRuns.CurrentCell = g.Cells[0]; break; }
                int running = dt.Rows.Cast<DataRow>().Count(r => Db.Str(r, "Status") == "Running");
                tabsMain.TabPages[1].Text = running > 0 ? $"Patch Runs / Progress ({running} running)" : "Patch Runs / Progress";
                ShowRun(true);
            }
            catch (Exception ex) { txtRunLog.Text = "Error loading patch runs: " + ex.Message; }
        }

        void ShowRun(bool force = false)
        {
            int id = CurrentRunId();
            if (id < 0) { dgRunServers.DataSource = null; txtRunLog.Text = ""; _shownRun = -1; return; }
            if (!force && id == _shownRun) return;
            _shownRun = id;
            try
            {
                var keepServer = dgRunServers.CurrentRow?.Index ?? 0;
                var srv = Db.Query(@"
SELECT Seq, ServerName, Status, Step, ISNULL(TargetLabel, TargetKB) + ' (' + TargetBuild + ')' AS TargetText, BuildBefore, BuildAfter, LastUpdateDT,
       PreHealth, BackupStatus, PostHealth, SystemBackup, IntegrityStatus, Failover, DbHealth,
       CASE WHEN StartedDT IS NULL THEN '' ELSE CONVERT(varchar(8), DATEADD(SECOND, DATEDIFF(SECOND, StartedDT, ISNULL(EndedDT, SYSDATETIME())), 0), 108) END AS Elapsed
FROM patch.PatchRunServer WHERE run_id = @r ORDER BY Seq", Db.P("@r", id));
                dgRunServers.DataSource = srv;
                if (keepServer < dgRunServers.Rows.Count && keepServer >= 0) dgRunServers.CurrentCell = dgRunServers.Rows[keepServer].Cells[0];

                var log = Db.Query(@"SELECT l.LogDT, l.Level, ISNULL(s.ServerName, '(run)') AS ServerName, l.Message
                                     FROM patch.PatchRunLog l LEFT JOIN patch.PatchRunServer s ON s.run_server_id = l.run_server_id
                                     WHERE l.run_id = @r ORDER BY l.log_id", Db.P("@r", id));
                var sb = new StringBuilder();
                foreach (DataRow r in log.Rows)
                    sb.AppendLine($"{(DateTime)r["LogDT"]:MM/dd HH:mm:ss}  {Db.Str(r, "Level"),-5}  {Db.Str(r, "ServerName"),-28}  {Db.Str(r, "Message").Replace("\n", "\r\n" + new string(' ', 52))}");
                var text = sb.ToString();
                if (txtRunLog.Text != text)
                {
                    txtRunLog.Text = text;
                    txtRunLog.SelectionStart = txtRunLog.TextLength;
                    txtRunLog.ScrollToCaret();
                }
            }
            catch (Exception ex) { txtRunLog.Text = "Error loading run " + id + ": " + ex.Message; }
        }

        void CancelRun()
        {
            int id = CurrentRunId();
            if (id < 0) return;
            if (MessageBox.Show(this, $"Cancel patch run {id}?\r\n\r\nServers not started yet are skipped and a scheduled task is removed.\r\nA server that is already installing will finish its install.",
                    "Cancel Run", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            try { PatchRuns.Cancel(id); }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "Cancel Run", MessageBoxButtons.OK, MessageBoxIcon.Error); }
            LoadRuns();
        }

        /// <summary>HTML summary of the selected run (same report the runner mails at the end) opened in the browser.</summary>
        void ViewRunReport()
        {
            int id = PickedRun("View Run Report");
            if (id < 0) return;
            var file = Path.Combine(Path.GetTempPath(), $"PatchRun_{id}_Report.html");
            Cursor = Cursors.WaitCursor;
            try { PatchRuns.Report(id, file); System.Diagnostics.Process.Start(file); }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "Run Report", MessageBoxButtons.OK, MessageBoxIcon.Error); }
            finally { Cursor = Cursors.Default; }
        }

        void EmailRunReport()
        {
            int id = PickedRun("Send Summary Report");
            if (id < 0) return;
            if (!RunFinished(CurrentRunStatus()))
            {
                MessageBox.Show(this, $"Run {id} is {CurrentRunStatus()}. The summary report can be sent once it has finished.", "Send Summary Report", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            string to;
            using (var f = new Form { Text = $"Send Summary Report - run {id}", FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterParent,
                                      MinimizeBox = false, MaximizeBox = false, ClientSize = new Size(460, 110) })
            {
                var lbl = new Label { Text = "Send the HTML summary of this run to (separate addresses with ;):", AutoSize = true, Location = new Point(10, 12) };
                var txt = new TextBox { Text = PatchRuns.ReportMailTo, Location = new Point(10, 34), Width = 440 };
                var ok = new Button { Text = "Send", DialogResult = DialogResult.OK, Location = new Point(290, 72), Width = 75 };
                var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Location = new Point(375, 72), Width = 75 };
                f.Controls.AddRange(new Control[] { lbl, txt, ok, cancel });
                f.AcceptButton = ok; f.CancelButton = cancel;
                if (f.ShowDialog(this) != DialogResult.OK || string.IsNullOrWhiteSpace(txt.Text)) return;
                to = txt.Text.Trim();
            }
            Cursor = Cursors.WaitCursor;
            try
            {
                var subject = PatchRuns.Report(id, null, to);
                MessageBox.Show(this, $"Sent to {to}\r\n\r\n{subject}", "Email Report", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "Email Report", MessageBoxButtons.OK, MessageBoxIcon.Error); }
            finally { Cursor = Cursors.Default; }
        }

        void OpenRepo()
        {
            using (var f = new frmPatchRepo()) { f.ShowDialog(this); if (f.Changed) RefreshAll(); }
        }

        /// <summary>Copies the team's PatchNoUI-style command for each selected server's approved patch.</summary>
        void CopyPatchCommand()
        {
            var rows = SelectedRows();
            if (rows.Count == 0) return;
            var sb = new StringBuilder();
            var missing = new List<string>();
            foreach (var r in rows)
            {
                var maj = PatchRepo.ParseBuild(Db.Str(r, "SqlVersion"))?.Major ?? 0;
                if (!_targets.TryGetValue(maj, out var t)) { missing.Add(Db.Str(r, "ServerName")); continue; }
                sb.AppendLine($"REM {Db.Str(r, "ServerName")}  {Db.Str(r, "SqlVersion")} -> {PatchRepo.TargetText(t)}  [{Db.Str(r, "Compliance")}]  {Db.Str(r, "PatchReadiness")}");
                sb.AppendLine(PatchRepo.Command(t.TargetFile));
            }
            if (sb.Length > 0) Clipboard.SetText(sb.ToString());
            lblBusy.Text = sb.Length > 0 ? $"Patch command copied for {rows.Count - missing.Count} server(s)." : "";
            if (missing.Count > 0)
                MessageBox.Show(this, "No approved patch (or version not checked yet) for:\r\n" + string.Join("\r\n", missing) +
                    "\r\n\r\nSet one in Schedule > Patch Repository, and run a check first.", "Copy Patch Command", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        void SwitchEnv(string server)
        {
            if (_busy) return;
            Db.Server = server;
            _servers = null;
            dgServers.DataSource = null;
            Startup();
        }

        void CreateSchema() => CreateSchema(true);

        void CreateSchema(bool confirm)
        {
            if (confirm && MessageBox.Show(this, $"Create / upgrade the patch tables in {Db.Database} on {Db.Server}?\r\n\r\nExisting tables and data are kept.",
                    "Create Patch Tables", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            try
            {
                Cursor = Cursors.WaitCursor;
                Db.CreatePatchSchema();
                MessageBox.Show(this, "Patch tables are ready.", "Create Patch Tables", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Error creating patch tables!\r\n\r\n" + ex.Message, "Create Patch Tables", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally { Cursor = Cursors.Default; }
            if (confirm) RefreshAll();
        }

        void ExportCsv()
        {
            var grid = dgServers;
            using (var dlg = new SaveFileDialog
            {
                Filter = "CSV (*.csv)|*.csv",
                FileName = "PatchServers_" + DateTime.Now.ToString("yyyyMMdd_HHmm") + ".csv",
            })
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                var cols = grid.Columns.Cast<DataGridViewColumn>().Where(c => c.Visible).OrderBy(c => c.DisplayIndex).ToList();
                var sb = new StringBuilder();
                sb.AppendLine(string.Join(",", cols.Select(c => Csv(c.HeaderText))));
                foreach (DataGridViewRow r in grid.Rows)
                    sb.AppendLine(string.Join(",", cols.Select(c => Csv(r.Cells[c.Index].FormattedValue?.ToString()))));
                File.WriteAllText(dlg.FileName, sb.ToString(), Encoding.UTF8);
            }
        }

        static string Csv(string s) => "\"" + (s ?? "").Replace("\"", "\"\"") + "\"";

        void UpdateStatus()
        {
            Text = $"Patch Administration - [{Db.Server}]{(Db.IsProd ? "" : "  ** TEST **")}";
            lblEnv.Text = (Db.IsProd ? "PROD: " : "TEST: ") + Db.Server + " / " + Db.Database;
            lblEnv.ForeColor = Db.IsProd ? Color.DarkGreen : Color.DarkOrange;
            lblUser.Text = Db.CurrentUser;
            if (_servers != null)
            {
                var vis = _servers.DefaultView.Cast<DataRowView>().Select(v => v.Row).ToList();
                lblCount.Text = $"{vis.Count} of {_servers.Rows.Count} server(s)   |   " +
                                $"OK: {vis.Count(r => Db.Str(r, "Connectivity") == "OK")}   " +
                                $"Failed: {vis.Count(r => Db.Str(r, "Connectivity") is var c && c != "OK" && c != "Not checked")}   " +
                                $"Not checked: {vis.Count(r => Db.Str(r, "Connectivity") == "Not checked")}   " +
                                $"No schedule: {vis.Count(r => r["schedule_id"] == DBNull.Value)}";
            }
        }

        // ------------------------------------------------------------------ colouring
        static readonly Color Good = Color.FromArgb(198, 239, 206), GoodText = Color.FromArgb(0, 97, 0);
        static readonly Color Bad = Color.FromArgb(255, 199, 206), BadText = Color.FromArgb(156, 0, 6);
        static readonly Color Warn = Color.FromArgb(255, 235, 156), WarnText = Color.FromArgb(156, 87, 0);

        void GridColoring(object sender, DataGridViewCellFormattingEventArgs e)
        {
            var g = (DataGridView)sender;
            if (e.RowIndex < 0 || e.Value == null) return;
            var name = g.Columns[e.ColumnIndex].DataPropertyName;
            var v = Convert.ToString(e.Value);
            void Paint(Color b, Color f) { e.CellStyle.BackColor = b; e.CellStyle.ForeColor = f; e.CellStyle.SelectionBackColor = ControlPaint.Dark(b, 0.15f); e.CellStyle.SelectionForeColor = f; }
            switch (name)
            {
                case "Status":
                    if (v == "Done") Paint(Good, GoodText);
                    else if (v == "Failed") Paint(Bad, BadText);
                    else if (v == "Skipped" || v == "Cancelled") Paint(Warn, WarnText);
                    else if (v != "Queued") { e.CellStyle.BackColor = Color.FromArgb(221, 235, 247); e.CellStyle.ForeColor = Color.FromArgb(31, 78, 121); e.CellStyle.Font = new Font(g.Font, FontStyle.Bold); }
                    break;
                case "Connectivity":
                case "Result":
                    if (v == "OK") Paint(Good, GoodText);
                    else if (v == "Not checked" || v == "") { }
                    else Paint(Bad, BadText);
                    break;
                case "AGHealth":
                case "SyncHealth":
                    if (v == "HEALTHY") Paint(Good, GoodText);
                    else if (v == "PARTIALLY_HEALTHY" || v == "UNKNOWN") Paint(Warn, WarnText);
                    else if (v == "NOT_HEALTHY") Paint(Bad, BadText);
                    break;
                case "Role":
                case "AGRole":
                    if (v.Contains("PRIMARY")) e.CellStyle.Font = new Font(g.Font, FontStyle.Bold);
                    break;
                case "PatchReadiness":
                    if (v.StartsWith("SECONDARY") || v.StartsWith("STANDALONE")) Paint(Good, GoodText);
                    else if (v.StartsWith("PRIMARY")) Paint(Warn, WarnText);
                    else if (v != "") Paint(Bad, BadText);
                    break;
                case "ScheduleText":
                    if (v.Contains("DISABLED")) Paint(Warn, WarnText);     // no schedule = no colour
                    break;
                case "Compliance":
                    if (v == "Compliant") Paint(Good, GoodText);
                    else if (v == "Behind") Paint(Bad, BadText);
                    else if (v == "No target" || v == "Newer") Paint(Warn, WarnText);
                    break;
                case "PatchFile":
                    if (v == "OK") Paint(Good, GoodText);
                    else if (v == "Not checked" || v == "") { }
                    else if (v == "NO ACCESS") Paint(Warn, WarnText);
                    else Paint(Bad, BadText);
                    break;
                case "LatestCU":
                    if (v == "") break;
                    if (g.Rows[e.RowIndex].DataBoundItem is DataRowView lv && lv.Row.Table.Columns.Contains("OnLatest") && lv["OnLatest"] is bool on)
                    { if (on) Paint(Good, GoodText); else Paint(Warn, WarnText); }
                    break;
                case "RebootText":
                    if (v == "PENDING") Paint(Bad, BadText);
                    else if (v == "No") Paint(Good, GoodText);
                    break;
                case "HealthStatus":
                case "PreHealth":
                case "PostHealth":
                    if (v == "OK") Paint(Good, GoodText);
                    else if (v == "WARN") Paint(Warn, WarnText);
                    else if (v == "FAIL") Paint(Bad, BadText);
                    break;
                case "BackupStatus":
                case "SystemBackup":
                case "IntegrityStatus":
                case "DbHealth":
                case "Failover":
                    if (v.StartsWith("OK")) Paint(Good, GoodText);
                    else if (v.StartsWith("FAIL")) Paint(Bad, BadText);
                    else if (v.StartsWith("WARN")) Paint(Warn, WarnText);
                    break;
                case "Conflict":
                    if (v != "") Paint(Bad, BadText);
                    break;
                case "DbNotSynced":
                    if (v != "0" && v != "") Paint(Bad, BadText);
                    break;
                case "ConnectedState":
                    if (v == "DISCONNECTED") Paint(Bad, BadText);
                    break;
            }
        }
    }
}
