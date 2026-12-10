using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace PatchAdministration
{
    /// <summary>Checks for a pending Windows reboot on servers (no patching) via Scripts\CheckReboot.ps1 over WinRM.</summary>
    internal static class RebootCheck
    {
        static string AppData => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PatchAdministration");
        public static string CredFile => Path.Combine(AppData, "cred_reboot_check.dat");

        public class Result { public int ServerId; public string Server; public string Status; public string Detail; }

        public static string HostOf(DataRow r)
        {
            var h = Db.Str(r, "HostName");
            return h != "" ? h : Db.Str(r, "ServerName").Split('\\', ',')[0];
        }

        /// <summary>Runs the check for all rows (one PowerShell process), saves results to patch.Server / CheckLog. Credential file is deleted afterwards.</summary>
        public static Task<List<Result>> RunAsync(IList<DataRow> rows, string credFile) => Task.Run(() =>
        {
            Directory.CreateDirectory(AppData);
            var hostsFile = Path.Combine(AppData, "reboot_check_hosts.txt");
            File.WriteAllLines(hostsFile, rows.Select(r => $"{r["server_id"]}|{HostOf(r)}"));
            var script = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Scripts", "CheckReboot.ps1");
            var args = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{script}\" -HostsFile \"{hostsFile}\"" +
                       (File.Exists(credFile) ? $" -CredentialFile \"{credFile}\"" : "");
            string stdout, stderr;
            try
            {
                var psi = new ProcessStartInfo("powershell.exe", args)
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                };
                using (var p = Process.Start(psi))
                {
                    var errTask = p.StandardError.ReadToEndAsync();
                    stdout = p.StandardOutput.ReadToEnd();
                    p.WaitForExit();
                    stderr = errTask.Result;
                }
            }
            finally
            {
                try { File.Delete(credFile); } catch { }
                try { File.Delete(hostsFile); } catch { }
            }

            var byId = rows.ToDictionary(r => Convert.ToInt32(r["server_id"]));
            var results = new List<Result>();
            foreach (var line in stdout.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = line.Split(new[] { '\t' }, 3);
                if (parts.Length < 3 || !int.TryParse(parts[0], out var id) || !byId.TryGetValue(id, out var row)) continue;
                var res = new Result { ServerId = id, Server = Db.Str(row, "ServerName"), Status = parts[1], Detail = parts[2] };
                results.Add(res);
                if (res.Status == "ERROR")
                    Db.Exec("INSERT patch.CheckLog (server_id, CheckType, Success, Detail) VALUES (@id, 'Reboot', 0, @d)",
                        Db.P("@id", id), Db.P("@d", "Reboot check failed: " + res.Detail));
                else
                    Db.Exec(@"UPDATE patch.Server SET RebootPending = @p, RebootPendingReason = @r, RebootCheckDT = SYSDATETIME() WHERE server_id = @id;
                              INSERT patch.CheckLog (server_id, CheckType, Success, Detail) VALUES (@id, 'Reboot', 1, @d);",
                        Db.P("@id", id), Db.P("@p", res.Status == "PENDING"), Db.P("@r", res.Status == "PENDING" ? res.Detail : null), Db.P("@d", "Reboot check: " + res.Detail));
            }
            foreach (var r in rows.Where(r => results.All(x => x.ServerId != Convert.ToInt32(r["server_id"]))))
                results.Add(new Result { ServerId = Convert.ToInt32(r["server_id"]), Server = Db.Str(r, "ServerName"), Status = "ERROR",
                                         Detail = stderr.Trim() == "" ? "no result returned" : stderr.Trim() });
            return results;
        });

        public static string RebootCredFile => Path.Combine(AppData, "cred_reboot_now.dat");

        /// <summary>
        /// Reboot Now: restarts the hosts (Scripts\RebootServer.ps1, one process per host), up to <paramref name="maxParallel"/>
        /// at the same time, and waits for each to come back. Two hosts that share an AG are never down together.
        /// When a host does not come back, nothing new is started. <paramref name="progress"/> gets each step;
        /// results are logged in patch.CheckLog and clear RebootPending. Credential file is deleted afterwards.
        /// </summary>
        public static Task<List<Result>> RebootAsync(IList<DataRow> hostRows, Func<DataRow, HashSet<string>> agsOf, int maxParallel,
                                                     string credFile, Action<string> progress) => Task.Run(() =>
        {
            Directory.CreateDirectory(AppData);
            var results = new List<Result>();
            var pending = hostRows.ToList();
            var running = new Dictionary<Task<Result>, DataRow>();
            bool stop = false;
            try
            {
                while (pending.Count > 0 || running.Count > 0)
                {
                    if (!stop)
                        foreach (var r in pending.ToList())
                        {
                            if (running.Count >= Math.Max(1, maxParallel)) break;
                            var ags = agsOf(r);
                            if (ags.Count > 0 && running.Values.Any(x => agsOf(x).Overlaps(ags))) continue;
                            pending.Remove(r);
                            running[Task.Run(() => RebootOne(r, credFile, progress))] = r;
                            progress?.Invoke($"{HostOf(r)}: starting ({running.Count} restarting, {pending.Count} waiting)");
                        }
                    if (running.Count == 0) break;
                    var done = Task.WhenAny(running.Keys).Result;
                    running.Remove(done);
                    var res = done.Result;
                    lock (results) results.Add(res);
                    if (res.Status != "OK" && res.Detail.Contains("did not come back")) stop = true;
                }
            }
            finally { try { File.Delete(credFile); } catch { } }
            foreach (var r in pending)
                results.Add(new Result { ServerId = Convert.ToInt32(r["server_id"]), Server = HostOf(r), Status = "ERROR",
                                         Detail = "Not restarted - an earlier server did not come back" });
            return results;
        });

        static Result RebootOne(DataRow row, string credFile, Action<string> progress)
        {
            int id = Convert.ToInt32(row["server_id"]);
            var hostsFile = Path.Combine(AppData, $"reboot_now_{id}.txt");
            File.WriteAllLines(hostsFile, new[] { $"{id}|{HostOf(row)}" });
            var script = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Scripts", "RebootServer.ps1");
            var args = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{script}\" -HostsFile \"{hostsFile}\"" +
                       (File.Exists(credFile) ? $" -CredentialFile \"{credFile}\"" : "");
            Result res = null;
            string stderr = "";
            try
            {
                var psi = new ProcessStartInfo("powershell.exe", args)
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                };
                using (var p = Process.Start(psi))
                {
                    var errTask = p.StandardError.ReadToEndAsync();
                    string line;
                    while ((line = p.StandardOutput.ReadLine()) != null)
                    {
                        var parts = line.Split(new[] { '\t' }, 3);
                        if (parts.Length < 3 || parts[0] != id.ToString()) continue;
                        if (parts[1] == "STEP") { progress?.Invoke(parts[2]); continue; }
                        res = new Result { ServerId = id, Server = HostOf(row), Status = parts[1], Detail = parts[2] };
                        progress?.Invoke($"{res.Server}: {res.Detail}");
                    }
                    p.WaitForExit();
                    stderr = errTask.Result;
                }
            }
            catch (Exception ex) { stderr = ex.Message; }
            finally { try { File.Delete(hostsFile); } catch { } }
            if (res == null) res = new Result { ServerId = id, Server = HostOf(row), Status = "ERROR", Detail = stderr.Trim() == "" ? "no result returned" : stderr.Trim() };
            try
            {
                var who = Environment.UserDomainName + "\\" + Environment.UserName;
                if (res.Status == "OK")
                    // every instance on that host: reboot no longer pending
                    Db.Exec(@"UPDATE patch.Server SET RebootPending = 0, RebootPendingReason = NULL, RebootCheckDT = SYSDATETIME()
                              WHERE server_id = @id OR (HostName IS NOT NULL AND HostName = (SELECT HostName FROM patch.Server WHERE server_id = @id));
                              INSERT patch.CheckLog (server_id, CheckType, Success, Detail) VALUES (@id, 'Reboot', 1, @d);",
                        Db.P("@id", id), Db.P("@d", $"Reboot Now by {who}: {res.Detail}"));
                else
                    Db.Exec("INSERT patch.CheckLog (server_id, CheckType, Success, Detail) VALUES (@id, 'Reboot', 0, @d)",
                        Db.P("@id", id), Db.P("@d", $"Reboot Now by {who} FAILED: {res.Detail}"));
            }
            catch { }
            return res;
        }
    }
}