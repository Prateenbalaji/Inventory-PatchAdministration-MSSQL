using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;

namespace PatchAdministration
{
    internal class AgReplica
    {
        public string AGName, ReplicaServer, Role, AvailabilityMode, FailoverMode, SyncHealth, ConnectedState, Listener;
        public bool IsLocal;
        public int DbCount, DbNotSynced;
        public long? MaxLogSendQueueKB, MaxRedoQueueKB;
    }

    internal class CheckResult
    {
        public int ServerId;
        public string ServerName, Host;
        public DateTime CheckDT = DateTime.Now;
        public bool? DnsOK, PingOK, PortOK, SqlOK;
        public string SqlServerName, SqlVersion, ProductLevel, UpdateLevel, Edition;
        public bool? IsHadrEnabled, IsClustered;
        public DateTime? SqlStartDT;
        public bool AgChecked;
        public string AgError;
        public List<AgReplica> Replicas = new List<AgReplica>();
        public string AGNames, AGRole, AGHealth, Readiness;
        public bool? PatchFileOK;          // null = not checked (no target / not connected)
        public string PatchFileCheck;
        public StringBuilder Log = new StringBuilder();

        public bool Connected => SqlOK == true;
        public string Summary =>
            SqlOK == true ? "OK" :
            DnsOK == false ? "DNS FAIL" :
            PingOK == false && PortOK != true ? "UNREACHABLE" :
            PortOK == false ? "PORT CLOSED" :
            "SQL FAIL";
    }

    /// <summary>Connectivity (DNS / ping / TCP / SQL login) and AlwaysOn AG checks against a target server.</summary>
    internal static class Checks
    {
        static readonly int PingTimeout = Db.SettingInt("PingTimeoutMs", 2000);
        static readonly int PortTimeout = Db.SettingInt("PortTimeoutMs", 3000);
        static readonly int SqlTimeout = Db.SettingInt("SqlTimeoutSec", 10);

        /// <summary>Splits HOST\INST or HOST,PORT into host and (optional) TCP port.</summary>
        public static void ParseServer(string serverName, out string host, out int? port)
        {
            host = serverName.Trim();
            port = null;
            int comma = host.IndexOf(',');
            if (comma >= 0)
            {
                if (int.TryParse(host.Substring(comma + 1).Trim(), out var p)) port = p;
                host = host.Substring(0, comma);
            }
            int slash = host.IndexOf('\\');
            if (slash >= 0) host = host.Substring(0, slash);          // named instance: port is dynamic, SQL login test covers it
            else if (!port.HasValue) port = 1433;
            if (host == "." || host.Equals("(local)", StringComparison.OrdinalIgnoreCase)) host = Environment.MachineName;
        }

        public static string TargetConnStr(string serverName) =>
            $"Data Source={serverName};Initial Catalog=master;Integrated Security=True;Connect Timeout={SqlTimeout};Application Name=Patch Administration";

        public static async Task<CheckResult> RunAsync(int serverId, string serverName, bool checkAg,
                                                       Dictionary<int, PatchTarget> targets = null)
        {
            var r = new CheckResult { ServerId = serverId, ServerName = serverName };
            ParseServer(serverName, out var host, out var port);
            r.Host = host;

            // 1. DNS
            try
            {
                var ips = await Dns.GetHostAddressesAsync(host).ConfigureAwait(false);
                r.DnsOK = ips.Length > 0;
                r.Log.AppendLine($"DNS   : OK  {string.Join(", ", ips.Where(i => i.AddressFamily == AddressFamily.InterNetwork).Select(i => i.ToString()))}");
            }
            catch (Exception ex)
            {
                r.DnsOK = false;
                r.Log.AppendLine("DNS   : FAIL " + ex.Message);
            }

            // 2. Ping
            if (r.DnsOK == true)
            {
                try
                {
                    using (var p = new Ping())
                    {
                        var reply = await p.SendPingAsync(host, PingTimeout).ConfigureAwait(false);
                        r.PingOK = reply.Status == IPStatus.Success;
                        r.Log.AppendLine($"Ping  : {(r.PingOK == true ? "OK  " + reply.RoundtripTime + " ms" : "FAIL " + reply.Status)}");
                    }
                }
                catch (Exception ex)
                {
                    r.PingOK = false;
                    r.Log.AppendLine("Ping  : FAIL " + (ex.InnerException?.Message ?? ex.Message));
                }

                // 3. TCP port
                if (port.HasValue)
                {
                    try
                    {
                        using (var tcp = new TcpClient())
                        {
                            var connect = tcp.ConnectAsync(host, port.Value);
                            var done = await Task.WhenAny(connect, Task.Delay(PortTimeout)).ConfigureAwait(false);
                            r.PortOK = done == connect && !connect.IsFaulted && tcp.Connected;
                        }
                    }
                    catch { r.PortOK = false; }
                    r.Log.AppendLine($"TCP {port}: {(r.PortOK == true ? "OK" : "FAIL")}");
                }
                else r.Log.AppendLine("TCP   : skipped (named instance, dynamic port)");
            }

            // 4. SQL login + server properties
            if (r.DnsOK == true)
            {
                try
                {
                    using (var cn = new SqlConnection(TargetConnStr(serverName)))
                    {
                        await cn.OpenAsync().ConfigureAwait(false);
                        r.SqlOK = true;
                        using (var cmd = new SqlCommand(SqlInfo, cn) { CommandTimeout = 30 })
                        using (var rd = await cmd.ExecuteReaderAsync().ConfigureAwait(false))
                        {
                            if (rd.Read())
                            {
                                r.SqlServerName = S(rd, 0);
                                r.SqlVersion = S(rd, 1);
                                r.ProductLevel = S(rd, 2);
                                r.UpdateLevel = S(rd, 3);
                                r.Edition = S(rd, 4);
                                r.IsHadrEnabled = !rd.IsDBNull(5) && rd.GetInt32(5) == 1;
                                r.IsClustered = !rd.IsDBNull(6) && rd.GetInt32(6) == 1;
                                r.SqlStartDT = rd.IsDBNull(7) ? (DateTime?)null : rd.GetDateTime(7);
                            }
                        }
                        r.Log.AppendLine($"SQL   : OK  {r.SqlServerName}  {r.SqlVersion} {r.ProductLevel} {r.UpdateLevel}  {r.Edition}");
                        r.Log.AppendLine($"        Started {r.SqlStartDT:MM/dd/yyyy HH:mm}  HADR={(r.IsHadrEnabled == true ? "Enabled" : "Disabled")}  FCI={(r.IsClustered == true ? "Yes" : "No")}");

                        await CheckPatchFileAsync(cn, r, targets).ConfigureAwait(false);
                        if (checkAg) await CheckAgAsync(cn, r).ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    r.SqlOK = false;
                    r.Log.AppendLine("SQL   : FAIL " + ex.Message);
                }
            }

            Evaluate(r);
            return r;
        }

        /// <summary>
        /// Asks the target server itself (xp_fileexist, runs as the SQL Server service account) whether it can see
        /// the approved patch file for its version on the patch share.
        /// </summary>
        static async Task CheckPatchFileAsync(SqlConnection cn, CheckResult r, Dictionary<int, PatchTarget> targets)
        {
            if (targets == null) return;
            var v = PatchRepo.ParseBuild(r.SqlVersion);
            if (v == null || !targets.TryGetValue(v.Major, out var t)) { r.Log.AppendLine("Patch : no approved patch set for " + (v == null ? "?" : PatchRepo.MajorName(v.Major))); return; }
            var path = PatchRepo.FullPath(t.TargetFile);
            var cmp = v.CompareTo(t.Build);
            string state = cmp == 0 ? "already on target" : cmp < 0 ? "BEHIND target" : "newer than target";
            try
            {
                string svc = null;
                try
                {
                    using (var cmd = new SqlCommand("SELECT TOP (1) service_account FROM sys.dm_server_services WHERE servicename LIKE 'SQL Server (%'", cn))
                        svc = Convert.ToString(await cmd.ExecuteScalarAsync().ConfigureAwait(false));
                }
                catch { /* older builds */ }
                svc = string.IsNullOrEmpty(svc) ? "SQL service account" : svc;

                var file = await FileExistAsync(cn, path).ConfigureAwait(false);       // (exists, isDir, parentExists)
                if (file.Item1)
                {
                    r.PatchFileOK = true;
                    r.PatchFileCheck = "OK: reachable from server as " + svc + ": " + path;
                }
                else if (file.Item3)
                {
                    r.PatchFileOK = false;
                    r.PatchFileCheck = "FILE MISSING: folder is reachable but the file is not there: " + path;
                }
                else
                {
                    var root = await FileExistAsync(cn, PatchRepo.Root).ConfigureAwait(false);
                    r.PatchFileOK = false;
                    r.PatchFileCheck = root.Item2
                        ? $"NO ACCESS: share {PatchRepo.Root} is reachable, but {svc} has no read on {Path.GetDirectoryName(path)} (a DBA in SQL-DBA running setup can still read it)"
                        : $"NOT REACHABLE: {PatchRepo.Root} cannot be reached from this server as {svc} (network / firewall / DNS)";
                }
            }
            catch (Exception ex)
            {
                r.PatchFileOK = false;
                r.PatchFileCheck = "CHECK FAILED: needs sysadmin for xp_fileexist: " + ex.Message;
            }
            string tag = r.PatchFileOK == true ? "OK  " : (r.PatchFileCheck ?? "").StartsWith("NO ACCESS") ? "WARN " : "FAIL ";
            r.Log.AppendLine($"Patch : {tag}target {PatchRepo.TargetText(t)} - {state}");
            r.Log.AppendLine("        " + r.PatchFileCheck);
        }

        /// <summary>xp_fileexist → (File Exists, File is a Directory, Parent Directory Exists); columns are tinyint.</summary>
        static async Task<Tuple<bool, bool, bool>> FileExistAsync(SqlConnection cn, string path)
        {
            using (var cmd = new SqlCommand("EXEC master.sys.xp_fileexist @p", cn) { CommandTimeout = 30 })
            {
                cmd.Parameters.Add(Db.P("@p", path));
                using (var rd = await cmd.ExecuteReaderAsync().ConfigureAwait(false))
                {
                    if (!rd.Read()) return Tuple.Create(false, false, false);
                    return Tuple.Create(Convert.ToInt32(rd.GetValue(0)) == 1, Convert.ToInt32(rd.GetValue(1)) == 1, Convert.ToInt32(rd.GetValue(2)) == 1);
                }
            }
        }

        static async Task CheckAgAsync(SqlConnection cn, CheckResult r)
        {
            r.AgChecked = true;
            if (r.IsHadrEnabled != true)
            {
                r.Log.AppendLine("AG    : HADR not enabled - standalone instance");
                return;
            }
            try
            {
                using (var cmd = new SqlCommand(AgSql, cn) { CommandTimeout = 60 })
                using (var rd = await cmd.ExecuteReaderAsync().ConfigureAwait(false))
                {
                    while (rd.Read())
                    {
                        r.Replicas.Add(new AgReplica
                        {
                            AGName = S(rd, 0),
                            ReplicaServer = S(rd, 1),
                            Role = S(rd, 2),
                            AvailabilityMode = S(rd, 3),
                            FailoverMode = S(rd, 4),
                            SyncHealth = S(rd, 5),
                            ConnectedState = S(rd, 6),
                            IsLocal = !rd.IsDBNull(7) && Convert.ToInt32(rd.GetValue(7)) == 1,
                            Listener = S(rd, 8),
                            DbCount = rd.IsDBNull(9) ? 0 : rd.GetInt32(9),
                            DbNotSynced = rd.IsDBNull(10) ? 0 : rd.GetInt32(10),
                            MaxLogSendQueueKB = rd.IsDBNull(11) ? (long?)null : Convert.ToInt64(rd.GetValue(11)),
                            MaxRedoQueueKB = rd.IsDBNull(12) ? (long?)null : Convert.ToInt64(rd.GetValue(12)),
                        });
                    }
                }
                foreach (var g in r.Replicas.GroupBy(x => x.AGName))
                {
                    r.Log.AppendLine($"AG    : {g.Key}  listener={g.First().Listener}");
                    foreach (var x in g)
                        r.Log.AppendLine($"        {(x.IsLocal ? "*" : " ")}{x.ReplicaServer,-28} {x.Role,-10} {x.AvailabilityMode,-22} {x.FailoverMode,-10} {x.SyncHealth,-18} DBs not synced: {x.DbNotSynced}/{x.DbCount}");
                }
                if (r.Replicas.Count == 0) r.Log.AppendLine("AG    : HADR enabled but no availability groups");
            }
            catch (Exception ex)
            {
                r.AgError = ex.Message;
                r.Log.AppendLine("AG    : FAIL " + ex.Message);
            }
        }

        /// <summary>Derives AG summary and patch readiness.</summary>
        static void Evaluate(CheckResult r)
        {
            if (r.SqlOK != true)
            {
                r.Readiness = "UNREACHABLE - fix connectivity first";
                return;
            }
            if (!r.AgChecked) { r.Readiness = null; return; }   // leave existing AG data untouched
            if (r.AgError != null) { r.Readiness = "AG CHECK FAILED"; r.AGHealth = "UNKNOWN"; return; }
            if (r.Replicas.Count == 0)
            {
                r.AGNames = ""; r.AGRole = "STANDALONE"; r.AGHealth = "";
                r.Readiness = "STANDALONE - OK to patch";
                return;
            }
            var local = r.Replicas.Where(x => x.IsLocal).ToList();
            r.AGNames = string.Join(", ", r.Replicas.Select(x => x.AGName).Distinct());
            r.AGRole = string.Join("/", local.Select(x => x.Role).Distinct());

            bool notHealthy = r.Replicas.Any(x => x.SyncHealth == "NOT_HEALTHY");
            bool partial = r.Replicas.Any(x => x.SyncHealth == "PARTIALLY_HEALTHY" || x.ConnectedState == "DISCONNECTED");
            bool notSynced = local.Any(x => x.DbNotSynced > 0);
            r.AGHealth = notHealthy ? "NOT_HEALTHY" : partial || notSynced ? "PARTIALLY_HEALTHY" : "HEALTHY";

            if (notHealthy || partial || notSynced)
                r.Readiness = "AG NOT HEALTHY - investigate before patching";
            else if (local.Any(x => x.Role == "PRIMARY"))
            {
                bool syncPartner = r.Replicas.Any(x => !x.IsLocal && x.AvailabilityMode == "SYNCHRONOUS_COMMIT" && x.SyncHealth == "HEALTHY");
                r.Readiness = syncPartner
                    ? "PRIMARY - patch secondaries first, then fail over"
                    : "PRIMARY - no healthy sync secondary, outage required";
            }
            else if (local.All(x => x.Role == "SECONDARY"))
                r.Readiness = "SECONDARY - OK to patch";
            else
                r.Readiness = "AG role " + r.AGRole + " - review";
        }

        static string S(SqlDataReader rd, int i) => rd.IsDBNull(i) ? null : Convert.ToString(rd.GetValue(i));

        const string SqlInfo = @"
SELECT  CAST(@@SERVERNAME AS nvarchar(256)),
        CAST(SERVERPROPERTY('ProductVersion')     AS nvarchar(50)),
        CAST(SERVERPROPERTY('ProductLevel')       AS nvarchar(50)),
        CAST(SERVERPROPERTY('ProductUpdateLevel') AS nvarchar(50)),
        CAST(SERVERPROPERTY('Edition')            AS nvarchar(128)),
        CAST(ISNULL(SERVERPROPERTY('IsHadrEnabled'),0) AS int),
        CAST(ISNULL(SERVERPROPERTY('IsClustered'),0)   AS int),
        (SELECT sqlserver_start_time FROM sys.dm_os_sys_info);";

        // availability_mode: 0 = async (SYNCHRONIZING is normal), 1 = sync (must be SYNCHRONIZED)
        const string AgSql = @"
SELECT  ag.name,
        ar.replica_server_name,
        ISNULL(ars.role_desc, 'UNKNOWN'),
        ar.availability_mode_desc,
        ar.failover_mode_desc,
        ISNULL(ars.synchronization_health_desc, 'UNKNOWN'),
        ISNULL(ars.connected_state_desc, ''),
        CAST(ISNULL(ars.is_local, 0) AS int),
        (SELECT TOP (1) l.dns_name FROM sys.availability_group_listeners l WHERE l.group_id = ag.group_id),
        (SELECT COUNT(*) FROM sys.dm_hadr_database_replica_states d WHERE d.replica_id = ar.replica_id),
        (SELECT COUNT(*) FROM sys.dm_hadr_database_replica_states d
          WHERE d.replica_id = ar.replica_id
            AND d.synchronization_state_desc <> 'SYNCHRONIZED'
            AND NOT (ar.availability_mode = 0 AND d.synchronization_state_desc = 'SYNCHRONIZING')),
        (SELECT MAX(d.log_send_queue_size) FROM sys.dm_hadr_database_replica_states d WHERE d.replica_id = ar.replica_id),
        (SELECT MAX(d.redo_queue_size)     FROM sys.dm_hadr_database_replica_states d WHERE d.replica_id = ar.replica_id)
FROM    sys.availability_groups ag
JOIN    sys.availability_replicas ar ON ar.group_id = ag.group_id
LEFT JOIN sys.dm_hadr_availability_replica_states ars ON ars.replica_id = ar.replica_id
ORDER BY ag.name, CASE WHEN ars.role_desc = 'PRIMARY' THEN 0 ELSE 1 END, ar.replica_server_name;";

        /// <summary>Writes a check result back to patch.Server / patch.AGReplicaStatus / patch.CheckLog.</summary>
        public static void Save(CheckResult r)
        {
            var sb = new StringBuilder(@"
UPDATE patch.Server SET
    LastCheckDT = @dt, DnsOK = @dns, PingOK = @ping, PortOK = @port, SqlOK = @sql, CheckMessage = @msg,
    SqlServerName = COALESCE(@sqlName, SqlServerName), SqlVersion = COALESCE(@ver, SqlVersion),
    ProductLevel = COALESCE(@lvl, ProductLevel), UpdateLevel = CASE WHEN @sql = 1 THEN @upd ELSE UpdateLevel END,
    Edition = COALESCE(@ed, Edition), IsHadrEnabled = COALESCE(@hadr, IsHadrEnabled),
    IsClustered = COALESCE(@clu, IsClustered), SqlStartDT = COALESCE(@start, SqlStartDT)");
            if (r.AgChecked && r.AgError == null)
                sb.Append(", AGNames = @agn, AGRole = @agr, AGHealth = @agh");
            if (r.Readiness != null)
                sb.Append(", PatchReadiness = @ready");
            if (r.SqlOK == true)
                sb.Append(", PatchFileOK = @pfok, PatchFileCheck = @pfmsg");
            sb.Append(" WHERE server_id = @id;");

            using (var cn = new SqlConnection(Db.ConnStr))
            {
                cn.Open();
                using (var tx = cn.BeginTransaction())
                {
                    using (var cmd = new SqlCommand(sb.ToString(), cn, tx))
                    {
                        cmd.Parameters.AddRange(new[]
                        {
                            Db.P("@id", r.ServerId), Db.P("@dt", r.CheckDT), Db.P("@dns", r.DnsOK), Db.P("@ping", r.PingOK),
                            Db.P("@port", r.PortOK), Db.P("@sql", r.SqlOK), Db.P("@msg", Trunc(r.Log.ToString(), 4000)),
                            Db.P("@sqlName", r.SqlServerName), Db.P("@ver", r.SqlVersion), Db.P("@lvl", r.ProductLevel),
                            Db.P("@upd", r.UpdateLevel), Db.P("@ed", r.Edition), Db.P("@hadr", r.IsHadrEnabled),
                            Db.P("@clu", r.IsClustered), Db.P("@start", r.SqlStartDT), Db.P("@agn", r.AGNames),
                            Db.P("@agr", r.AGRole), Db.P("@agh", r.AGHealth), Db.P("@ready", r.Readiness),
                            Db.P("@pfok", r.PatchFileOK), Db.P("@pfmsg", r.PatchFileCheck),
                        });
                        cmd.ExecuteNonQuery();
                    }

                    if (r.AgChecked && r.AgError == null)
                    {
                        using (var del = new SqlCommand("DELETE patch.AGReplicaStatus WHERE server_id = @id", cn, tx))
                        {
                            del.Parameters.Add(Db.P("@id", r.ServerId));
                            del.ExecuteNonQuery();
                        }
                        foreach (var x in r.Replicas)
                        {
                            using (var ins = new SqlCommand(@"INSERT patch.AGReplicaStatus
 (server_id, CheckDT, AGName, ReplicaServer, Role, AvailabilityMode, FailoverMode, SyncHealth, ConnectedState, Listener, IsLocal, DbCount, DbNotSynced, MaxLogSendQueueKB, MaxRedoQueueKB)
 VALUES (@id, @dt, @ag, @rep, @role, @am, @fm, @sh, @cs, @lis, @loc, @dbc, @dbn, @lsq, @rq)", cn, tx))
                            {
                                ins.Parameters.AddRange(new[]
                                {
                                    Db.P("@id", r.ServerId), Db.P("@dt", r.CheckDT), Db.P("@ag", x.AGName), Db.P("@rep", x.ReplicaServer),
                                    Db.P("@role", x.Role), Db.P("@am", x.AvailabilityMode), Db.P("@fm", x.FailoverMode),
                                    Db.P("@sh", x.SyncHealth), Db.P("@cs", x.ConnectedState), Db.P("@lis", x.Listener),
                                    Db.P("@loc", x.IsLocal), Db.P("@dbc", x.DbCount), Db.P("@dbn", x.DbNotSynced),
                                    Db.P("@lsq", x.MaxLogSendQueueKB), Db.P("@rq", x.MaxRedoQueueKB),
                                });
                                ins.ExecuteNonQuery();
                            }
                        }
                    }

                    using (var log = new SqlCommand("INSERT patch.CheckLog (server_id, CheckDT, CheckType, Success, Detail) VALUES (@id, @dt, @t, @ok, @d)", cn, tx))
                    {
                        bool ok = r.SqlOK == true && (!r.AgChecked || (r.AgError == null && (r.AGHealth == "HEALTHY" || r.AGHealth == "")));
                        log.Parameters.AddRange(new[]
                        {
                            Db.P("@id", r.ServerId), Db.P("@dt", r.CheckDT), Db.P("@t", r.AgChecked ? "Connectivity+AG" : "Connectivity"),
                            Db.P("@ok", ok), Db.P("@d", r.Log.ToString()),
                        });
                        log.ExecuteNonQuery();
                    }
                    tx.Commit();
                }
            }
        }

        static string Trunc(string s, int n) => s == null || s.Length <= n ? s : s.Substring(0, n);
    }
}
