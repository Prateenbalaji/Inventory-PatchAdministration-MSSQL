using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace PatchAdministration
{
    /// <summary>One SQL Server update installer found in the patch repository.</summary>
    internal class PatchFile
    {
        public int Major;
        public Version Build;          // normalised to major.0.build.rev (SQL 2016 SP files report 13.3.x.y)
        public string FileVersion;     // raw file version
        public string RelPath;         // relative to repository root
        public string FileName;
        public string KB;
        public string Label;           // CU27, GDR, SP3, Post31 ...
        public long SizeMB;
        public DateTime Modified;
        public string BuildText => Build?.ToString() ?? "";
    }

    internal class PatchTarget
    {
        public int Major;
        public string TargetBuild, TargetFile, TargetKB, TargetLabel, ModifiedBy;
        public DateTime ModifiedDT;
        public Version Build => PatchRepo.ParseBuild(TargetBuild);
    }

    /// <summary>Reads the SQL patch share (\\fileserver\SQL_Source = a folder on the admin server).</summary>
    internal static class PatchRepo
    {
        public static string Root { get; set; } = Db.Setting("PatchRepository", @"\\fileserver\SQL_Source");
        public static string Switches => Db.Setting("PatchSwitches", "/qs /IAcceptSQLServerLicenseTerms /Action=Patch /AllInstances /SkipRules=\"RebootRequiredCheck\"");

        static readonly Dictionary<int, string> Names = new Dictionary<int, string>
        {
            { 10, "SQL 2008/R2" }, { 11, "SQL 2012" }, { 12, "SQL 2014" }, { 13, "SQL 2016" },
            { 14, "SQL 2017" }, { 15, "SQL 2019" }, { 16, "SQL 2022" }, { 17, "SQL 2025" },
        };

        public static string MajorName(int major) => Names.TryGetValue(major, out var n) ? n : "SQL v" + major;

        static readonly Regex VersionFolder = new Regex(@"^SQL\s?20\d\d", RegexOptions.IgnoreCase);
        static readonly Regex SkipFolder = new Regex(@"SSMS|Express|driver|CMD|command|SSDT|Native", RegexOptions.IgnoreCase);
        // sub folders that hold full install media / other products - not CU installers
        static readonly Regex SkipSub = new Regex(@"^(Per_?core|SSRS|Dontuse.*|x64|x86|redist|resources|Tools|1033_ENU_LP|PowerBI.*|.*SSDT.*)$", RegexOptions.IgnoreCase);
        static readonly Regex KbRx = new Regex(@"KB\d{6,8}", RegexOptions.IgnoreCase);
        static readonly Regex LabelRx = new Regex(@"(CU\d+(\+GDR)?|SP\d(andGDR)?|GDR|Post\d+|cu\d+Sec)", RegexOptions.IgnoreCase);

        public static List<PatchFile> Scan(out List<string> errors)
        {
            errors = new List<string>();
            var list = new List<PatchFile>();
            if (!Directory.Exists(Root)) { errors.Add("Repository not reachable: " + Root); return list; }

            foreach (var dir in Directory.GetDirectories(Root))
            {
                var name = Path.GetFileName(dir);
                if (!VersionFolder.IsMatch(name) || SkipFolder.IsMatch(name)) continue;
                ScanDir(dir, 0, list, errors);
            }
            return list.OrderBy(p => p.Major).ThenByDescending(p => p.Build).ThenBy(p => p.FileName).ToList();
        }

        static void ScanDir(string dir, int depth, List<PatchFile> list, List<string> errors)
        {
            try
            {
                foreach (var f in Directory.GetFiles(dir, "*.exe"))
                {
                    var fn = Path.GetFileName(f);
                    if (!KbRx.IsMatch(fn) && !fn.StartsWith("sqlserver", StringComparison.OrdinalIgnoreCase)) continue;
                    try
                    {
                        var vi = FileVersionInfo.GetVersionInfo(f);
                        var b = ParseBuild(vi.FileVersion);
                        if (b == null || b.Major < 9) continue;
                        var fi = new FileInfo(f);
                        list.Add(new PatchFile
                        {
                            Major = b.Major,
                            Build = b,
                            FileVersion = vi.FileVersion,
                            RelPath = f.Substring(Root.TrimEnd('\\').Length + 1),
                            FileName = fn,
                            KB = KbRx.Match(fn).Value.ToUpperInvariant(),
                            Label = LabelLookup(fn),
                            SizeMB = fi.Length / (1024 * 1024),
                            Modified = fi.LastWriteTime,
                        });
                    }
                    catch (Exception ex) { errors.Add(fn + ": " + ex.Message); }
                }
                if (depth < 2)
                    foreach (var sub in Directory.GetDirectories(dir))
                        if (!SkipSub.IsMatch(Path.GetFileName(sub))) ScanDir(sub, depth + 1, list, errors);
            }
            catch (Exception ex) { errors.Add(dir + ": " + ex.Message); }
        }

        static string LabelLookup(string fileName)
        {
            var m = LabelRx.Match(fileName);
            return m.Success ? m.Value.ToUpperInvariant().Replace("ANDGDR", "+GDR") : "";
        }

        /// <summary>"16.0.4295.3" → 16.0.4295.3 ; "13.3.7024.30" (2016 SP3 file) → 13.0.7024.30</summary>
        public static Version ParseBuild(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            var m = Regex.Match(s, @"(\d+)\.(\d+)\.(\d+)(?:\.(\d+))?");
            if (!m.Success) return null;
            return new Version(int.Parse(m.Groups[1].Value), 0, int.Parse(m.Groups[3].Value),
                               m.Groups[4].Success ? int.Parse(m.Groups[4].Value) : 0);
        }

        public static string FullPath(string relPath) => Path.Combine(Root, relPath);

        public static string Command(string relPath) => $"\"{FullPath(relPath)}\" {Switches}";

        // ------------------------------------------------------------ targets (patch.PatchTarget)
        public static Dictionary<int, PatchTarget> LoadTargets()
        {
            var d = new Dictionary<int, PatchTarget>();
            try
            {
                foreach (DataRow r in Db.Query("SELECT * FROM patch.PatchTarget").Rows)
                {
                    var t = new PatchTarget
                    {
                        Major = Convert.ToInt32(r["MajorVersion"]),
                        TargetBuild = Db.Str(r, "TargetBuild"),
                        TargetFile = Db.Str(r, "TargetFile"),
                        TargetKB = Db.Str(r, "TargetKB"),
                        TargetLabel = Db.Str(r, "TargetLabel"),
                        ModifiedBy = Db.Str(r, "ModifiedBy"),
                        ModifiedDT = Convert.ToDateTime(r["ModifiedDT"]),
                    };
                    d[t.Major] = t;
                }
            }
            catch { /* table not created yet */ }
            return d;
        }

        public static void SaveTarget(PatchFile f)
        {
            Db.Exec(@"
MERGE patch.PatchTarget AS t
USING (SELECT @maj AS MajorVersion) AS s ON t.MajorVersion = s.MajorVersion
WHEN MATCHED THEN UPDATE SET TargetBuild=@b, TargetFile=@f, TargetKB=@kb, TargetLabel=@l, ModifiedBy=@u, ModifiedDT=SYSDATETIME()
WHEN NOT MATCHED THEN INSERT (MajorVersion, TargetBuild, TargetFile, TargetKB, TargetLabel, ModifiedBy, ModifiedDT)
     VALUES (@maj, @b, @f, @kb, @l, @u, SYSDATETIME());",
                Db.P("@maj", f.Major), Db.P("@b", f.BuildText), Db.P("@f", f.RelPath),
                Db.P("@kb", f.KB == "" ? null : f.KB), Db.P("@l", f.Label == "" ? null : f.Label), Db.P("@u", Db.CurrentUser));
        }

        public static void ClearTarget(int major) =>
            Db.Exec("DELETE patch.PatchTarget WHERE MajorVersion = @m", Db.P("@m", major));

        /// <summary>Compliance of a server's build against the approved target for its major version.</summary>
        public static string Compliance(string sqlVersion, Dictionary<int, PatchTarget> targets, out PatchTarget target)
        {
            target = null;
            var v = ParseBuild(sqlVersion);
            if (v == null) return "Unknown";
            if (!targets.TryGetValue(v.Major, out target)) return "No target";
            var t = target.Build;
            if (t == null) return "No target";
            int c = v.CompareTo(t);
            return c == 0 ? "Compliant" : c < 0 ? "Behind" : "Newer";
        }

        public static string TargetText(PatchTarget t) =>
            t == null ? "" : $"{(string.IsNullOrEmpty(t.TargetLabel) ? t.TargetKB : t.TargetLabel)} ({t.TargetBuild})";
    }
}
