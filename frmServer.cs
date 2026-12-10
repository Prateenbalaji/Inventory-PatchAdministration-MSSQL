using System;
using System.Data;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace PatchAdministration
{
    /// <summary>Add / edit one patch server.</summary>
    internal class frmServer : Form
    {
        readonly int? _serverId;
        readonly TextBox txtServer = new TextBox(), txtHost = new TextBox(), txtApp = new TextBox(), txtNotes = new TextBox();
        readonly ComboBox cboEnv = new ComboBox { DropDownStyle = ComboBoxStyle.DropDown };
        readonly CheckBox chkInactive = new CheckBox { Text = "Inactive (exclude from patching)", AutoSize = true };
        readonly TextBox txtResult = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, Font = new Font("Consolas", 8.5f) };
        readonly Button btnTest = new Button { Text = "&Verify Connectivity", Width = 140 };
        int? _instanceId;

        public frmServer(int? serverId)
        {
            _serverId = serverId;
            Text = serverId.HasValue ? "Edit Server" : "Add Server";
            Icon = frmMain.AppIcon;
            StartPosition = FormStartPosition.CenterParent;
            Size = new Size(640, 560);
            MinimumSize = new Size(520, 480);
            Font = new Font("Microsoft Sans Serif", 8.25f);

            txtNotes.Multiline = true; txtNotes.ScrollBars = ScrollBars.Vertical;
            var tl = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, Padding = new Padding(10) };
            tl.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 130));
            tl.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            void Row(string label, Control c, float h = 28)
            {
                tl.RowStyles.Add(new RowStyle(SizeType.Absolute, h));
                tl.Controls.Add(new Label { Text = label, TextAlign = ContentAlignment.MiddleRight, Dock = DockStyle.Fill });
                c.Dock = DockStyle.Fill;
                tl.Controls.Add(c);
            }
            Row("Server / Instance:", txtServer);
            Row("Host Name:", txtHost);
            Row("Environment:", cboEnv);
            Row("Application:", txtApp);
            Row("Notes:", txtNotes, 60);
            Row("", chkInactive);
            var pTest = new FlowLayoutPanel { FlowDirection = FlowDirection.LeftToRight };
            pTest.Controls.Add(btnTest);
            pTest.Controls.Add(new Label { Text = "HOST, HOST\\INSTANCE or HOST,PORT", AutoSize = true, Padding = new Padding(0, 7, 0, 0), ForeColor = Color.DimGray });
            Row("", pTest, 34);
            tl.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            tl.Controls.Add(new Label { Text = "Check Result:", TextAlign = ContentAlignment.TopRight, Dock = DockStyle.Fill });
            txtResult.Dock = DockStyle.Fill;
            tl.Controls.Add(txtResult);

            var btns = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, Height = 40, Padding = new Padding(6) };
            var ok = new Button { Text = "&Save", Width = 90 };
            var cancel = new Button { Text = "Cancel", Width = 90, DialogResult = DialogResult.Cancel };
            btns.Controls.Add(cancel); btns.Controls.Add(ok);
            Controls.Add(tl); Controls.Add(btns);
            AcceptButton = ok; CancelButton = cancel;

            ok.Click += (s, e) => Save();
            btnTest.Click += async (s, e) =>
            {
                if (txtServer.Text.Trim() == "") return;
                btnTest.Enabled = false; UseWaitCursor = true;
                txtResult.Text = "Checking " + txtServer.Text.Trim() + " ...";
                try
                {
                    var r = await Checks.RunAsync(0, txtServer.Text.Trim(), true, PatchRepo.LoadTargets());
                    txtResult.Text = $"Result   : {r.Summary}\r\nReadiness: {r.Readiness}\r\n\r\n" + r.Log.ToString().Replace("\n", "\r\n").Replace("\r\r", "\r");
                }
                finally { btnTest.Enabled = true; UseWaitCursor = false; }
            };
            txtServer.Leave += (s, e) =>
            {
                if (txtHost.Text.Trim() == "" && txtServer.Text.Trim() != "")
                {
                    Checks.ParseServer(txtServer.Text, out var h, out _);
                    txtHost.Text = h;
                }
            };
            Load += (s, e) => LoadData();
        }

        void LoadData()
        {
            try
            {
                var envs = Db.Query("SELECT description FROM app.vw_Environment WHERE Inactive = 0 ORDER BY description");
                cboEnv.Items.AddRange(envs.Rows.Cast<DataRow>().Select(r => (object)Db.Str(r, "description")).ToArray());
            }
            catch
            {
                // Inventory views not reachable - fall back to existing values
                try
                {
                    var envs = Db.Query("SELECT DISTINCT Environment FROM patch.Server WHERE Environment IS NOT NULL ORDER BY 1");
                    cboEnv.Items.AddRange(envs.Rows.Cast<DataRow>().Select(r => (object)Db.Str(r, "Environment")).ToArray());
                }
                catch { }
            }

            if (!_serverId.HasValue) return;
            var dt = Db.Query("SELECT * FROM patch.Server WHERE server_id = @id", Db.P("@id", _serverId.Value));
            if (dt.Rows.Count == 0) return;
            var r0 = dt.Rows[0];
            txtServer.Text = Db.Str(r0, "ServerName");
            txtHost.Text = Db.Str(r0, "HostName");
            cboEnv.Text = Db.Str(r0, "Environment");
            txtApp.Text = Db.Str(r0, "Application");
            txtNotes.Text = Db.Str(r0, "Notes");
            chkInactive.Checked = Db.Get(r0, "Inactive", false);
            _instanceId = r0["instance_id"] == DBNull.Value ? (int?)null : Convert.ToInt32(r0["instance_id"]);
            txtResult.Text = Db.Str(r0, "CheckMessage").Replace("\n", "\r\n").Replace("\r\r", "\r");
        }

        void Save()
        {
            var name = txtServer.Text.Trim();
            if (name == "")
            {
                MessageBox.Show(this, "Server / Instance is required.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                txtServer.Focus();
                return;
            }
            if (txtHost.Text.Trim() == "") { Checks.ParseServer(name, out var h, out _); txtHost.Text = h; }
            try
            {
                var ps = new[]
                {
                    Db.P("@name", name), Db.P("@host", txtHost.Text.Trim()), Db.P("@env", NullIfEmpty(cboEnv.Text)),
                    Db.P("@app", NullIfEmpty(txtApp.Text)), Db.P("@notes", NullIfEmpty(txtNotes.Text)),
                    Db.P("@inactive", chkInactive.Checked), Db.P("@user", Db.CurrentUser), Db.P("@inst", _instanceId),
                };
                if (_serverId.HasValue)
                {
                    Db.Exec(@"UPDATE patch.Server SET ServerName=@name, HostName=@host, Environment=@env, Application=@app, Notes=@notes,
                                Inactive=@inactive, instance_id=@inst, LastModifiedBy=@user, LastModifiedDT=SYSDATETIME() WHERE server_id=@id",
                        ps.Concat(new[] { Db.P("@id", _serverId.Value) }).ToArray());
                }
                else
                {
                    Db.Exec(@"INSERT patch.Server (ServerName, HostName, Environment, Application, Notes, Inactive, instance_id, CreatedBy, LastModifiedBy, LastModifiedDT)
                              VALUES (@name, @host, @env, @app, @notes, @inactive, @inst, @user, @user, SYSDATETIME())", ps);
                }
                DialogResult = DialogResult.OK;
            }
            catch (System.Data.SqlClient.SqlException ex) when (ex.Number == 2627 || ex.Number == 2601)
            {
                MessageBox.Show(this, $"'{name}' is already in the patch list.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Error Saving Server Record!\r\n\r\n" + ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        static object NullIfEmpty(string s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
    }
}
