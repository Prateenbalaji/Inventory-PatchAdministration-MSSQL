using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace PatchAdministration
{
    /// <summary>One SQL Server release from the public build index (CU, security update/GDR, SP, RTM).</summary>
    internal class SqlRelease
    {
        public int Major;
        public string Version;          // 3-part from the index, e.g. 16.0.4305
        public int Build;               // third part, used for ordering / comparing
        public string KB;               // KB5126934
        public string Type;             // CU | Security Update | GDR | SP | RTM
        public string Label;            // CU28 | CU27 + SU | GDR | SP3 ...
        public DateTime? ReleaseDate;
        public bool Retired;
    }

    /// <summary>
    /// Reads the dbatools SQL build reference (public JSON, refreshed by the dbatools team from Microsoft's
    /// build-version pages) and downloads KBs from the Microsoft Update Catalog with dbatools Save-DbaKbUpdate.
    /// </summary>
    internal static class UpdateIndex
    {
        public static string IndexUrl => Db.Setting("BuildIndexUrl", "https://dataplat.github.io/assets/dbatools-buildref-index.json");
        static string CacheFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PatchAdministration", "buildref-index.json");

        public static DateTime? IndexLastUpdated { get; private set; }
        public static DateTime? CacheTime => File.Exists(CacheFile) ? File.GetLastWriteTime(CacheFile) : (DateTime?)null;

        /// <summary>Loads releases; downloads a fresh index when asked or when the cache is older than a day.</summary>
        public static List<SqlRelease> Load(bool refresh, out string message)
        {
            message = null;
            string json = null;
            bool stale = !File.Exists(CacheFile) || (DateTime.Now - File.GetLastWriteTime(CacheFile)).TotalHours > 24;
            if (refresh || stale)
            {
                try
                {
                    ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                    using (var wc = new WebClient { Encoding = Encoding.UTF8 })
                    {
                        wc.Headers[HttpRequestHeader.UserAgent] = "PatchAdministration";
                        wc.Proxy = WebRequest.DefaultWebProxy;
                        wc.Proxy.Credentials = CredentialCache.DefaultCredentials;
                        json = wc.DownloadString(IndexUrl);
                    }
                    Directory.CreateDirectory(Path.GetDirectoryName(CacheFile));
                    File.WriteAllText(CacheFile, json);
                }
                catch (Exception ex)
                {
                    message = "Could not download the build index (" + ex.Message + ")" + (File.Exists(CacheFile) ? " - using cached copy." : "");
                }
            }
            if (json == null && File.Exists(CacheFile)) json = File.ReadAllText(CacheFile);
            if (json == null) return new List<SqlRelease>();
            return Parse(json);
        }

        static List<SqlRelease> Parse(string json)
        {
            var ser = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            var root = ser.Deserialize<Dictionary<string, object>>(json);
            if (root.TryGetValue("LastUpdated", out var lu) && DateTime.TryParse(Convert.ToString(lu), out var d)) IndexLastUpdated = d;
            var list = new List<SqlRelease>();
            if (!(root["Data"] is System.Collections.ArrayList data)) return list;

            foreach (Dictionary<string, object> e in data)
            {
                var ver = Get(e, "Version");
                var m = Regex.Match(ver ?? "", @"^(\d+)\.(\d+)\.(\d+)");
                if (!m.Success) continue;
                var rel = new SqlRelease
                {
                    Major = int.Parse(m.Groups[1].Value),
                    Version = ver,
                    Build = int.Parse(m.Groups[3].Value),
                    Retired = Get(e, "Retired") == "True",
                };
                var kb = e.TryGetValue("KBList", out var k)
                    ? (k is System.Collections.ArrayList al ? string.Join(",", al.Cast<object>()) : Convert.ToString(k)) : null;
                rel.KB = string.IsNullOrEmpty(kb) ? null : "KB" + kb.Split(',')[0].Trim();
                if (DateTime.TryParse(Get(e, "ReleaseDate"), out var rd)) rel.ReleaseDate = rd;
                var cu = Get(e, "CU"); var sp = Get(e, "SP"); var name = Get(e, "Name");
                if (!string.IsNullOrEmpty(cu)) { rel.Type = "CU"; rel.Label = cu; }
                else if (!string.IsNullOrEmpty(sp) && sp != "RTM" && rel.KB != null && !list.Any(x => x.Major == rel.Major && x.Label == sp)) { rel.Type = "SP"; rel.Label = sp; }
                else if (!string.IsNullOrEmpty(name) || sp == "RTM") { rel.Type = "RTM"; rel.Label = "RTM"; }
                else rel.Type = "Security Update";
                list.Add(rel);
            }

            // label security updates with the CU/SP they sit on: "CU27 + SU" ; on RTM branch = "GDR"
            foreach (var g in list.GroupBy(r => r.Major))
            {
                string baseLabel = "RTM";
                foreach (var r in g.OrderBy(x => x.Build))
                {
                    if (r.Type == "CU" || r.Type == "SP" || r.Type == "RTM") { baseLabel = r.Label; continue; }
                    r.Label = baseLabel == "RTM" ? "GDR" : baseLabel + " + SU";
                    if (baseLabel == "RTM") r.Type = "GDR";
                }
            }
            return list.Where(r => r.KB != null).ToList();
        }

        static string Get(Dictionary<string, object> e, string key) =>
            e.TryGetValue(key, out var v) && v != null ? Convert.ToString(v) : null;

        /// <summary>Folder for a major version on the share, matching what is already there (SQL2022, SQL2016_SP3+hotfix ...).</summary>
        public static string FolderFor(int major, IEnumerable<PatchFile> onShare)
        {
            var existing = onShare.Where(f => f.Major == major).GroupBy(f => f.RelPath.Split('\\')[0]).OrderByDescending(g => g.Count()).FirstOrDefault();
            if (existing != null) return existing.Key;
            var year = PatchRepo.MajorName(major).Replace("SQL ", "").Split('/')[0];
            return "SQL" + year;
        }

        /// <summary>
        /// Opens a PowerShell window that downloads the KBs from the Microsoft Update Catalog into the share
        /// (dbatools Save-DbaKbUpdate, loaded from SQL_Source\Modules) and renames them to the team naming convention.
        /// </summary>
        public static void Download(IEnumerable<SqlRelease> releases, IEnumerable<PatchFile> onShare)
        {
            var script = Path.Combine(Path.GetTempPath(), $"PatchAdmin_Download_{DateTime.Now:yyyyMMdd_HHmmss}.ps1");
            File.WriteAllText(script, BuildScript(releases, onShare), Encoding.UTF8);
            Process.Start(new ProcessStartInfo("powershell.exe", $"-NoProfile -NoExit -File \"{script}\"") { UseShellExecute = true });
        }

        public static string BuildScript(IEnumerable<SqlRelease> releases, IEnumerable<PatchFile> onShare)
        {
            var shareModules = Path.Combine(PatchRepo.Root, "Modules");
            var appData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PatchAdministration");
            var localModules = Path.Combine(appData, "Modules");
            var staging = Path.Combine(appData, "Downloads");
            var sb = new StringBuilder();
            sb.AppendLine("$ErrorActionPreference = 'Stop'");
            sb.AppendLine("$Host.UI.RawUI.WindowTitle = 'Patch Administration - downloading SQL updates'");
            sb.AppendLine($"$share   = '{Esc(PatchRepo.Root)}'");
            sb.AppendLine($"$modSrc  = '{Esc(shareModules)}'");
            sb.AppendLine($"$modLoc  = '{Esc(localModules)}'");
            sb.AppendLine($"$staging = '{Esc(staging)}'");
            sb.AppendLine(@"
# .NET Framework will not load DLLs from a UNC path (HRESULT 0x80131515), so run dbatools from a local copy.
# Only copied when the share has a version that is not local yet.
try {
    New-Item -ItemType Directory -Force $modLoc, $staging | Out-Null
    foreach ($m in 'dbatools', 'dbatools.library') {
        $ver = Get-ChildItem (Join-Path $modSrc $m) -Directory | Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
        $dst = Join-Path (Join-Path $modLoc $m) $ver.Name
        if (-not (Test-Path (Join-Path $dst '*.psd1'))) {
            Write-Host ""Copying $m $($ver.Name) from the share to $dst (one time) ..."" -ForegroundColor Cyan
            robocopy $ver.FullName $dst /E /NFL /NDL /NJH /NJS /NP /R:2 /W:2 | Out-Null
            if ($LASTEXITCODE -ge 8) { throw ""robocopy failed ($LASTEXITCODE) copying $m"" }
        }
    }
    Get-ChildItem $modLoc -Recurse -File | Unblock-File
    $env:PSModulePath = $modLoc + ';' + $env:PSModulePath
    Import-Module dbatools -ErrorAction Stop
    Write-Host ('dbatools ' + (Get-Module dbatools).Version + ' loaded from ' + $modLoc) -ForegroundColor Green
} catch {
    Write-Host ('Could not load dbatools: ' + $_.Exception.Message) -ForegroundColor Red
    return
}

# Copy to the share with the current Windows login; if refused, ask for an account that has Modify on the share.
$script:cred = $null
function Copy-ToShare([string]$file, [string]$destFolder) {
    if (-not $script:cred) {
        try {
            Copy-Item $file $destFolder -Force -ErrorAction Stop
            return
        } catch {
            $e = $_.Exception
            if (-not ($e -is [System.UnauthorizedAccessException] -or $e.Message -match 'denied')) { throw }
            Write-Host ""Access denied on $destFolder for $env:USERDOMAIN\$env:USERNAME."" -ForegroundColor Yellow
        }
        $script:cred = Get-Credential -Message ""Account with write access to $share (e.g. your admin account in SQL-DBA)""
        if (-not $script:cred) { throw 'No credentials entered' }
    }
    $drv = 'PatchShare'
    if (-not (Get-PSDrive $drv -ErrorAction SilentlyContinue)) {
        # map by IP: Windows refuses a 2nd connection to the same server name with different credentials (error 1219)
        $hostName = ($share -split '\\')[2]
        $ip = ([System.Net.Dns]::GetHostAddresses($hostName) | Where-Object AddressFamily -eq 'InterNetwork' | Select-Object -First 1).IPAddressToString
        $root = $share -replace [regex]::Escape($hostName), $ip
        New-PSDrive -Name $drv -PSProvider FileSystem -Root $root -Credential $script:cred -ErrorAction Stop | Out-Null
    }
    $rel = $destFolder.Substring($share.TrimEnd('\').Length).TrimStart('\')
    Copy-Item $file (Join-Path ""$($drv):\"" $rel) -Force -ErrorAction Stop
}
");
            sb.AppendLine("$ok = 0; $fail = 0");
            foreach (var r in releases)
            {
                var folder = Path.Combine(PatchRepo.Root, FolderFor(r.Major, onShare));
                var year = PatchRepo.MajorName(r.Major).Replace("SQL ", "").Split('/')[0];
                var label = Regex.Replace(r.Label.Replace(" + SU", "+SU"), @"[^\w\+]", "");
                var newName = $"SQLServer{year}-{r.KB}-x64_{label}.exe";
                var kbNum = r.KB.Substring(2);
                sb.AppendLine("try {");
                sb.AppendLine($"  Write-Host ''; Write-Host '=== {r.KB}  {PatchRepo.MajorName(r.Major)} {Esc(r.Label)}  build {r.Version}  ->  {Esc(folder)}' -ForegroundColor Cyan");
                sb.AppendLine($"  if (Test-Path '{Esc(Path.Combine(folder, newName))}') {{ Write-Host 'Already on the share: {Esc(newName)}' -ForegroundColor Yellow }}");
                sb.AppendLine("  else {");
                sb.AppendLine($"    $local = Join-Path $staging '{Esc(newName)}'");
                sb.AppendLine("    if (-not (Test-Path $local)) {");
                sb.AppendLine($"      Save-DbaKbUpdate -Name {r.KB} -Path $staging -Architecture x64 -EnableException | Out-Null");
                sb.AppendLine($"      $f = Get-ChildItem $staging -Filter '*{kbNum}*' | Where-Object Name -ne '{Esc(newName)}' | Sort-Object LastWriteTime -Descending | Select-Object -First 1");
                sb.AppendLine("      if (-not $f) { throw 'Download produced no file' }");
                sb.AppendLine("      Move-Item $f.FullName $local -Force");
                sb.AppendLine("    }");
                sb.AppendLine("    $v = (Get-Item $local).VersionInfo.FileVersion");
                sb.AppendLine($"    Write-Host \"Downloaded $(Split-Path $local -Leaf)  (build $v), copying to the share ...\"");
                sb.AppendLine($"    Copy-ToShare $local '{Esc(folder)}'");
                sb.AppendLine("    Remove-Item $local -Force");
                sb.AppendLine($"    Write-Host 'Saved {Esc(Path.Combine(folder, newName))}' -ForegroundColor Green");
                sb.AppendLine("  }");
                sb.AppendLine("  $ok++");
                sb.AppendLine("} catch { $fail++; Write-Host ('FAILED: ' + $_.Exception.Message) -ForegroundColor Red }");
            }
            sb.AppendLine("if (Get-PSDrive PatchShare -ErrorAction SilentlyContinue) { Remove-PSDrive PatchShare }");
            sb.AppendLine("Write-Host ''; Write-Host \"Done: $ok downloaded/present, $fail failed. Rescan the Patch Repository in the app.\" -ForegroundColor Cyan");
            return sb.ToString();
        }

        static string Esc(string s) => (s ?? "").Replace("'", "''");
    }
}
