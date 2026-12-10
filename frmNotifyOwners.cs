using System;
using System.Collections.Generic;
using System.Data;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace PatchAdministration
{
    /// <summary>Notify App Owners: "patched, all databases online - check your application, page the DBA on issues" mail
    /// to the addresses the DBA enters (remembered per server in patch.Server.AppOwnerEmail).</summary>
    internal class frmNotifyOwners : Form
    {
        readonly int _runId;
        readonly DataTable _servers;
        readonly CheckedListBox lst = new CheckedListBox { CheckOnClick = true, IntegralHeight = false };
        readonly TextBox txtTo = new TextBox();
        readonly TextBox txtCc = new TextBox();
        readonly CheckBox chkRemember = new CheckBox { Text = "Remember these addresses for the selected servers", AutoSize = true, Checked = true };
        readonly Label lblWarn = new Label { AutoSize = false, ForeColor = Color.FromArgb(138, 90, 0) };

        class Item
        {
            public DataRow Row;
            public override string ToString()
            {
                var s = Convert.ToString(Row["ServerName"]);
                var app = Convert.ToString(Row["Application"]);
                var st = Convert.ToString(Row["Status"]);
                var txt = s + (app != "" ? "  (" + app + ")" : "");
                if (st != "Done") txt += "  - not patched (" + st + ")";
                else if (Row["RebootPending"] is bool rb && rb) txt += "  - reboot pending";
                if (Row["OwnerNotifiedDT"] is DateTime dt) txt += "  - notified " + dt.ToString("MM/dd HH:mm");
                return txt;
            }
        }

        public frmNotifyOwners(int runId)
        {
            _runId = runId;
            Text = $"Notify App Owners - run {runId}";
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.Sizable; MinimizeBox = false; MaximizeBox = false;
            ClientSize = new Size(620, 430); MinimumSize = new Size(560, 420);
            Font = new Font("Segoe UI", 9f);

            _servers = Db.Query(@"
SELECT rs.run_server_id, rs.server_id, rs.ServerName, rs.Status, rs.OwnerNotifiedDT, s.Application, s.RebootPending, s.AppOwnerEmail
FROM patch.PatchRunServer rs LEFT JOIN patch.Server s ON s.server_id = rs.server_id
WHERE rs.run_id = @r ORDER BY rs.Seq", Db.P("@r", runId));

            var intro = new Label
            {
                Text = "Sends the application owners a short mail: the server is patched, every database is online (checked live when you send), " +
                       "please check your application connections, and page the on-call DBA if anything is wrong. Only patched servers can be sent.",
                Dock = DockStyle.Top, Height = 48, Padding = new Padding(10, 8, 10, 0)
            };
            var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, Padding = new Padding(10, 4, 10, 4) };
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 70));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
            grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
            grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));
            grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));
            lst.Dock = DockStyle.Fill; txtTo.Dock = DockStyle.Fill; txtCc.Dock = DockStyle.Fill; lblWarn.Dock = DockStyle.Fill;
            grid.Controls.Add(new Label { Text = "Servers", AutoSize = true, Padding = new Padding(0, 4, 0, 0) }, 0, 0);
            grid.Controls.Add(lst, 1, 0);
            grid.Controls.Add(new Label { Text = "To", AutoSize = true, Padding = new Padding(0, 6, 0, 0) }, 0, 1);
            grid.Controls.Add(txtTo, 1, 1);
            grid.Controls.Add(new Label { Text = "Cc", AutoSize = true, Padding = new Padding(0, 6, 0, 0) }, 0, 2);
            grid.Controls.Add(txtCc, 1, 2);
            grid.Controls.Add(chkRemember, 1, 3);
            grid.Controls.Add(lblWarn, 1, 4);

            var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 40, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(8, 6, 8, 0) };
            var bCancel = new Button { Text = "Cancel", Width = 80, DialogResult = DialogResult.Cancel };
            var bSend = new Button { Text = "&Send", Width = 80 };
            var bPreview = new Button { Text = "&Preview", Width = 80 };
            buttons.Controls.AddRange(new Control[] { bCancel, bSend, bPreview });
            CancelButton = bCancel;

            Controls.Add(grid); Controls.Add(buttons); Controls.Add(intro);

            foreach (DataRow r in _servers.Rows)
            {
                var i = lst.Items.Add(new Item { Row = r });
                lst.SetItemChecked(i, Convert.ToString(r["Status"]) == "Done" && !(r["OwnerNotifiedDT"] is DateTime));
            }
            txtCc.Text = PatchRuns.AppOwnerCc;
            FillTo();
            lst.ItemCheck += (s, e) => BeginInvoke(new Action(() => { FillTo(); ShowWarnings(); }));
            ShowWarnings();
            txtTo.PlaceholderText();

            bPreview.Click += (s, e) => Preview();
            bSend.Click += (s, e) => Send();
        }

        List<DataRow> Checked() => lst.CheckedItems.Cast<Item>().Select(i => i.Row).ToList();

        /// <summary>To = remembered addresses of the checked servers (distinct), unless the DBA already typed something.</summary>
        bool _typed;
        void FillTo()
        {
            if (_typed && txtTo.Text.Trim() != "") return;
            var mails = Checked().Select(r => Convert.ToString(r["AppOwnerEmail"]))
                .SelectMany(m => m.Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries))
                .Select(m => m.Trim()).Where(m => m != "").Distinct(StringComparer.OrdinalIgnoreCase);
            txtTo.TextChanged -= ToTyped;
            txtTo.Text = string.Join("; ", mails);
            txtTo.TextChanged += ToTyped;
        }
        void ToTyped(object s, EventArgs e) => _typed = true;

        void ShowWarnings()
        {
            var rows = Checked();
            var w = new List<string>();
            var notDone = rows.Where(r => Convert.ToString(r["Status"]) != "Done").Select(r => Convert.ToString(r["ServerName"])).ToList();
            if (notDone.Any()) w.Add("Not patched, will be refused: " + string.Join(", ", notDone));
            var rb = rows.Where(r => r["RebootPending"] is bool b && b).Select(r => Convert.ToString(r["ServerName"])).ToList();
            if (rb.Any()) w.Add("Reboot still pending on " + string.Join(", ", rb) + " - the reboot is another short outage for the owners.");
            var sent = rows.Where(r => r["OwnerNotifiedDT"] is DateTime).Select(r => Convert.ToString(r["ServerName"])).ToList();
            if (sent.Any()) w.Add("Already notified: " + string.Join(", ", sent));
            lblWarn.Text = string.Join("\r\n", w);
        }

        bool CheckInput(bool needTo)
        {
            if (Checked().Count == 0) { MessageBox.Show(this, "Tick at least one server.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information); return false; }
            if (!needTo) return true;
            var to = txtTo.Text.Trim();
            if (to == "") { MessageBox.Show(this, "Enter the application owners' e-mail address(es).", Text, MessageBoxButtons.OK, MessageBoxIcon.Information); txtTo.Focus(); return false; }
            var bad = to.Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries).Select(m => m.Trim())
                        .Where(m => m != "" && !System.Text.RegularExpressions.Regex.IsMatch(m, @"^[^@\s]+@[^@\s]+\.[^@\s]+$")).ToList();
            if (bad.Any()) { MessageBox.Show(this, "Not a valid e-mail address: " + string.Join(", ", bad), Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); txtTo.Focus(); return false; }
            return true;
        }

        IEnumerable<int> Ids() => Checked().Select(r => Convert.ToInt32(r["run_server_id"]));

        void Preview()
        {
            if (!CheckInput(false)) return;
            var file = Path.Combine(Path.GetTempPath(), $"PatchRun_{_runId}_AppOwnerNotice.html");
            Cursor = Cursors.WaitCursor;
            try { PatchRuns.AppOwnerNotice(_runId, Ids(), file); System.Diagnostics.Process.Start(file); }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "Preview", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
            finally { Cursor = Cursors.Default; }
        }

        void Send()
        {
            if (!CheckInput(true)) return;
            var to = string.Join("; ", txtTo.Text.Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries).Select(m => m.Trim()).Where(m => m != ""));
            var names = string.Join("\r\n", Checked().Select(r => "   " + Convert.ToString(r["ServerName"])));
            if (MessageBox.Show(this, $"Send the 'patching complete - all databases online' mail?\r\n\r\nTo: {to}\r\nCc: {txtCc.Text.Trim()}\r\n\r\nServers:\r\n{names}\r\n\r\nThe databases are checked live first; nothing is sent if any database is not online.",
                    "Notify App Owners", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            Cursor = Cursors.WaitCursor;
            try
            {
                var subject = PatchRuns.AppOwnerNotice(_runId, Ids(), null, to, txtCc.Text);
                if (chkRemember.Checked)
                    foreach (var r in Checked())
                        Db.Exec("UPDATE patch.Server SET AppOwnerEmail = @m WHERE server_id = @id", Db.P("@m", to), Db.P("@id", r["server_id"]));
                Cursor = Cursors.Default;
                MessageBox.Show(this, $"Sent to {to}\r\n\r\n{subject}", "Notify App Owners", MessageBoxButtons.OK, MessageBoxIcon.Information);
                DialogResult = DialogResult.OK;
            }
            catch (Exception ex)
            {
                Cursor = Cursors.Default;
                MessageBox.Show(this, ex.Message, "Notify App Owners - not sent", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
    }

    internal static class TextBoxCue
    {
        // EM_SETCUEBANNER: grey hint text in an empty TextBox (net472 has no PlaceholderText)
        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wp, string lp);
        public static void PlaceholderText(this TextBox t, string text = "owner1@example.com; owner2@example.com")
        {
            if (t.IsHandleCreated) SendMessage(t.Handle, 0x1501, (IntPtr)1, text);
            else t.HandleCreated += (s, e) => SendMessage(t.Handle, 0x1501, (IntPtr)1, text);
        }
    }
}
