using System;
using System.Data.SqlClient;
using System.Threading.Tasks;

namespace PatchAdministration
{
    /// <summary>
    /// How long a full copy-only backup of a server's databases (ad hoc job to the NAS) will take:
    /// size = last full backup size per database (else allocated data file size);
    /// speed = this server's own past DISK full backups (MB/s), else App.config BackupMBps.
    /// Rubrik (virtual device) backups are ignored for the speed: they are snapshots and finish in seconds.
    /// </summary>
    internal static class BackupEstimate
    {
        public class Result
        {
            public string Server;
            public double SizeGB;
            public double MBps;
            public string SpeedBasis = "";
            public int Minutes;          // estimated backup time
            public string Error;
            public string Text => Error != null ? "estimate failed" : $"{SizeGB:0.#} GB ~ {Minutes} min";
        }

        const string Sql = @"
SET NOCOUNT ON;
SELECT
  SizeMB = ISNULL(SUM(COALESCE(lb.MB, fs.MB)), 0)
FROM sys.databases d
OUTER APPLY (SELECT TOP (1) b.backup_size / 1048576.0 AS MB FROM msdb.dbo.backupset b
             WHERE b.database_name = d.name AND b.type = 'D' ORDER BY b.backup_finish_date DESC) lb
OUTER APPLY (SELECT SUM(CAST(f.size AS bigint)) * 8 / 1024.0 AS MB FROM sys.master_files f
             WHERE f.database_id = d.database_id AND f.type = 0) fs
WHERE d.database_id <> 2 AND d.state_desc = 'ONLINE' AND d.source_database_id IS NULL;

SELECT MBps = SUM(b.backup_size / 1048576.0) / NULLIF(SUM(DATEDIFF(SECOND, b.backup_start_date, b.backup_finish_date)), 0),
       N = COUNT(*)
FROM msdb.dbo.backupset b
WHERE b.type = 'D' AND b.backup_finish_date > DATEADD(DAY, -90, GETDATE())
  AND b.backup_size > 500 * 1048576.0
  AND DATEDIFF(SECOND, b.backup_start_date, b.backup_finish_date) >= 30
  AND EXISTS (SELECT 1 FROM msdb.dbo.backupmediafamily f WHERE f.media_set_id = b.media_set_id AND f.device_type = 2);";

        public static Task<Result> RunAsync(string server) => Task.Run(() =>
        {
            var r = new Result { Server = server };
            try
            {
                using (var cn = new SqlConnection($"Data Source={server};Initial Catalog=master;Integrated Security=True;Connect Timeout=10;Application Name=Patch Administration"))
                using (var cmd = new SqlCommand(Sql, cn) { CommandTimeout = 60 })
                {
                    cn.Open();
                    using (var rd = cmd.ExecuteReader())
                    {
                        rd.Read(); var mb = Convert.ToDouble(rd.GetValue(0));
                        rd.NextResult(); rd.Read();
                        var mbps = rd.IsDBNull(0) ? 0 : Convert.ToDouble(rd.GetValue(0));
                        var n = rd.GetInt32(1);
                        r.SizeGB = mb / 1024.0;
                        if (mbps > 1 && n > 0) { r.MBps = mbps; r.SpeedBasis = $"{mbps:0} MB/s from {n} past disk backup(s)"; }
                        else { r.MBps = Db.SettingInt("BackupMBps", 100); r.SpeedBasis = $"{r.MBps:0} MB/s default (no past disk backups)"; }
                        r.Minutes = Math.Max(1, (int)Math.Ceiling(mb / r.MBps / 60.0));
                    }
                }
            }
            catch (Exception ex) { r.Error = ex.Message; }
            return r;
        });

        /// <summary>Lead time before the window: at least <paramref name="minLead"/>, else estimate x 1.5, rounded up to 5 minutes.</summary>
        public static int LeadMinutes(Result est, int minLead)
        {
            if (est == null || est.Error != null) return minLead;
            var lead = (int)Math.Ceiling(est.Minutes * 1.5 / 5.0) * 5;
            return Math.Max(minLead, lead);
        }
    }
}
