using System;
using System.Data;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace PatchAdministration
{
    /// <summary>Pick active instances from the Inventory (app.vw_Instance) and add them as patch servers.</summary>
    internal class frmImport : Form
    {
        readonly DataGridView dg = new DataGridView();
        readonly TextBox txtFilter = new TextBox { Width = 220 };
        readonly ComboBox cboConnect = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 200 };
        readonly Label lblCount = new Label { AutoSize = true, Padding = new Padding(10, 6, 0, 0) };
        readonly ComboBox cboVersion = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 130 };
        readonly CheckBox chkHasCu = new CheckBox { Text = "With CU only", AutoSize = true, Padding = new Padding(10, 3, 0, 0) };
        readonly CheckBox chkNew = new CheckBox { Text = "Not in patch list yet", AutoSize = true, Padding = new Padding(10, 3, 0, 0) };
        readonly CheckBox chkDbOnly = new CheckBox { Text = "SQL engine (DB) only", Checked = true, AutoSize = true, Padding = new Padding(10, 3, 0, 0) };
        DataTable _dt;

        public int Imported { get; private set; }

        public frmImport()
        {
            Text = "Import Servers from Inventory";
            Icon = frmMain.AppIcon;
            StartPosition = FormStartPosition.CenterParent;
            Size = new Size(1150, 640);
            Font = new Font("Microsoft Sans Serif", 8.25f);

            // InstanceName in the Inventory is only the bare instance name (e.g. APPINST) - not connectable.
            // ConnectName = HOST\INSTANCE from AliasInstancePointerName without the " (pointer)" suffix: one row per AG replica.
            cboConnect.Items.AddRange(new object[] { "ConnectName", "VirtualPointer", "Listener" });
            cboConnect.SelectedIndex = 0;
            chkDbOnly.CheckedChanged += (s, e) => ApplyFilter();
            chkNew.CheckedChanged += (s, e) => ApplyFilter();
            chkHasCu.CheckedChanged += (s, e) => ApplyFilter();
            cboVersion.SelectedIndexChanged += (s, e) => ApplyFilter();

            var top = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 64, Padding = new Padding(6, 6, 6, 0) };   // two rows if the window is narrow
            var selAll = new Button { Text = "&Select All (shown)", Width = 120, Margin = new Padding(12, 0, 0, 0) };
            selAll.Click += (s, e) => SelectAll(true);
            top.Controls.Add(new Label { Text = "Filter:", AutoSize = true, Padding = new Padding(0, 4, 0, 0) });
            top.Controls.Add(txtFilter);
            top.Controls.Add(new Label { Text = "   Connect using:", AutoSize = true, Padding = new Padding(0, 4, 0, 0) });
            top.Controls.Add(cboConnect);
            top.Controls.Add(new Label { Text = "   Version:", AutoSize = true, Padding = new Padding(0, 4, 0, 0) });
            top.Controls.Add(cboVersion);
            top.Controls.Add(chkDbOnly);
            top.Controls.Add(chkNew);
            top.Controls.Add(chkHasCu);
            top.Controls.Add(selAll);
            top.Controls.Add(lblCount);

            dg.Dock = DockStyle.Fill;
            dg.AllowUserToAddRows = false; dg.AllowUserToDeleteRows = false;
            dg.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            dg.RowHeadersVisible = false;
            dg.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.DisplayedCells;
            dg.BackgroundColor = SystemColors.Window;

            var btns = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, Height = 40, Padding = new Padding(6) };
            var ok = new Button { Text = "&Import Checked", Width = 120 };
            var cancel = new Button { Text = "Close", Width = 90, DialogResult = DialogResult.Cancel };
            var all = new Button { Text = "Select &All (shown)", Width = 120 };
            var none = new Button { Text = "&Clear Selection", Width = 100 };
            btns.Controls.AddRange(new Control[] { cancel, ok, none, all });
            Controls.Add(dg); Controls.Add(top); Controls.Add(btns);
            CancelButton = cancel;

            txtFilter.TextChanged += (s, e) => ApplyFilter();
            all.Click += (s, e) => SelectAll(true);
            none.Click += (s, e) => { foreach (DataRow r in _dt.Rows) r["Pick"] = false; };
            ok.Click += (s, e) => Import();
            dg.CurrentCellDirtyStateChanged += (s, e) => { if (dg.IsCurrentCellDirty) dg.CommitEdit(DataGridViewDataErrorContexts.Commit); };
            dg.CellValueChanged += (s, e) => { if (_dt != null) lblCount.Text = $"{_dt.DefaultView.Count} instance(s) shown, {_dt.Rows.Cast<DataRow>().Count(r => Db.Get(r, "Pick", false))} selected"; };
            Load += (s, e) => LoadData();
        }

        void LoadData()
        {
            try
            {
                Cursor = Cursors.WaitCursor;
                // Same view + columns Inventory Administration uses (app.vw_Instance / app.vw_Environment)
                _dt = Db.Query(@"
SELECT  CAST(0 AS bit) AS Pick,
        CAST(CASE WHEN p.server_id IS NULL THEN 0 ELSE 1 END AS bit) AS AlreadyAdded,
        RTRIM(CASE WHEN CHARINDEX(' (', i.AliasInstancePointerName) > 0
                   THEN LEFT(i.AliasInstancePointerName, CHARINDEX(' (', i.AliasInstancePointerName) - 1)
                   ELSE i.AliasInstancePointerName END) AS ConnectName,
        i.AliasName AS HostName,
        i.instance_id, i.AliasInstancePointerName, i.InstanceName, i.ServiceCode, i.Listener,
        ISNULL(REPLACE(v.Version, 'SQL Server ', 'SQL '), '') AS Version, LTRIM(RTRIM(REPLACE(ISNULL(i.subVersion, ''), '(Latest)', ''))) AS CurrentCU,
        e.description AS Environment, i.Application, i.AppAcronym, i.isClustered, i.VirtualPointer
FROM    app.vw_Instance i
LEFT JOIN app.vw_Environment e ON e.id = i.environment_id
LEFT JOIN dbo.vw_Version v ON v.version_id = i.version_id
LEFT JOIN patch.Server p ON p.instance_id = i.instance_id
WHERE   i.Inactive = 0
ORDER BY i.AliasInstancePointerName, i.ServiceCode");
                foreach (DataColumn c in _dt.Columns) c.ReadOnly = c.ColumnName != "Pick";
                dg.DataSource = _dt;
                dg.Columns["Pick"].HeaderText = "";
                dg.Columns["instance_id"].Visible = false;
                dg.Columns["AlreadyAdded"].HeaderText = "In Patch List";
                dg.Columns["CurrentCU"].HeaderText = "Current CU";      // Inventory crawl (refreshed daily); "(Latest)" in its names is stale, stripped
                dg.Columns["Version"].DisplayIndex = 3; dg.Columns["CurrentCU"].DisplayIndex = 4;
                var cur = cboVersion.Text;
                cboVersion.Items.Clear(); cboVersion.Items.Add("(All)");
                foreach (var v in _dt.Rows.Cast<DataRow>().Select(r => Db.Str(r, "Version")).Where(v => v != "").Distinct().OrderBy(v => v)) cboVersion.Items.Add(v);
                cboVersion.SelectedItem = cboVersion.Items.Contains(cur) ? cur : "(All)";
                ApplyFilter();
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Error loading Inventory instances (app.vw_Instance)!\r\n\r\n" + ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally { Cursor = Cursors.Default; }
        }

        void ApplyFilter()
        {
            if (_dt == null) return;
            var f = txtFilter.Text.Replace("'", "''").Replace("[", "[[]").Replace("%", "[%]").Replace("*", "[*]");
            var parts = new System.Collections.Generic.List<string>();
            if (f != "")
                parts.Add($"(AliasInstancePointerName LIKE '%{f}%' OR InstanceName LIKE '%{f}%' OR ServiceCode LIKE '%{f}%' OR Environment LIKE '%{f}%' OR Application LIKE '%{f}%' OR AppAcronym LIKE '%{f}%' OR Listener LIKE '%{f}%' OR VirtualPointer LIKE '%{f}%')");
            if (chkDbOnly.Checked) parts.Add("ServiceCode = 'DB'");
            if (cboVersion.SelectedIndex > 0) parts.Add($"Version = '{cboVersion.Text.Replace("'", "''")}'");
            if (chkNew.Checked) parts.Add("AlreadyAdded = false");
            if (chkHasCu.Checked) parts.Add("CurrentCU <> ''");          // blank = not crawled (no connection / vendor managed)
            _dt.DefaultView.RowFilter = string.Join(" AND ", parts);
            lblCount.Text = $"{_dt.DefaultView.Count} instance(s) shown, {_dt.Rows.Cast<DataRow>().Count(r => Db.Get(r, "Pick", false))} selected";
        }

        /// <summary>Ticks (or clears) every row the filters currently show; rows already in the patch list are skipped.</summary>
        void SelectAll(bool pick)
        {
            dg.EndEdit();
            foreach (DataRowView v in _dt.DefaultView)
                if (!pick || !Db.Get(v.Row, "AlreadyAdded", false)) v.Row["Pick"] = pick;
            ApplyFilter();
        }

        void Import()
        {
            dg.EndEdit();
            var picked = _dt.Rows.Cast<DataRow>().Where(r => Db.Get(r, "Pick", false)).ToList();
            if (picked.Count == 0) return;
            string col = cboConnect.Text;
            int added = 0, skipped = 0;
            foreach (var r in picked)
            {
                var name = Db.Str(r, col);
                if (name == "") name = Db.Str(r, "ConnectName");
                if (name == "") { skipped++; continue; }
                var host = Db.Str(r, "HostName");
                if (host == "") Checks.ParseServer(name, out host, out _);
                try
                {
                    int n = Db.Exec(@"
IF NOT EXISTS (SELECT 1 FROM patch.Server WHERE ServerName = @name OR instance_id = @inst)
    INSERT patch.Server (ServerName, HostName, instance_id, Environment, Application, CreatedBy, LastModifiedBy, LastModifiedDT)
    VALUES (@name, @host, @inst, @env, @app, @user, @user, SYSDATETIME());",
                        Db.P("@name", name), Db.P("@host", host), Db.P("@inst", r["instance_id"]),
                        Db.P("@env", r["Environment"]), Db.P("@app", r["Application"]), Db.P("@user", Db.CurrentUser));
                    if (n > 0) added++; else skipped++;
                }
                catch { skipped++; }
            }
            Imported += added;
            MessageBox.Show(this, $"{added} server(s) added.\r\n{skipped} skipped (already in the patch list or no name).", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            LoadData();
        }
    }
}
