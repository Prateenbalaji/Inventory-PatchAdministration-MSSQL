using System;
using System.Configuration;
using System.Data;
using System.Data.SqlClient;
using System.IO;
using System.Text.RegularExpressions;

namespace PatchAdministration
{
    /// <summary>Data access to the Admin database (same pattern as Inventory Administration: integrated security).</summary>
    internal static class Db
    {
        public static readonly string ProdServer = Setting("ProdAdminServer", "SQLADMIN01");
        public static readonly string TestServer = Setting("TestAdminServer", "SQLADMINTEST01");
        public static readonly string Database = Setting("AdminDatabase", "Admin");

        public static string Server { get; set; } =
            Setting("StartEnvironment", "Prod").Equals("Test", StringComparison.OrdinalIgnoreCase)
                ? Setting("TestAdminServer", "SQLADMINTEST01")
                : Setting("ProdAdminServer", "SQLADMIN01");

        public static bool IsProd => string.Equals(Server, ProdServer, StringComparison.OrdinalIgnoreCase);

        public static string ConnStr =>
            $"Data Source={Server};Initial Catalog={Database};Integrated Security=True;Connect Timeout=15;Application Name=Patch Administration";

        public static string Setting(string key, string def)
        {
            var v = ConfigurationManager.AppSettings[key];
            return string.IsNullOrWhiteSpace(v) ? def : v;
        }

        public static int SettingInt(string key, int def) =>
            int.TryParse(ConfigurationManager.AppSettings[key], out var i) ? i : def;

        public static string CurrentUser => Environment.UserDomainName + "\\" + Environment.UserName;

        static string _adminMachine, _adminFor;
        /// <summary>Windows computer that hosts the Admin DB this app is connected to (e.g. SQLADMIN01-NODE1 behind SQLADMIN01).</summary>
        public static string AdminMachine
        {
            get
            {
                if (_adminFor != Server)
                {
                    try { _adminMachine = Convert.ToString(Scalar("SELECT CAST(SERVERPROPERTY('ComputerNamePhysicalNetBIOS') AS nvarchar(128))")); }
                    catch { _adminMachine = null; }
                    _adminFor = Server;
                }
                return _adminMachine;
            }
        }

        static string MachinePart(string name) => (name ?? "").Split('\\', ',')[0].Split('.')[0].Trim();

        /// <summary>
        /// True when the server / host is the machine that hosts the Admin DB. Patching or rebooting it takes down the
        /// database the runner, its logging, alert mail and paging all depend on (run 6, 11/26/2026) - never from the app.
        /// </summary>
        public static bool IsAdminHost(string serverOrHost)
        {
            var m = MachinePart(serverOrHost);
            if (m == "") return false;
            return m.Equals(MachinePart(Server), StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrEmpty(AdminMachine) && m.Equals(MachinePart(AdminMachine), StringComparison.OrdinalIgnoreCase));
        }

        public static DataTable Query(string sql, params SqlParameter[] ps)
        {
            using (var cn = new SqlConnection(ConnStr))
            using (var cmd = new SqlCommand(sql, cn) { CommandTimeout = 60 })
            {
                if (ps != null) cmd.Parameters.AddRange(ps);
                var dt = new DataTable();
                using (var da = new SqlDataAdapter(cmd)) da.Fill(dt);
                return dt;
            }
        }

        public static object Scalar(string sql, params SqlParameter[] ps)
        {
            using (var cn = new SqlConnection(ConnStr))
            using (var cmd = new SqlCommand(sql, cn) { CommandTimeout = 60 })
            {
                if (ps != null) cmd.Parameters.AddRange(ps);
                cn.Open();
                var o = cmd.ExecuteScalar();
                return o == DBNull.Value ? null : o;
            }
        }

        public static int Exec(string sql, params SqlParameter[] ps)
        {
            using (var cn = new SqlConnection(ConnStr))
            using (var cmd = new SqlCommand(sql, cn) { CommandTimeout = 60 })
            {
                if (ps != null) cmd.Parameters.AddRange(ps);
                cn.Open();
                return cmd.ExecuteNonQuery();
            }
        }

        public static SqlParameter P(string name, object value) =>
            new SqlParameter(name, value ?? DBNull.Value);

        public static bool PatchSchemaExists() =>
            Scalar("SELECT CASE WHEN OBJECT_ID('patch.Server') IS NOT NULL AND OBJECT_ID('patch.Schedule') IS NOT NULL THEN 1 ELSE 0 END") is int i && i == 1;

        /// <summary>True when every table of the current script version exists.</summary>
        public static bool PatchSchemaCurrent() =>
            Scalar("SELECT CASE WHEN OBJECT_ID('patch.PatchTarget') IS NOT NULL AND OBJECT_ID('patch.AGReplicaStatus') IS NOT NULL AND OBJECT_ID('patch.CheckLog') IS NOT NULL AND COL_LENGTH('patch.Server','PatchFileOK') IS NOT NULL AND OBJECT_ID('patch.PatchRunLog') IS NOT NULL AND COL_LENGTH('patch.Server','LastPatchedDT') IS NOT NULL AND COL_LENGTH('patch.Server','RebootPending') IS NOT NULL AND OBJECT_ID('patch.HealthCheck') IS NOT NULL AND COL_LENGTH('patch.PatchRunServer','BackupStatus') IS NOT NULL AND COL_LENGTH('patch.PatchRunServer','BackupStartDT') IS NOT NULL AND COL_LENGTH('patch.PatchRunServer','IntegrityStatus') IS NOT NULL AND OBJECT_ID('patch.PatchRunAG') IS NOT NULL AND OBJECT_ID('patch.AGPreference') IS NOT NULL AND OBJECT_ID('patch.DbHealth') IS NOT NULL AND COL_LENGTH('patch.Server','AppOwnerEmail') IS NOT NULL AND COL_LENGTH('patch.PatchRunServer','OwnerNotifiedDT') IS NOT NULL AND COL_LENGTH('patch.PatchRun','ReportMailTo') IS NOT NULL AND OBJECT_ID('patch.PatchRunNotify') IS NOT NULL AND OBJECT_ID('patch.PageRequest') IS NOT NULL AND COL_LENGTH('patch.PatchRun','MaxParallel') IS NOT NULL THEN 1 ELSE 0 END") is int i && i == 1;

        /// <summary>Runs SQL\01_CreatePatchSchema.sql (split on GO) against the current Admin database.</summary>
        public static void CreatePatchSchema()
        {
            var path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "SQL", "01_CreatePatchSchema.sql");
            var script = File.ReadAllText(path);
            var batches = Regex.Split(script, @"^\s*GO\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase);
            using (var cn = new SqlConnection(ConnStr))
            {
                cn.Open();
                foreach (var b in batches)
                {
                    if (string.IsNullOrWhiteSpace(b)) continue;
                    using (var cmd = new SqlCommand(b, cn) { CommandTimeout = 120 }) cmd.ExecuteNonQuery();
                }
            }
        }

        public static T Get<T>(DataRow r, string col, T def = default)
        {
            if (r == null || !r.Table.Columns.Contains(col) || r[col] == DBNull.Value) return def;
            return (T)r[col];
        }

        public static string Str(DataRow r, string col) =>
            r == null || !r.Table.Columns.Contains(col) || r[col] == DBNull.Value ? "" : Convert.ToString(r[col]);
    }
}
