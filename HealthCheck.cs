using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace PatchAdministration
{
    /// <summary>SQL health check (Scripts\HealthCheck.sql, read-only) - same script the patch runner uses before/after patching.</summary>
    internal static class HealthCheck
    {
        public class Result
        {
            public int ServerId; public string Server; public string Status = "FAIL"; public string Summary = "";
            public DataTable Rows; public string Error;
            public string DetailText => Rows == null ? Error
                : string.Join("\r\n", Rows.Rows.Cast<DataRow>().Select(r => $"{r["Status"],-5} {r["Area"],-14} {r["Detail"]}"));
        }

        static string Script => File.ReadAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Scripts", "HealthCheck.sql"));

        public static Task<Result> RunAsync(int serverId, string server) => Task.Run(() =>
        {
            var res = new Result { ServerId = serverId, Server = server };
            try
            {
                var cs = $"Data Source={server};Initial Catalog=master;Integrated Security=True;Connect Timeout={Db.SettingInt("SqlTimeoutSec", 10) + 5};Application Name=Patch Administration";
                using (var cn = new SqlConnection(cs))
                using (var cmd = new SqlCommand(Script, cn) { CommandTimeout = 120 })
                {
                    cn.Open();
                    var dt = new DataTable();
                    using (var rd = cmd.ExecuteReader()) dt.Load(rd);
                    res.Rows = dt;
                }
                var st = res.Rows.Rows.Cast<DataRow>().Select(r => Convert.ToString(r["Status"])).ToList();
                res.Status = st.Contains("FAIL") ? "FAIL" : st.Contains("WARN") ? "WARN" : "OK";
                var bad = res.Rows.Rows.Cast<DataRow>().Where(r => Convert.ToString(r["Status"]) != "OK")
                              .Select(r => $"{r["Area"]}: {r["Detail"]}").ToList();
                res.Summary = bad.Count == 0 ? "All checks OK" : string.Join("; ", bad.Take(4)) + (bad.Count > 4 ? $" (+{bad.Count - 4} more)" : "");
            }
            catch (Exception ex)
            {
                res.Status = "FAIL";
                res.Error = "Health check could not run: " + ex.Message;
                res.Summary = res.Error;
            }
            if (res.Summary.Length > 1000) res.Summary = res.Summary.Substring(0, 997) + "...";
            return res;
        });

        public static void Save(Result r, string phase = "Manual")
        {
            Db.Exec(@"INSERT patch.HealthCheck (server_id, Phase, Status, Summary, Detail) VALUES (@id, @ph, @st, @sum, @det);
                      UPDATE patch.Server SET HealthStatus = @st, HealthDT = SYSDATETIME(), HealthSummary = @sum WHERE server_id = @id;
                      INSERT patch.CheckLog (server_id, CheckType, Success, Detail) VALUES (@id, 'Health', CASE WHEN @st = 'FAIL' THEN 0 ELSE 1 END, @log);",
                Db.P("@id", r.ServerId), Db.P("@ph", phase), Db.P("@st", r.Status), Db.P("@sum", r.Summary), Db.P("@det", r.DetailText),
                Db.P("@log", $"Health {r.Status}: {r.Summary}\r\n{r.DetailText}"));
        }

        /// <summary>Results window: one row per finding, worst first.</summary>
        public static void Show(IWin32Window owner, List<Result> results)
        {
            var dt = new DataTable();
            foreach (var c in new[] { "Server", "Overall", "Status", "Area", "Detail" }) dt.Columns.Add(c);
            foreach (var r in results.OrderBy(x => x.Status == "FAIL" ? 0 : x.Status == "WARN" ? 1 : 2).ThenBy(x => x.Server))
            {
                if (r.Rows == null) { dt.Rows.Add(r.Server, r.Status, "FAIL", "Connect", r.Error); continue; }
                foreach (DataRow x in r.Rows.Rows) dt.Rows.Add(r.Server, r.Status, x["Status"], x["Area"], x["Detail"]);
            }
            int fail = results.Count(x => x.Status == "FAIL"), warn = results.Count(x => x.Status == "WARN");
            using (var f = new Form
            {
                Text = $"SQL Health Check - {results.Count} server(s): {results.Count - fail - warn} OK, {warn} WARN, {fail} FAIL",
                Icon = frmMain.AppIcon, StartPosition = FormStartPosition.CenterParent, Size = new Size(1000, 520),
                Font = new Font("Microsoft Sans Serif", 8.25f),
            })
            {
                var g = new DataGridView
                {
                    Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false, RowHeadersVisible = false, DataSource = dt,
                    BackgroundColor = SystemColors.Window, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.AllCells,
                    SelectionMode = DataGridViewSelectionMode.FullRowSelect,
                };
                g.CellFormatting += (s, e) =>
                {
                    var name = g.Columns[e.ColumnIndex].Name;
                    if (e.RowIndex < 0 || (name != "Status" && name != "Overall")) return;
                    var v = Convert.ToString(e.Value);
                    if (v == "OK") { e.CellStyle.BackColor = Color.FromArgb(198, 239, 206); e.CellStyle.ForeColor = Color.FromArgb(0, 97, 0); }
                    else if (v == "WARN") { e.CellStyle.BackColor = Color.FromArgb(255, 235, 156); e.CellStyle.ForeColor = Color.FromArgb(156, 87, 0); }
                    else if (v == "FAIL") { e.CellStyle.BackColor = Color.FromArgb(255, 199, 206); e.CellStyle.ForeColor = Color.FromArgb(156, 0, 6); }
                };
                var btns = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, Height = 38, Padding = new Padding(6) };
                var close = new Button { Text = "Close", Width = 90, DialogResult = DialogResult.OK };
                var copy = new Button { Text = "Copy", Width = 90 };
                copy.Click += (s, e) =>
                {
                    var sb = new StringBuilder();
                    foreach (var r in results) { sb.AppendLine($"== {r.Server}  [{r.Status}]"); sb.AppendLine(r.DetailText); sb.AppendLine(); }
                    Clipboard.SetText(sb.ToString());
                };
                btns.Controls.AddRange(new Control[] { close, copy });
                f.Controls.Add(g); f.Controls.Add(btns);
                f.AcceptButton = close;
                f.ShowDialog(owner);
            }
        }
    }
}
