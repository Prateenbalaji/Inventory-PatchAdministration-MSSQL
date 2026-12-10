using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;

namespace PatchAdministration
{
    /// <summary>AlwaysOn groups as last seen by the connectivity/AG checks (patch.AGReplicaStatus), mapped to patch.Server rows.</summary>
    internal static class AgPairs
    {
        public class Ag
        {
            public string Name;
            public string Primary = "";                                         // replica name, "" if unknown
            public readonly List<string> Replicas = new List<string>();
            public readonly Dictionary<string, string> Mode = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public readonly Dictionary<string, int> ServerId = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase); // replica -> patch.Server
            public string Text => $"{Name}: " + string.Join(", ", Replicas.Select(r => r + (r.Equals(Primary, StringComparison.OrdinalIgnoreCase) ? " (primary)" : "")));
        }

        /// <summary>All AGs from the latest AG snapshot of every server.</summary>
        public static Dictionary<string, Ag> Load()
        {
            var ags = new Dictionary<string, Ag>(StringComparer.OrdinalIgnoreCase);
            var snap = Db.Query(@"
SELECT a.AGName, a.ReplicaServer, a.Role, a.AvailabilityMode, a.CheckDT
FROM patch.AGReplicaStatus a
WHERE a.CheckDT = (SELECT MAX(x.CheckDT) FROM patch.AGReplicaStatus x WHERE x.server_id = a.server_id)
ORDER BY a.CheckDT");
            var servers = Db.Query("SELECT server_id, ServerName, SqlServerName FROM patch.Server WHERE Inactive = 0");
            foreach (DataRow r in snap.Rows)
            {
                var name = Db.Str(r, "AGName"); var rep = Db.Str(r, "ReplicaServer");
                if (!ags.TryGetValue(name, out var ag)) ags[name] = ag = new Ag { Name = name };
                if (!ag.Replicas.Contains(rep, StringComparer.OrdinalIgnoreCase)) ag.Replicas.Add(rep);
                if (Db.Str(r, "AvailabilityMode") != "") ag.Mode[rep] = Db.Str(r, "AvailabilityMode");
                if (Db.Str(r, "Role") == "PRIMARY") ag.Primary = rep;            // newest snapshot wins (ORDER BY CheckDT)
                foreach (DataRow s in servers.Rows)
                    if (Same(rep, Db.Str(s, "ServerName")) || Same(rep, Db.Str(s, "SqlServerName")))
                        ag.ServerId[rep] = Convert.ToInt32(s["server_id"]);
            }
            foreach (var ag in ags.Values) ag.Replicas.Sort(StringComparer.OrdinalIgnoreCase);
            return ags;
        }

        static bool Same(string replica, string server)
        {
            if (string.IsNullOrEmpty(server)) return false;
            if (replica.Equals(server, StringComparison.OrdinalIgnoreCase)) return true;
            // SQLTEST01.test.contoso.local\INST01 vs SQLTEST01\INST01
            string Norm(string n) { var p = n.Split('\\'); return p[0].Split('.')[0] + (p.Length > 1 ? "\\" + p[1] : ""); }
            return Norm(replica).Equals(Norm(server), StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>AGs a server takes part in.</summary>
        public static List<Ag> Of(Dictionary<string, Ag> ags, int serverId) =>
            ags.Values.Where(a => a.ServerId.Values.Contains(serverId)).ToList();

        /// <summary>Remembered "keep primary on" per AG: null = original primary, "" = leave where it ends up, else replica.</summary>
        public static string Preference(string ag)
        {
            var dt = Db.Query("SELECT KeepPrimary FROM patch.AGPreference WHERE AGName = @a", Db.P("@a", ag));
            if (dt.Rows.Count == 0) return null;
            return dt.Rows[0]["KeepPrimary"] == DBNull.Value ? null : Convert.ToString(dt.Rows[0]["KeepPrimary"]);
        }

        public static void SavePreference(string ag, string keep)
        {
            Db.Exec(@"MERGE patch.AGPreference AS t USING (SELECT @a AS AGName) s ON t.AGName = s.AGName
                      WHEN MATCHED THEN UPDATE SET KeepPrimary = @k, ModifiedBy = SUSER_SNAME(), ModifiedDT = SYSDATETIME()
                      WHEN NOT MATCHED THEN INSERT (AGName, KeepPrimary) VALUES (@a, @k);", Db.P("@a", ag), Db.P("@k", keep));
        }
    }
}
