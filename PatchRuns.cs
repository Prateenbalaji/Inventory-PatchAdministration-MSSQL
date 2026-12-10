using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace PatchAdministration
{
    /// <summary>Creates patch runs and starts PatchRunner.ps1 now or via a Windows scheduled task on this PC.</summary>
    internal static class PatchRuns
    {
        static string AppData => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PatchAdministration");

        /// <summary>Copy of the runner outside bin\ so scheduled tasks keep working after rebuilds.</summary>
        static string RunnerPath()
        {
            var src = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Scripts");
            Directory.CreateDirectory(AppData);
            File.Copy(Path.Combine(src, "HealthCheck.sql"), Path.Combine(AppData, "HealthCheck.sql"), true);   // runner reads it from its own folder
            File.Copy(Path.Combine(src, "RunReport.ps1"), Path.Combine(AppData, "RunReport.ps1"), true);       // end-of-run HTML summary mail
            File.Copy(Path.Combine(src, "AppOwnerNotice.ps1"), Path.Combine(AppData, "AppOwnerNotice.ps1"), true);   // end-of-run app owner mails
            var dst = Path.Combine(AppData, "PatchRunner.ps1");
            File.Copy(Path.Combine(src, "PatchRunner.ps1"), dst, true);
            return dst;
        }

        static string RunnerArgs(int runId)
        {
            var cred = CredFile(runId);
            return $"-NoProfile -File \"{RunnerPath()}\" -RunId {runId} -AdminServer \"{Db.Server}\" -AdminDb \"{Db.Database}\" -Repository \"{PatchRepo.Root}\"" +
                   (File.Exists(cred) ? $" -CredentialFile \"{cred}\"" : "") +
                   (NoCopyFallback ? " -NoCopyFallback" : "") +
                   $" -AlertMailTo \"{Db.Setting("AlertMailTo", "sql-alerts@example.com")}\" -MailProfile \"{Db.Setting("AlertMailProfile", "DBA_Mail_Profile")}\"" +
                   $" -PageJob \"{Db.Setting("PageDbaJob", "Page DBA")}\" -AdHocJob \"{AdHocJob}\"" +
                   $" -BackupTimeoutMin {Db.SettingInt("BackupTimeoutMin", 240)}" +
                   $" -SystemBackupDirectory \"{Db.Setting("SystemBackupDirectory", @"\\fileserver\sql-backup")}\"" +
                   $" -HealthSettleMin {Db.SettingInt("HealthSettleMin", 10)}" +
                   $" -AppOwnerCc \"{Q(AppOwnerCc)}\" -AppOwnerDbaContact \"{Q(AppOwnerDbaContact)}\"" +
                   (AutoSendReport ? $" -ReportMailTo \"{ReportMailTo}\"" : "");
        }

        /// <summary>true = the runner also mails the summary by itself at the end of every run; false = only the Send Summary Report button.</summary>
        public static bool AutoSendReport => string.Equals(Db.Setting("AutoSendRunReport", "false"), "true", StringComparison.OrdinalIgnoreCase);

        /// <summary>Default recipients of the HTML summary report.</summary>
        public static string ReportMailTo => Db.Setting("RunReportMailTo", Db.Setting("AlertMailTo", "sql-alerts@example.com"));

        /// <summary>Runs a script from bin\Scripts hidden; returns stdout, throws with stderr on failure.</summary>
        public static string RunScript(string name, string args)
        {
            var script = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Scripts", name);
            var psi = new System.Diagnostics.ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -File \"{script}\" {args}")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            using (var p = System.Diagnostics.Process.Start(psi))
            {
                var outTask = p.StandardOutput.ReadToEndAsync();
                var err = p.StandardError.ReadToEnd();
                p.WaitForExit();
                var output = outTask.Result;
                if (p.ExitCode != 0 || (output.Trim() == "" && !string.IsNullOrWhiteSpace(err)))   // warnings on stderr alone are not a failure
                {
                    var msg = (string.IsNullOrWhiteSpace(err) ? output : err).Trim();
                    // PowerShell error records: keep the message, drop the "At line:..." position info
                    var cut = msg.IndexOf("\r\nAt ", StringComparison.Ordinal);
                    if (cut < 0) cut = msg.IndexOf("\nAt ", StringComparison.Ordinal);
                    if (cut > 0) msg = msg.Substring(0, cut);
                    var colon = msg.IndexOf(" : ", StringComparison.Ordinal);
                    if (colon > 0 && msg.Substring(0, colon).EndsWith(".ps1", StringComparison.OrdinalIgnoreCase)) msg = msg.Substring(colon + 3);
                    throw new Exception(msg);
                }
                return output.Trim();
            }
        }

        static string Q(string s) => (s ?? "").Replace("\"", "'");

        /// <summary>One application's owners, mailed by the runner once that application's servers are patched.</summary>
        public sealed class OwnerNotify
        {
            public string Application, MailTo;
            public List<int> ServerIds = new List<int>();
        }

        /// <summary>Remembers the owner addresses on every server of the application (prefilled next time).</summary>
        public static void SaveOwnerEmails(IEnumerable<int> serverIds, string mailTo)
        {
            foreach (var id in serverIds)
                Db.Exec("UPDATE patch.Server SET AppOwnerEmail = @m WHERE server_id = @s", Db.P("@m", string.IsNullOrWhiteSpace(mailTo) ? null : mailTo.Trim()), Db.P("@s", id));
        }

        public static string AppOwnerCc => Db.Setting("AppOwnerCc", "sql-alerts@example.com");
        public static string AppOwnerDbaContact => Db.Setting("AppOwnerDbaContact", "page the on-call DBA, or email sql-dba@example.com");

        /// <summary>App-owner "patched, all databases online" mail (Scripts\AppOwnerNotice.ps1). mailTo null = preview only. Returns the subject.</summary>
        public static string AppOwnerNotice(int runId, IEnumerable<int> runServerIds, string outFile, string mailTo = null, string cc = null)
        {
            var args = $"-RunId {runId} -AdminServer \"{Db.Server}\" -AdminDb \"{Db.Database}\" -RunServerIds \"{string.Join(",", runServerIds)}\"" +
                       $" -MailProfile \"{Q(Db.Setting("AlertMailProfile", "DBA_Mail_Profile"))}\" -DbaContact \"{Q(AppOwnerDbaContact)}\"" +
                       (string.IsNullOrEmpty(outFile) ? "" : $" -OutFile \"{outFile}\"") +
                       (string.IsNullOrWhiteSpace(mailTo) ? "" : $" -MailTo \"{Q(mailTo.Trim())}\"") +
                       (string.IsNullOrWhiteSpace(cc) ? "" : $" -Cc \"{Q(cc.Trim())}\" -ReplyTo \"{Q(cc.Trim())}\"");
            return RunScript("AppOwnerNotice.ps1", args);
        }

        /// <summary>Builds the HTML summary of a run (Scripts\RunReport.ps1); mails it when mailTo is given. Returns the subject line.</summary>
        public static string Report(int runId, string outFile, string mailTo = null)
        {
            var script = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Scripts", "RunReport.ps1");
            var args = $"-NoProfile -ExecutionPolicy Bypass -File \"{script}\" -SubjectOnly -RunId {runId} -AdminServer \"{Db.Server}\" -AdminDb \"{Db.Database}\"" +
                       $" -MailProfile \"{Db.Setting("AlertMailProfile", "DBA_Mail_Profile")}\"" +
                       (string.IsNullOrEmpty(outFile) ? "" : $" -OutFile \"{outFile}\"") +
                       (string.IsNullOrWhiteSpace(mailTo) ? "" : $" -MailTo \"{mailTo.Trim()}\"");
            var psi = new System.Diagnostics.ProcessStartInfo("powershell.exe", args)
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            using (var p = System.Diagnostics.Process.Start(psi))
            {
                var outTask = p.StandardOutput.ReadToEndAsync();
                var err = p.StandardError.ReadToEnd();
                p.WaitForExit();
                var output = outTask.Result;
                if (p.ExitCode != 0 || output.Trim() == "")      // warnings on stderr alone are not a failure
                    throw new Exception("Run report failed: " + (string.IsNullOrWhiteSpace(err) ? output : err).Trim());
                return output.Trim();
            }
        }

        public static string AdHocJob => Db.Setting("AdHocBackupJob", "DBA - Backup - Ad hoc");
        const string Operators = "@failureOperator = 'DBA SQL Alerts', @successOperator = 'DBA SQL Alerts'";

        /// <summary>
        /// Scheduled runs: puts the pre-patch backup job on every server of the run as an Inventory One-time target job
        /// (app.sp_iTargetJob / sp_uTargetJob, like the Inventory app) at <paramref name="backupAt"/>. The DBA box's
        /// 'Start Target Jobs' starts it then; the runner checks it at patch time. Returns one line per problem.
        /// </summary>
        /// <summary>Stores each server's backup estimate on the run (the runner uses it to size its backup timeout).</summary>
        public static void SaveEstimates(int runId, IDictionary<int, BackupEstimate.Result> estimates)
        {
            if (estimates == null) return;
            foreach (var kv in estimates.Where(k => k.Value != null && k.Value.Error == null))
                Db.Exec("UPDATE patch.PatchRunServer SET BackupEstMin = @m, BackupSizeGB = @g WHERE run_id = @r AND server_id = @s",
                        Db.P("@m", kv.Value.Minutes), Db.P("@g", Math.Round((decimal)kv.Value.SizeGB, 1)), Db.P("@r", runId), Db.P("@s", kv.Key));
        }

        public static List<string> ScheduleBackups(int runId, string method, DateTime window, int minLead, IDictionary<int, BackupEstimate.Result> estimates)
        {
            var problems = new List<string>();
            var job = AdHocJob;
            var mj = Db.Scalar("SELECT master_job_id FROM dbo.tb_MasterJob WHERE name = @n", Db.P("@n", job));
            if (mj == null) { problems.Add($"Master job '{job}' not found in dbo.tb_MasterJob - no backups scheduled"); return problems; }
            // never in the past: at least 2 whole minutes from now (DBA box clock)
            var minAt = (DateTime)Db.Scalar("SELECT CAST(DATEADD(MINUTE, 2, DATEADD(MINUTE, DATEDIFF(MINUTE, 0, GETDATE()), 0)) AS smalldatetime)");

            var servers = Db.Query(@"SELECT rs.run_server_id, rs.server_id, rs.ServerName, s.SqlServerName, s.instance_id
                                     FROM patch.PatchRunServer rs JOIN patch.Server s ON s.server_id = rs.server_id WHERE rs.run_id = @r", Db.P("@r", runId));
            foreach (DataRow r in servers.Rows)
            {
                var name = Db.Str(r, "ServerName");
                BackupEstimate.Result est = null;
                estimates?.TryGetValue(Convert.ToInt32(r["server_id"]), out est);
                // ad hoc copies scale with size -> estimate x 1.5 (at least minLead)
                var lead = BackupEstimate.LeadMinutes(est, minLead);
                var backupAt = window.AddMinutes(-lead);
                var at = new DateTime(backupAt.Year, backupAt.Month, backupAt.Day, backupAt.Hour, backupAt.Minute, 0);
                if (at < minAt)
                {
                    at = minAt;
                    if (est != null && est.Error == null && at.AddMinutes(est.Minutes) > window)
                        problems.Add($"{name}: backup (~{est.Minutes} min) cannot finish before the window - the patch will wait for it");
                }
                try
                {
                    var sqlName = Db.Str(r, "SqlServerName") != "" ? Db.Str(r, "SqlServerName") : name;
                    var inst = Db.Scalar("SELECT TOP (1) instance_id FROM dbo.tb_Instance WHERE [@@servername] = @n AND ignore = 0", Db.P("@n", sqlName))
                               ?? (r["instance_id"] == DBNull.Value ? null : r["instance_id"]);
                    if (inst == null) { problems.Add($"{name}: not found in Inventory (tb_Instance) - its backup will FAIL and it won't be patched"); continue; }
                    var existing = Db.Scalar("SELECT CAST(ignore AS int) FROM dbo.tb_TargetJobSchedule WHERE master_job_id = @m AND instance_id = @i",
                                             Db.P("@m", mj), Db.P("@i", inst));
                    if (existing == null || Convert.ToInt32(existing) == 1)
                        Db.Exec($"EXEC app.sp_iTargetJob @master_job_id = @m, @instance_id = @i, @frequency_id = 7, @startDT = @dt, @interval = NULL, @endDate = NULL, @endTime = NULL, {Operators}",
                                Db.P("@m", mj), Db.P("@i", inst), Db.P("@dt", at));
                    else
                        Db.Exec($"EXEC app.sp_uTargetJob @master_job_id = @m, @instance_id = @i, @frequency_id = 7, @startDT = @dt, @interval = NULL, @endDate = NULL, @endTime = NULL, {Operators}, @isEnabled = 1",
                                Db.P("@m", mj), Db.P("@i", inst), Db.P("@dt", at));
                    Db.Exec(@"UPDATE patch.PatchRunServer SET BackupStartDT = @dt, BackupJob = @j, inventory_instance_id = @i,
                                     BackupStatus = 'Scheduled ' + FORMAT(@dt, 'ddd HH:mm') + ' (' + @m + ')' WHERE run_server_id = @id",
                            Db.P("@dt", at), Db.P("@j", job), Db.P("@i", inst), Db.P("@m", method + ", " + lead + " min lead"), Db.P("@id", r["run_server_id"]));
                }
                catch (Exception ex) { problems.Add($"{name}: could not schedule '{job}' - {ex.Message}"); }
            }
            return problems;
        }

        /// <summary>Disables the run's not-yet-started backup target jobs (Inventory One-time rows) when the run is cancelled.</summary>
        static void UnscheduleBackups(int runId)
        {
            var rows = Db.Query(@"SELECT rs.BackupStartDT, rs.inventory_instance_id, mj.master_job_id
                                  FROM patch.PatchRunServer rs JOIN dbo.tb_MasterJob mj ON mj.name = rs.BackupJob
                                  WHERE rs.run_id = @r AND rs.BackupStartDT > GETDATE() AND rs.inventory_instance_id IS NOT NULL", Db.P("@r", runId));
            foreach (DataRow r in rows.Rows)
            {
                // only if the Inventory row still points at OUR backup time (another run / a DBA may have rescheduled it)
                var cur = Db.Scalar("SELECT startDT FROM dbo.tb_TargetJobSchedule WHERE master_job_id = @m AND instance_id = @i AND ignore = 0",
                                    Db.P("@m", r["master_job_id"]), Db.P("@i", r["inventory_instance_id"]));
                if (cur == null || Convert.ToDateTime(cur) != Convert.ToDateTime(r["BackupStartDT"])) continue;
                Db.Exec($"EXEC app.sp_uTargetJob @master_job_id = @m, @instance_id = @i, @frequency_id = 7, @startDT = @dt, @interval = NULL, @endDate = NULL, @endTime = NULL, {Operators}, @isEnabled = 0",
                        Db.P("@m", r["master_job_id"]), Db.P("@i", r["inventory_instance_id"]), Db.P("@dt", r["BackupStartDT"]));
            }
            Db.Exec("UPDATE patch.PatchRunServer SET BackupStatus = 'Cancelled' WHERE run_id = @r AND BackupStartDT > GETDATE()", Db.P("@r", runId));
        }

        public static string CredFile(int runId) => Path.Combine(AppData, $"cred_run_{runId}.dat");
        public static string PendingCredFile => Path.Combine(AppData, "cred_pending.dat");
        public static bool NoCopyFallback => Db.Setting("CopyFallback", "true").Equals("false", StringComparison.OrdinalIgnoreCase);

        public static void CopyCredential(string from, int runId)
        {
            if (File.Exists(from)) File.Copy(from, CredFile(runId), true);
        }

        /// <summary>Inserts the run and its servers (ordered by patch group / order / name). Returns run_id.</summary>
        public static int Create(IList<DataRow> servers, Dictionary<int, PatchTarget> targets, DateTime? scheduled, bool allowRestart, bool allowPrimary,
                                 string backupMethod = "None", string alertMode = "None", int? backupLeadMin = null, bool integrityCheck = false,
                                 bool agFailover = false, IDictionary<string, Tuple<string, string>> agKeep = null,   // AG -> (original primary, keep primary or "")
                                 string reportMailTo = null, IEnumerable<OwnerNotify> notify = null, int maxParallel = 1)
        {
            using (var cn = new SqlConnection(Db.ConnStr))
            {
                cn.Open();
                using (var tx = cn.BeginTransaction())
                {
                    int runId;
                    using (var cmd = new SqlCommand(@"INSERT patch.PatchRun (ScheduledDT, AllowRestart, AllowPrimary, CreatedBy, BackupMethod, AlertMode, BackupLeadMin, IntegrityCheck, AgFailover)
                                                      OUTPUT inserted.run_id VALUES (@dt, @rs, @pr, @u, @bk, @al, @lead, @ic, @ag)", cn, tx))
                    {
                        cmd.Parameters.AddRange(new[] { Db.P("@dt", scheduled), Db.P("@rs", allowRestart), Db.P("@pr", allowPrimary), Db.P("@u", Db.CurrentUser),
                                                        Db.P("@bk", backupMethod), Db.P("@al", alertMode), Db.P("@lead", backupLeadMin), Db.P("@ic", integrityCheck), Db.P("@ag", agFailover) });
                        runId = (int)cmd.ExecuteScalar();
                    }
                    int seq = 0;
                    // AG failover: every AG primary after all secondaries (it needs a patched secondary to fail over to)
                    foreach (var r in servers.OrderBy(r => agFailover && Db.Str(r, "AGRole").Contains("PRIMARY") ? 1 : 0)
                                             .ThenBy(r => Db.Str(r, "PatchGroup")).ThenBy(r => r["PatchOrder"] == DBNull.Value ? 1 : Convert.ToInt32(r["PatchOrder"])).ThenBy(r => Db.Str(r, "ServerName")))
                    {
                        var maj = PatchRepo.ParseBuild(Db.Str(r, "SqlVersion"))?.Major ?? 0;
                        if (!targets.TryGetValue(maj, out var t)) continue;
                        using (var cmd = new SqlCommand(@"INSERT patch.PatchRunServer (run_id, server_id, Seq, ServerName, HostName, TargetKB, TargetLabel, TargetBuild, TargetFile)
                                                          VALUES (@run, @sid, @seq, @name, @host, @kb, @lbl, @b, @f)", cn, tx))
                        {
                            cmd.Parameters.AddRange(new[]
                            {
                                Db.P("@run", runId), Db.P("@sid", r["server_id"]), Db.P("@seq", ++seq), Db.P("@name", r["ServerName"]),
                                Db.P("@host", Db.Str(r, "HostName") == "" ? null : Db.Str(r, "HostName")), Db.P("@kb", t.TargetKB), Db.P("@lbl", t.TargetLabel),
                                Db.P("@b", t.TargetBuild), Db.P("@f", t.TargetFile),
                            });
                            cmd.ExecuteNonQuery();
                        }
                    }
                    if (agFailover && agKeep != null)
                        foreach (var a in agKeep)
                            using (var cmd = new SqlCommand("INSERT patch.PatchRunAG (run_id, AGName, OriginalPrimary, KeepPrimary) VALUES (@r, @a, @o, @k)", cn, tx))
                            {
                                cmd.Parameters.AddRange(new[] { Db.P("@r", runId), Db.P("@a", a.Key), Db.P("@o", a.Value.Item1), Db.P("@k", string.IsNullOrEmpty(a.Value.Item2) ? null : a.Value.Item2) });
                                cmd.ExecuteNonQuery();
                            }
                    using (var cmd = new SqlCommand("IF COL_LENGTH('patch.PatchRun','MaxParallel') IS NOT NULL EXEC sp_executesql N'UPDATE patch.PatchRun SET MaxParallel = @n WHERE run_id = @r', N'@n int, @r int', @n, @r", cn, tx))
                    {
                        cmd.Parameters.AddRange(new[] { Db.P("@n", Math.Max(1, maxParallel)), Db.P("@r", runId) });
                        cmd.ExecuteNonQuery();
                    }
                    // mails sent by the runner when the run finishes
                    if (!string.IsNullOrWhiteSpace(reportMailTo))
                        using (var cmd = new SqlCommand("UPDATE patch.PatchRun SET ReportMailTo = @m WHERE run_id = @r", cn, tx))
                        {
                            cmd.Parameters.AddRange(new[] { Db.P("@m", reportMailTo.Trim()), Db.P("@r", runId) });
                            cmd.ExecuteNonQuery();
                        }
                    if (notify != null)
                    {
                        var inRun = new HashSet<int>(servers.Select(r => Convert.ToInt32(r["server_id"])));
                        foreach (var n in notify)
                        {
                            var ids = n.ServerIds.Where(inRun.Contains).ToList();
                            if (ids.Count == 0 || string.IsNullOrWhiteSpace(n.MailTo)) continue;
                            using (var cmd = new SqlCommand("INSERT patch.PatchRunNotify (run_id, Application, MailTo, ServerIds) VALUES (@r, @a, @m, @s)", cn, tx))
                            {
                                cmd.Parameters.AddRange(new[] { Db.P("@r", runId), Db.P("@a", n.Application), Db.P("@m", n.MailTo.Trim()), Db.P("@s", string.Join(",", ids)) });
                                cmd.ExecuteNonQuery();
                            }
                        }
                    }
                    tx.Commit();
                    return runId;
                }
            }
        }

        /// <summary>Starts the runner now in a minimised PowerShell window (progress also shows in the app).</summary>
        public static void StartNow(int runId)
        {
            Process.Start(new ProcessStartInfo("powershell.exe", "-NoExit " + RunnerArgs(runId)) { UseShellExecute = true });
        }

        /// <summary>Registers a one-time Windows scheduled task on this PC, running as the current user (no password stored).</summary>
        public static void Schedule(int runId, DateTime at)
        {
            var task = $"PatchRun_{runId}";
            var args = ("-WindowStyle Minimized -NoExit " + RunnerArgs(runId)).Replace("'", "''");
            var ps = "$a = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument '" + args + "'; " +
                     $"$t = New-ScheduledTaskTrigger -Once -At ([datetime]'{at:yyyy-MM-ddTHH:mm:ss}'); " +
                     "$s = New-ScheduledTaskSettingsSet -StartWhenAvailable -ExecutionTimeLimit (New-TimeSpan -Hours 12); " +
                     "$p = New-ScheduledTaskPrincipal -UserId \"$env:USERDOMAIN\\$env:USERNAME\" -LogonType Interactive; " +
                     $"Register-ScheduledTask -TaskPath '\\PatchAdministration\\' -TaskName '{task}' -Action $a -Trigger $t -Settings $s -Principal $p -Force | Out-Null";
            RunPs(ps);
            Db.Exec("UPDATE patch.PatchRun SET TaskName = @t WHERE run_id = @r", Db.P("@t", "\\PatchAdministration\\" + task), Db.P("@r", runId));
        }

        public static void Cancel(int runId)
        {
            Db.Exec(@"UPDATE patch.PatchRun SET Status = 'Cancelled', EndedDT = CASE WHEN Status = 'Queued' THEN SYSDATETIME() ELSE EndedDT END
                      WHERE run_id = @r AND Status IN ('Queued','Running');
                      UPDATE patch.PatchRunServer SET Status = 'Cancelled', Step = 'Cancelled by ' + @u, EndedDT = SYSDATETIME(), LastUpdateDT = SYSDATETIME()
                      WHERE run_id = @r AND Status = 'Queued';
                      INSERT patch.PatchRunLog (run_id, Level, Message) VALUES (@r, 'Warn', 'Run cancelled by ' + @u);",
                Db.P("@r", runId), Db.P("@u", Db.CurrentUser));
            try { UnscheduleBackups(runId); } catch { }
            try { RunPs($"Unregister-ScheduledTask -TaskPath '\\PatchAdministration\\' -TaskName 'PatchRun_{runId}' -Confirm:$false -ErrorAction SilentlyContinue"); } catch { }
            // only remove the saved credential when the run never started (a running runner still needs it)
            if (Db.Scalar("SELECT StartedDT FROM patch.PatchRun WHERE run_id = @r", Db.P("@r", runId)) == null)
                try { File.Delete(CredFile(runId)); } catch { }
        }

        static void RunPs(string command)
        {
            var encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes("$ErrorActionPreference = 'Stop'; " + command));
            var psi = new ProcessStartInfo("powershell.exe", "-NoProfile -NonInteractive -EncodedCommand " + encoded)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true,
            };
            using (var p = Process.Start(psi))
            {
                var err = p.StandardError.ReadToEnd();
                p.WaitForExit(60000);
                if (p.ExitCode != 0) throw new Exception("PowerShell failed: " + err.Trim());
            }
        }
    }
}
