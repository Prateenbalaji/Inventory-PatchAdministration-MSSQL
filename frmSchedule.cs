using System;
using System.Collections.Generic;
using System.Data;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace PatchAdministration
{
    /// <summary>Edit THE patch schedule of a server (one schedule per server). With several servers selected, the same schedule is applied to each.</summary>
    internal class frmSchedule : Form
    {
        readonly List<int> _ids;
        readonly ComboBox cboGroup = new ComboBox();
        readonly RadioButton rbPT = new RadioButton { Text = "Patch Tuesday (2nd Tuesday) +", AutoSize = true, Checked = true };
        readonly RadioButton rbNth = new RadioButton { Text = "Every month on the", AutoSize = true };
        readonly RadioButton rbOne = new RadioButton { Text = "One time on", AutoSize = true };
        readonly NumericUpDown numOffset = new NumericUpDown { Minimum = -7, Maximum = 27, Width = 55 };
        readonly ComboBox cboWeek = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 70 };
        readonly ComboBox cboDay = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 100 };
        readonly DateTimePicker dtpOne = new DateTimePicker { Format = DateTimePickerFormat.Custom, CustomFormat = "MM/dd/yyyy", Width = 110 };
        readonly DateTimePicker dtpStart = new DateTimePicker { Format = DateTimePickerFormat.Custom, CustomFormat = "HH:mm", ShowUpDown = true, Width = 70 };
        readonly NumericUpDown numDur = new NumericUpDown { Minimum = 15, Maximum = 1440, Increment = 15, Value = 120, Width = 70 };
        readonly NumericUpDown numOrder = new NumericUpDown { Minimum = 1, Maximum = 99, Value = 1, Width = 55 };
        readonly CheckBox chkEnabled = new CheckBox { Text = "Enabled", Checked = true, AutoSize = true };
        readonly TextBox txtNotes = new TextBox { Multiline = true, ScrollBars = ScrollBars.Vertical };
        readonly Label lblPreview = new Label { AutoSize = false, ForeColor = Color.Navy, Font = new Font("Consolas", 9f) };
        readonly Label lblOffsetDay = new Label { AutoSize = true, Padding = new Padding(0, 5, 0, 0), ForeColor = Color.DimGray };
        readonly Label lblAg = new Label { AutoSize = false, ForeColor = Color.DarkRed };

        public frmSchedule(IEnumerable<int> serverIds, string title)
        {
            _ids = serverIds.ToList();
            Text = "Patch Schedule - " + title;
            Icon = frmMain.AppIcon;
            StartPosition = FormStartPosition.CenterParent;
            Size = new Size(600, 560);
            FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = false; MinimizeBox = false;
            Font = new Font("Microsoft Sans Serif", 8.25f);

            cboWeek.Items.AddRange(new object[] { "1st", "2nd", "3rd", "4th", "Last" });
            cboWeek.SelectedIndex = 1;
            cboDay.Items.AddRange(Enum.GetNames(typeof(DayOfWeek)));
            cboDay.SelectedIndex = 6;
            dtpStart.Value = DateTime.Today.AddHours(22);
            dtpOne.Value = DateTime.Today.AddDays(1);

            var tl = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, Padding = new Padding(10) };
            tl.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 110));
            tl.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            void Row(string label, Control c, float h = 30)
            {
                tl.RowStyles.Add(new RowStyle(SizeType.Absolute, h));
                tl.Controls.Add(new Label { Text = label, TextAlign = ContentAlignment.MiddleRight, Dock = DockStyle.Fill });
                c.Dock = DockStyle.Fill;
                tl.Controls.Add(c);
            }
            FlowLayoutPanel Flow(params Control[] cs)
            {
                var f = new FlowLayoutPanel { FlowDirection = FlowDirection.LeftToRight, WrapContents = false, Margin = Padding.Empty };
                f.Controls.AddRange(cs);
                return f;
            }
            Label L(string t) => new Label { Text = t, AutoSize = true, Padding = new Padding(0, 5, 0, 0) };

            Row("Patch Group:", cboGroup);
            Row("Schedule:", Flow(rbPT, numOffset, L("days"), lblOffsetDay));
            Row("", Flow(rbNth, cboWeek, cboDay));
            Row("", Flow(rbOne, dtpOne));
            Row("Window:", Flow(L("Start"), dtpStart, L("  Duration (min)"), numDur));
            Row("Patch Order:", Flow(numOrder, L("(within the group / AG: secondaries first = lower number)")));
            Row("", chkEnabled);
            Row("Notes:", txtNotes, 60);
            Row("Next windows:", lblPreview, 80);
            Row("", lblAg, 44);

            var btns = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, Height = 40, Padding = new Padding(6) };
            var ok = new Button { Text = "&Save", Width = 90 };
            var cancel = new Button { Text = "Cancel", Width = 90, DialogResult = DialogResult.Cancel };
            var remove = new Button { Text = "&Remove Schedule", Width = 120 };
            btns.Controls.AddRange(new Control[] { cancel, ok, remove });
            Controls.Add(tl); Controls.Add(btns);
            AcceptButton = ok; CancelButton = cancel;

            EventHandler upd = (s, e) => UpdatePreview();
            foreach (var c in new Control[] { rbPT, rbNth, rbOne, numOffset, cboWeek, cboDay, dtpOne, dtpStart, numDur, chkEnabled })
            {
                if (c is RadioButton rb) rb.CheckedChanged += upd;
                else if (c is NumericUpDown n) n.ValueChanged += upd;
                else if (c is ComboBox cb) cb.SelectedIndexChanged += upd;
                else if (c is DateTimePicker d) d.ValueChanged += upd;
                else if (c is CheckBox ch) ch.CheckedChanged += upd;
            }
            ok.Click += (s, e) => Save();
            remove.Click += (s, e) => Remove();
            Load += (s, e) => LoadData();
        }

        ScheduleInfo Current() => new ScheduleInfo
        {
            Type = rbPT.Checked ? "PatchTuesday" : rbNth.Checked ? "NthWeekday" : "OneTime",
            OffsetDays = (int)numOffset.Value,
            WeekOfMonth = cboWeek.SelectedIndex + 1,
            WeekDay = cboDay.SelectedIndex,
            OneTimeDate = dtpOne.Value.Date,
            StartTime = new TimeSpan(dtpStart.Value.Hour, dtpStart.Value.Minute, 0),
            DurationMin = (int)numDur.Value,
            Enabled = chkEnabled.Checked,
        };

        void UpdatePreview()
        {
            numOffset.Enabled = rbPT.Checked;
            cboWeek.Enabled = cboDay.Enabled = rbNth.Checked;
            dtpOne.Enabled = rbOne.Checked;
            var s = Current();
            lblOffsetDay.Text = "(" + (DayOfWeek)(((int)DayOfWeek.Tuesday + s.OffsetDays % 7 + 7) % 7) + ")";
            var next = ScheduleCalc.Next(s, DateTime.Now, 3);
            lblPreview.Text = ScheduleCalc.Describe(s) + "\r\n" +
                (next.Count == 0 ? "  (no upcoming window)" :
                 string.Join("\r\n", next.Select(d => "  " + d.ToString("ddd MM/dd/yyyy HH:mm") + " - " + d.AddMinutes(s.DurationMin).ToString("HH:mm"))));
        }

        void LoadData()
        {
            try
            {
                var groups = Db.Query("SELECT DISTINCT PatchGroup FROM patch.Schedule WHERE PatchGroup IS NOT NULL ORDER BY 1");
                cboGroup.Items.AddRange(groups.Rows.Cast<DataRow>().Select(r => (object)Db.Str(r, "PatchGroup")).ToArray());

                if (_ids.Count == 1)
                {
                    var dt = Db.Query("SELECT * FROM patch.Schedule WHERE server_id = @id", Db.P("@id", _ids[0]));
                    if (dt.Rows.Count > 0)
                    {
                        var r = dt.Rows[0];
                        var s = ScheduleInfo.FromRow(r);
                        cboGroup.Text = Db.Str(r, "PatchGroup");
                        rbPT.Checked = s.Type == "PatchTuesday"; rbNth.Checked = s.Type == "NthWeekday"; rbOne.Checked = s.Type == "OneTime";
                        numOffset.Value = Math.Max(numOffset.Minimum, Math.Min(numOffset.Maximum, s.OffsetDays));
                        cboWeek.SelectedIndex = Math.Min(Math.Max(s.WeekOfMonth, 1), 5) - 1;
                        cboDay.SelectedIndex = s.WeekDay;
                        if (s.OneTimeDate.HasValue) dtpOne.Value = s.OneTimeDate.Value;
                        dtpStart.Value = DateTime.Today + s.StartTime;
                        numDur.Value = Math.Max(numDur.Minimum, Math.Min(numDur.Maximum, s.DurationMin));
                        numOrder.Value = Math.Max(1, Math.Min(99, Db.Get(r, "PatchOrder", 1)));
                        chkEnabled.Checked = s.Enabled;
                        txtNotes.Text = Db.Str(r, "Notes");
                    }

                    // AG partners: warn so replicas of the same AG are not patched in the same window
                    var ag = Db.Query(@"
SELECT DISTINCT a.AGName, a.ReplicaServer, a.Role
FROM patch.AGReplicaStatus a
WHERE a.server_id = @id AND a.IsLocal = 0", Db.P("@id", _ids[0]));
                    if (ag.Rows.Count > 0)
                        lblAg.Text = "AG partners: " + string.Join(", ", ag.Rows.Cast<DataRow>().Select(r => $"{Db.Str(r, "ReplicaServer")} ({Db.Str(r, "Role")}, {Db.Str(r, "AGName")})")) +
                                     "\r\nGive each replica a different window / patch order.";
                }
                else
                {
                    lblAg.Text = $"This schedule will be applied to {_ids.Count} servers (each keeps its own schedule row).";
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Error Loading Schedule!\r\n\r\n" + ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            UpdatePreview();
        }

        void Save()
        {
            var s = Current();
            try
            {
                foreach (var id in _ids)
                {
                    Db.Exec(@"
MERGE patch.Schedule AS t
USING (SELECT @id AS server_id) AS src ON t.server_id = src.server_id
WHEN MATCHED THEN UPDATE SET
     PatchGroup=@grp, ScheduleType=@type, OffsetDays=@off, WeekOfMonth=@wk, WeekDay=@day, OneTimeDate=@one,
     StartTime=@start, DurationMin=@dur, PatchOrder=@ord, IsEnabled=@en, Notes=@notes,
     LastModifiedBy=@user, LastModifiedDT=SYSDATETIME()
WHEN NOT MATCHED THEN INSERT
     (server_id, PatchGroup, ScheduleType, OffsetDays, WeekOfMonth, WeekDay, OneTimeDate, StartTime, DurationMin, PatchOrder, IsEnabled, Notes, LastModifiedBy, LastModifiedDT)
     VALUES (@id, @grp, @type, @off, @wk, @day, @one, @start, @dur, @ord, @en, @notes, @user, SYSDATETIME());",
                        Db.P("@id", id), Db.P("@grp", string.IsNullOrWhiteSpace(cboGroup.Text) ? null : cboGroup.Text.Trim()),
                        Db.P("@type", s.Type),
                        Db.P("@off", s.Type == "PatchTuesday" ? (object)s.OffsetDays : null),
                        Db.P("@wk", s.Type == "NthWeekday" ? (object)(byte)s.WeekOfMonth : null),
                        Db.P("@day", s.Type == "NthWeekday" ? (object)(byte)s.WeekDay : null),
                        Db.P("@one", s.Type == "OneTime" ? (object)s.OneTimeDate : null),
                        Db.P("@start", s.StartTime), Db.P("@dur", s.DurationMin), Db.P("@ord", (int)numOrder.Value),
                        Db.P("@en", s.Enabled), Db.P("@notes", string.IsNullOrWhiteSpace(txtNotes.Text) ? null : txtNotes.Text),
                        Db.P("@user", Db.CurrentUser));
                }
                DialogResult = DialogResult.OK;
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Error Saving Schedule!\r\n\r\n" + ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        void Remove()
        {
            if (MessageBox.Show(this, $"Remove the patch schedule from {_ids.Count} server(s)?", "Remove Schedule?",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            try
            {
                foreach (var id in _ids) Db.Exec("DELETE patch.Schedule WHERE server_id = @id", Db.P("@id", id));
                DialogResult = DialogResult.OK;
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
    }
}
