<#
.SYNOPSIS
    HTML summary report for one patch run (patch.PatchRun / PatchRunServer / PatchRunAG / PatchRunLog).
    Mailed by PatchRunner.ps1 at the end of every run (Database Mail on the Admin server, HTML body),
    and used by the app's "View Report" / "Email Report" buttons on the Patch Runs tab.

.EXAMPLE
    .\RunReport.ps1 -RunId 4 -AdminServer SQLADMIN01 -OutFile C:\Temp\run4.html          # preview only
    .\RunReport.ps1 -RunId 4 -AdminServer SQLADMIN01 -MailTo someone@example.com            # send
#>
param(
    [Parameter(Mandatory)][int]$RunId,
    [Parameter(Mandatory)][string]$AdminServer,
    [string]$AdminDb = 'Admin',
    [string]$MailTo,                          # empty = do not send
    [string]$MailProfile = 'DBA_Mail_Profile',
    [string]$OutFile,                         # also write the HTML here
    [switch]$SubjectOnly                      # output just the subject line (used by the app)
)
$ErrorActionPreference = 'Stop'
$adminCs = "Data Source=$AdminServer;Initial Catalog=$AdminDb;Integrated Security=True;Application Name=Patch Administration Report"

function Get-Rows([string]$Sql, [string]$Db) {
    $cs = if ($Db) { $adminCs -replace "Initial Catalog=[^;]+", "Initial Catalog=$Db" } else { $adminCs }
    $cn = New-Object System.Data.SqlClient.SqlConnection $cs; $cn.Open()
    try {
        $cmd = $cn.CreateCommand(); $cmd.CommandText = $Sql; $cmd.CommandTimeout = 60
        [void]$cmd.Parameters.AddWithValue('@r', $RunId)
        $dt = New-Object System.Data.DataTable; $dt.Load($cmd.ExecuteReader()); return ,$dt
    } finally { $cn.Close() }
}
function E($v) { if ($null -eq $v -or $v -is [DBNull]) { '' } else { [System.Net.WebUtility]::HtmlEncode([string]$v) } }
function V($v) { if ($null -eq $v -or $v -is [DBNull]) { '' } else { [string]$v } }
function Fmt-Dur([object]$a, [object]$b) {
    if ($a -is [DBNull] -or $b -is [DBNull] -or $null -eq $a -or $null -eq $b) { return '' }
    $t = [datetime]$b - [datetime]$a
    if ($t.TotalHours -ge 1) { '{0}h {1:00}m' -f [int][math]::Floor($t.TotalHours), $t.Minutes } else { '{0}m {1:00}s' -f $t.Minutes, $t.Seconds }
}

# ------------------------------------------------------------------ colours (inline styles: Outlook ignores most <style>)
$Tones = @{
    OK   = @{ bg = '#e6f4ea'; fg = '#137333' }
    WARN = @{ bg = '#fef7e0'; fg = '#8a5a00' }
    FAIL = @{ bg = '#fce8e6'; fg = '#b3261e' }
    INFO = @{ bg = '#e8f0fe'; fg = '#1a4fb0' }
    NONE = @{ bg = '#ffffff'; fg = '#5f6368' }
}
function Get-Tone([string]$text) {
    $t = $text.Trim().ToUpper()
    if (-not $t) { return 'NONE' }
    if ($t -match '^(FAIL|FAILED|ERROR)') { return 'FAIL' }
    if ($t -match '^(WARN|SKIPPED|CANCELLED|PENDING|YES)') { return 'WARN' }
    if ($t -match '^(OK|DONE|NO$)') { return 'OK' }
    'INFO'
}
function Cell([string]$text, [string]$tone, [string]$extra = '') {
    if (-not $tone) { $tone = Get-Tone $text }
    $c = $Tones[$tone]
    $txt = if ($text) { E $text } else { '<span style="color:#9aa0a6">&ndash;</span>' }
    "<td style=`"padding:6px 8px;border-bottom:1px solid #e0e0e0;background:$($c.bg);color:$($c.fg);font-size:12px;vertical-align:top;$extra`">$txt</td>"
}
function PlainCell([string]$html, [string]$extra = '') {
    "<td style=`"padding:6px 8px;border-bottom:1px solid #e0e0e0;font-size:12px;color:#202124;vertical-align:top;$extra`">$html</td>"
}
function Head([string[]]$names) {
    '<tr>' + (($names | ForEach-Object { "<th align=`"left`" style=`"padding:6px 8px;background:#f1f3f4;color:#3c4043;font-size:11px;text-transform:uppercase;letter-spacing:.3px;border-bottom:2px solid #dadce0;white-space:nowrap`">$_</th>" }) -join '') + '</tr>'
}
function Section([string]$title) {
    "<h3 style=`"font-family:Segoe UI,Arial,sans-serif;font-size:15px;color:#202124;margin:22px 0 8px 0`">$title</h3>"
}

# ------------------------------------------------------------------ data
$run = (Get-Rows "SELECT * FROM patch.PatchRun WHERE run_id = @r").Rows
if ($run.Count -eq 0) { throw "Patch run $RunId not found in $AdminServer.$AdminDb" }
$run = $run[0]
$srv = Get-Rows @"
SELECT rs.*, s.RebootPending, s.RebootPendingReason, s.Environment, s.Application
FROM patch.PatchRunServer rs LEFT JOIN patch.Server s ON s.server_id = rs.server_id
WHERE rs.run_id = @r ORDER BY rs.Seq
"@
$ags = if ((Get-Rows "SELECT CASE WHEN OBJECT_ID('patch.PatchRunAG') IS NULL THEN 0 ELSE 1 END AS x").Rows[0].x -eq 1) {
    Get-Rows "SELECT AGName, OriginalPrimary, KeepPrimary, Status FROM patch.PatchRunAG WHERE run_id = @r ORDER BY AGName" } else { $null }
$dbh = if ((Get-Rows "SELECT CASE WHEN OBJECT_ID('patch.DbHealth') IS NULL THEN 0 ELSE 1 END AS x").Rows[0].x -eq 1) {
    Get-Rows @"
SELECT rs.run_server_id, rs.ServerName, h.DatabaseName, h.Status, h.State, h.AGName, h.AGSync, h.AGHealth, h.Detail, h.CheckDb
FROM patch.DbHealth h JOIN patch.PatchRunServer rs ON rs.run_server_id = h.run_server_id
WHERE rs.run_id = @r
  AND h.CheckDT = (SELECT MAX(h2.CheckDT) FROM patch.DbHealth h2 WHERE h2.run_server_id = h.run_server_id)
ORDER BY rs.Seq, h.DatabaseName
"@ } else { $null }

$notes = @(if ((Get-Rows "SELECT CASE WHEN OBJECT_ID('patch.PatchRunNotify') IS NULL THEN 0 ELSE 1 END AS x").Rows[0].x -eq 1) {
    (Get-Rows "SELECT Application, MailTo, Status, SentDT FROM patch.PatchRunNotify WHERE run_id = @r ORDER BY Application").Rows })

# database line of the post-patch SQL health check (fallback for runs before the per-database check)
$postDb = @{}
foreach ($h in (Get-Rows @"
SELECT h.run_server_id, h.Detail FROM patch.HealthCheck h JOIN patch.PatchRunServer rs ON rs.run_server_id = h.run_server_id
WHERE rs.run_id = @r AND h.Phase = 'Post'
  AND h.health_id = (SELECT MAX(h2.health_id) FROM patch.HealthCheck h2 WHERE h2.run_server_id = h.run_server_id AND h2.Phase = 'Post')
"@).Rows) {
    $l = ((V $h.Detail) -split "`n" | Where-Object { $_ -match '^\s*(OK|WARN|FAIL)\s+Databases?\s' }) | Select-Object -First 1
    if ($l -and $l -match '^\s*(OK|WARN|FAIL)\s+Databases?\s+(.+)$') { $postDb[[int]$h.run_server_id] = @{ w = $matches[1]; t = $matches[2].Trim() } }
}
# "OK 10 of 10 databases healthy; WARN: x (...)" / health check line -> "10 of 10 online" + tone
function Get-DbStatus($r) {
    $d = & $col $r 'DbHealth'
    if ($d -match '^(OK|WARN|FAIL)\s+(\d+) of (\d+) databases healthy') {
        $bad = [int]$matches[3] - [int]$matches[2]
        return @{ w = $matches[1]; t = "$($matches[2]) of $($matches[3]) healthy" + $(if ($bad) { " ($bad with issues)" }) }
    }
    if ($d -match '^(WARN|FAIL)') { return @{ w = $matches[1]; t = 'check failed' } }
    $p = $postDb[[int]$r.run_server_id]
    if ($p) { if ($p.t -match '(\d+) of (\d+) databases ONLINE') { return @{ w = $p.w; t = "$($matches[1]) of $($matches[2]) online" } }; return @{ w = $p.w; t = $p.t } }
    @{ w = ''; t = '' }
}

$rows = @($srv.Rows)
$col = { param($r, $n) if ($srv.Columns.Contains($n)) { V $r[$n] } else { '' } }
# first word of a result column: OK / WARN / FAIL / ''
function Word([string]$t) { if ($t -match '^\s*(OK|WARN|FAIL)') { $matches[1].ToUpper() } else { '' } }
function Worst([string[]]$w) { if ($w -contains 'FAIL') { 'FAIL' } elseif ($w -contains 'WARN') { 'WARN' } elseif ($w -contains 'OK') { 'OK' } else { '' } }

$patched  = @($rows | Where-Object { $_.Status -eq 'Done' })
$skipped  = @($rows | Where-Object { $_.Status -eq 'Skipped' })
$failedS  = @($rows | Where-Object { $_.Status -in 'Failed', 'Cancelled' })
$postFail = @($rows | Where-Object { (& $col $_ 'PostHealth') -eq 'FAIL' -or (& $col $_ 'IntegrityStatus') -like 'FAIL*' -or (& $col $_ 'DbHealth') -like 'FAIL*' })
$reboot   = @($rows | Where-Object { $_.RebootPending -is [bool] -and $_.RebootPending })
$agFail   = @(if ($ags) { $ags.Rows | Where-Object { (V $_.Status) -like 'FAIL*' } })
$nFail    = $failedS.Count + $postFail.Count + $agFail.Count

$status = V $run.Status
$tone = if ($status -eq 'Failed' -or $nFail) { 'FAIL' } elseif ($status -ne 'Done' -or $reboot.Count -or $skipped.Count) { 'WARN' } else { 'OK' }
$banner = @{ OK = '#137333'; WARN = '#b06000'; FAIL = '#b3261e' }[$tone]
$verdict = switch ($tone) { 'OK' { 'Completed successfully' } 'WARN' { if ($status -eq 'Done') { 'Completed - action needed' } else { $status } } 'FAIL' { 'Completed with failures' } }
$start = $run.StartedDT; $end = $run.EndedDT
$when = if ($start -isnot [DBNull]) { ([datetime]$start).ToString('ddd MM/dd/yyyy HH:mm') } else { 'not started' }
$dur = Fmt-Dur $start $end

# ------------------------------------------------------------------ HTML (short: verdict, totals, what needs action, one line per server)
$sb = New-Object System.Text.StringBuilder
$font = 'font-family:Segoe UI,Arial,sans-serif'
[void]$sb.Append(@"
<!DOCTYPE html><html><head><meta charset="utf-8"><title>Patch run $RunId</title></head>
<body style="margin:0;padding:0;background:#f6f7f9;$font">
<table width="100%" cellpadding="0" cellspacing="0" style="background:#f6f7f9"><tr><td align="center" style="padding:16px 8px">
<table width="100%" cellpadding="0" cellspacing="0" style="max-width:900px;background:#ffffff;border:1px solid #dadce0;$font">
<tr><td style="background:$banner;color:#ffffff;padding:14px 20px">
  <div style="font-size:20px;font-weight:600">Patch run $RunId &mdash; $(E $verdict)</div>
  <div style="font-size:13px;margin-top:3px;opacity:.95">$(E $when)$(if ($dur) { " &middot; $dur" })</div>
</td></tr>
<tr><td style="padding:14px 20px">
"@)

# totals
$tiles = @(
    @{ n = "$($patched.Count) of $($rows.Count)"; l = 'Patched';        t = $(if ($patched.Count -eq $rows.Count -and $rows.Count) { 'OK' } else { 'NONE' }) },
    @{ n = $nFail;                                l = 'Failed';         t = $(if ($nFail) { 'FAIL' } else { 'NONE' }) },
    @{ n = $reboot.Count;                         l = 'Reboot needed';  t = $(if ($reboot.Count) { 'WARN' } else { 'NONE' }) }
)
[void]$sb.Append('<table width="100%" cellpadding="0" cellspacing="6"><tr>')
foreach ($t in $tiles) {
    $c = $Tones[$t.t]
    [void]$sb.Append("<td width=`"33%`" style=`"background:$($c.bg);border:1px solid #e0e0e0;padding:8px 12px`"><div style=`"font-size:22px;font-weight:600;color:$($c.fg)`">$($t.n)</div><div style=`"font-size:12px;color:#5f6368`">$($t.l)</div></td>")
}
[void]$sb.Append('</tr></table>')

# needs attention: failures, reboots, skipped only
$actions = @()
foreach ($r in $failedS)  { $actions += @{ t = 'FAIL'; m = "<b>$(E $r.ServerName)</b> not patched: $(E $r.Step)" } }
foreach ($r in $postFail) {
    $what = @()
    if ((& $col $r 'PostHealth') -eq 'FAIL') { $what += 'SQL health failed' }
    if ((& $col $r 'DbHealth') -like 'FAIL*') { $what += 'database(s) unhealthy' }
    if ((& $col $r 'IntegrityStatus') -like 'FAIL*') { $what += 'CHECKDB errors' }
    $actions += @{ t = 'FAIL'; m = "<b>$(E $r.ServerName)</b> patched but $($what -join ', ')" }
}
foreach ($a in $agFail)   { $actions += @{ t = 'FAIL'; m = "AG <b>$(E $a.AGName)</b> not back on $(E $a.KeepPrimary)" } }
foreach ($r in $reboot)   { $actions += @{ t = 'WARN'; m = "<b>$(E $r.ServerName)</b> needs a reboot" } }
foreach ($r in $skipped)  { $actions += @{ t = 'WARN'; m = "<b>$(E $r.ServerName)</b> skipped: $(E $r.Step)" } }
foreach ($n in $notes)    { if ((V $n.Status) -like 'Not sent*') { $actions += @{ t = 'WARN'; m = "App owners of <b>$(E $n.Application)</b> not notified: $(E ((V $n.Status) -replace '^Not sent - ',''))" } } }
if ($actions.Count) {
    [void]$sb.Append((Section 'Needs attention'))
    [void]$sb.Append('<table width="100%" cellpadding="0" cellspacing="0">')
    foreach ($a in $actions) {
        $c = $Tones[$a.t]
        [void]$sb.Append("<tr><td style=`"width:4px;background:$($c.fg)`"></td><td style=`"padding:7px 10px;background:$($c.bg);color:#202124;font-size:13px;border-bottom:1px solid #ffffff`">$($a.m)</td></tr>")
    }
    [void]$sb.Append('</table>')
} else {
    [void]$sb.Append("<div style=`"background:$($Tones.OK.bg);color:$($Tones.OK.fg);padding:9px 12px;font-size:13px;margin:6px`">No action needed &mdash; all servers patched and healthy.</div>")
}

# app owner mails sent by the runner (chosen in the Run Patch window)
if ($notes.Count) {
    [void]$sb.Append((Section 'App owners notified'))
    [void]$sb.Append('<table width="100%" cellpadding="0" cellspacing="0" style="font-size:13px">')
    foreach ($n in $notes) {
        $s = V $n.Status
        $t = if ($s -like 'Sent*') { 'OK' } elseif ($s) { 'WARN' } else { 'NONE' }
        $txt = if ($s -like 'Sent*') { '&#10004; Sent ' + (E ($s -replace '^Sent\s+(\S+\s+\S+).*$', '$1')) } elseif ($s) { '&#9888; Not sent' } else { 'pending' }
        [void]$sb.Append("<tr><td style=`"padding:6px 10px;border-bottom:1px solid #eeeeee;width:28%`"><b>$(E $n.Application)</b></td>" +
                         "<td style=`"padding:6px 10px;border-bottom:1px solid #eeeeee;color:#5f6368`">$(E $n.MailTo)</td>" +
                         "<td style=`"padding:6px 10px;border-bottom:1px solid #eeeeee;white-space:nowrap;color:$($Tones[$t].fg)`">$txt</td></tr>")
    }
    [void]$sb.Append('</table>')
}

# database details: one card per server, every database with its status
# source = the runner's post-patch per-database check (patch.DbHealth); runs without it are checked live now
function Get-LiveDbs([string]$Instance) {
    $cs = "Data Source=$Instance;Initial Catalog=master;Integrated Security=True;Connect Timeout=15;Application Name=Patch Administration Report"
    $cn = New-Object System.Data.SqlClient.SqlConnection $cs; $cn.Open()
    try {
        $cmd = $cn.CreateCommand(); $cmd.CommandTimeout = 60
        $cmd.CommandText = @"
SELECT d.name AS DatabaseName, d.state_desc AS State, ag.name AS AGName, drs.synchronization_state_desc AS AGSync, drs.synchronization_health_desc AS AGHealth
FROM sys.databases d
LEFT JOIN sys.dm_hadr_database_replica_states drs ON drs.database_id = d.database_id AND drs.is_local = 1
LEFT JOIN sys.availability_groups ag ON ag.group_id = drs.group_id
WHERE d.database_id <> 2 AND d.source_database_id IS NULL ORDER BY d.name
"@
        $dt = New-Object System.Data.DataTable; $dt.Load($cmd.ExecuteReader())
        foreach ($d in $dt.Rows) {
            $inAg = $d.AGName -isnot [DBNull]
            $st = if ($d.State -ne 'ONLINE' -and -not ($d.State -eq 'RESTORING' -and $inAg)) { 'FAIL' }
                  elseif ($inAg -and $d.AGHealth -eq 'NOT_HEALTHY') { 'FAIL' }
                  elseif ($inAg -and $d.AGHealth -ne 'HEALTHY') { 'WARN' } else { 'OK' }
            [pscustomobject]@{ DatabaseName = $d.DatabaseName; Status = $st; State = $d.State; AGName = $d.AGName; AGSync = $d.AGSync; AGHealth = $d.AGHealth; Detail = $null; CheckDb = $null }
        }
    } finally { $cn.Close() }
}
# database list per server, used by the Databases column and the cards
$dbLists = @{}
foreach ($r in $rows) {
    $saved = @(if ($dbh) { $dbh.Rows | Where-Object { [int]$_.run_server_id -eq [int]$r.run_server_id } })
    if ($saved.Count) { $dbLists[[int]$r.run_server_id] = @{ L = $saved; B = 'after patching' } }
    else {
        try { $dbLists[[int]$r.run_server_id] = @{ L = @(Get-LiveDbs ([string]$r.ServerName)); B = "checked $(Get-Date -Format 'MM/dd HH:mm')" } }
        catch { $dbLists[[int]$r.run_server_id] = @{ L = $null; B = '' } }
    }
}
# servers: one line each, short words
[void]$sb.Append((Section 'Servers'))
[void]$sb.Append('<table width="100%" cellpadding="0" cellspacing="0" style="border:1px solid #dadce0">')
[void]$sb.Append((Head 'Server', 'Result', 'Version', 'Backup', 'SQL health', 'Databases', 'CHECKDB', 'Reboot'))
foreach ($r in $rows) {
    $before = V $r.BuildBefore; $after = V $r.BuildAfter
    $ver = if ($after -and $after -ne $before) { "$(E $before) &rarr; <b>$(E $after)</b>" } elseif ($after) { E $after } else { E $before }
    $backup = Worst @((Word (& $col $r 'BackupStatus')), (Word (& $col $r 'SystemBackup')))
    $health = Word (& $col $r 'PostHealth')
    $x = $dbLists[[int]$r.run_server_id]
    if ($x -and $null -ne $x.L) { $l = @($x.L); $on = @($l | Where-Object { $_.Status -ne 'FAIL' -and (V $_.CheckDb) -notlike 'FAIL*' }).Count
        $dbs = @{ w = $(if ($on -eq $l.Count) { 'OK' } else { 'FAIL' }); t = "$on of $($l.Count) online" } }
    else { $dbs = Get-DbStatus $r }
    $chk = Word (& $col $r 'IntegrityStatus')
    $rb = if ($r.RebootPending -is [bool] -and $r.RebootPending) { 'Yes' } else { 'No' }
    $stTone = switch (V $r.Status) { 'Done' { 'OK' } 'Failed' { 'FAIL' } default { 'WARN' } }
    $res = if ((V $r.Status) -eq 'Done') { 'Patched' } else { V $r.Status }
    [void]$sb.Append('<tr>' + (PlainCell "<b>$(E $r.ServerName)</b>" 'white-space:nowrap') + (Cell $res $stTone 'font-weight:600') +
        (PlainCell $ver 'white-space:nowrap') + (Cell $backup '') + (Cell $health '') + (Cell $dbs.t $(if ($dbs.w) { $dbs.w } else { 'NONE' }) 'white-space:nowrap') + (Cell $chk '') +
        (Cell $rb $(if ($rb -eq 'Yes') { 'WARN' } else { 'OK' })) + '</tr>')
}
[void]$sb.Append('</table>')

# AG primaries at the end of the run
if ($ags -and $ags.Rows.Count) {
    $agTxt = ($ags.Rows | ForEach-Object {
        $p = if ((V $_.Status) -match '^OK (.+?) is primary') { $matches[1] } elseif ((V $_.Status) -match '^OK left on (\S+)') { $matches[1] } else { V $_.KeepPrimary }
        $tn = Get-Tone (V $_.Status)
        "<b>$(E $_.AGName)</b> primary on $(E $p) <span style=`"color:$($Tones[$tn].fg);font-weight:600`">$((Word (V $_.Status)))</span>"
    }) -join ' &nbsp;&middot;&nbsp; '
    [void]$sb.Append("<div style=`"font-size:13px;color:#202124;margin:10px 2px 0 2px`">Availability groups: $agTxt</div>")
}

$sysNames = 'master', 'model', 'msdb'
[void]$sb.Append((Section 'Database details'))
foreach ($r in $rows) {
    $x = $dbLists[[int]$r.run_server_id]; $list = $x.L; $basis = $x.B
    $isDone = (V $r.Status) -eq 'Done'
    $when = if ($r.EndedDT -is [DBNull]) { '' } else { ([datetime]$r.EndedDT).ToString('ddd MM/dd HH:mm') }
    $before = V $r.BuildBefore; $after = V $r.BuildAfter
    $ver = if ($after -and $after -ne $before) { "$(E $before) &rarr; <b>$(E $after)</b>" } elseif ($after) { E $after } else { E $before }
    $lbl = 'padding:6px 10px;font-size:13px;color:#5f6368;width:150px;border-top:1px solid #e0e0e0;vertical-align:top'
    $val = 'padding:6px 10px;font-size:13px;border-top:1px solid #e0e0e0'
    $patchedHtml = if ($isDone) { "<span style=`"color:$($Tones.OK.fg);font-weight:600`">&#10004; Yes</span> &nbsp;$(E $when)" }
                   else { "<span style=`"color:$($Tones.FAIL.fg);font-weight:600`">&#10008; No</span> &nbsp;$(E $r.Status)" }
    [void]$sb.Append(@"
<table width="100%" cellpadding="0" cellspacing="0" style="border:1px solid #dadce0;margin:0 0 12px 0">
<tr><td colspan="2" style="background:#f1f3f4;padding:8px 10px;font-size:14px"><b>$(E $r.ServerName)</b>$(if (V $r.Application) { " &middot; $(E $r.Application)" })</td></tr>
<tr><td style="$lbl">Patched</td><td style="$val">$patchedHtml</td></tr>
<tr><td style="$lbl">SQL Server version</td><td style="$val">$ver</td></tr>
<tr><td style="$lbl">Databases</td><td style="$val">
"@)
    if ($null -eq $list) {
        [void]$sb.Append("<span style=`"color:$($Tones.WARN.fg)`">could not connect to list the databases</span>")
    } else {
        $list = @($list)
        $online = @($list | Where-Object { $_.Status -ne 'FAIL' }).Count
        $sumTone = if ($online -eq $list.Count) { 'OK' } else { 'FAIL' }
        [void]$sb.Append("<span style=`"color:$($Tones[$sumTone].fg);font-weight:600`">$online of $($list.Count) online</span> <span style=`"color:#80868b;font-size:12px`">($basis)</span>")
        [void]$sb.Append('<table cellpadding="0" cellspacing="0" style="margin-top:4px">')
        $ordered = @($list | Where-Object { $_.DatabaseName -notin $sysNames }) + @($list | Where-Object { $_.DatabaseName -in $sysNames })
        foreach ($d in $ordered) {
            $st = V $d.Status
            if ((V $d.CheckDb) -like 'FAIL*') { $st = 'FAIL' }
            $c = $Tones[$(if ($st) { $st } else { 'OK' })]
            $mark = switch ($st) { 'FAIL' { '&#10008; ' + $(if ((V $d.State) -and (V $d.State) -ne 'ONLINE') { E $d.State } else { 'Problem' }) } 'WARN' { '&#9888; Online' } default { '&#10004; Online' } }
            $notes = @()
            if (V $d.AGName) { $notes += "AG $(V $d.AGName) $(V $d.AGSync)" }
            if (V $d.Detail) { $notes += V $d.Detail }
            if ((V $d.CheckDb) -and (V $d.CheckDb) -notlike 'OK*') { $notes += 'CHECKDB ' + (V $d.CheckDb) }
            $name = E $d.DatabaseName; if ($d.DatabaseName -in $sysNames) { $name = "<span style=`"color:#5f6368`">$name</span>" }
            [void]$sb.Append("<tr><td style=`"padding:2px 14px 2px 0;font-size:13px`">$name</td><td style=`"padding:2px 14px 2px 0;font-size:12px;color:$($c.fg);white-space:nowrap`">$mark</td><td style=`"padding:2px 0;font-size:12px;color:#5f6368`">$(E ($notes -join '; '))</td></tr>")
        }
        [void]$sb.Append('</table>')
    }
    [void]$sb.Append('</td></tr></table>')
}

[void]$sb.Append(@"
<div style="font-size:11px;color:#80868b;margin-top:16px;border-top:1px solid #e0e0e0;padding-top:8px">
Patch Administration &middot; full details: Patch Runs tab, run $RunId
</div>
</td></tr></table></td></tr></table></body></html>
"@)

$html = $sb.ToString()

$subject = "[Patch Administration] Run $RunId $(if ($tone -eq 'OK') { 'OK' } elseif ($tone -eq 'WARN') { 'action needed' } else { 'FAILED' }) - " +
    "$($patched.Count) of $($rows.Count) patched" +
    $(if ($nFail) { ", $nFail failed" }) +
    $(if ($skipped.Count) { ", $($skipped.Count) skipped" }) +
    $(if ($reboot.Count) { ", $($reboot.Count) reboot needed" })

if ($OutFile) { [System.IO.File]::WriteAllText($OutFile, $html, (New-Object System.Text.UTF8Encoding $true)) }
if ($MailTo) {
    $cn = New-Object System.Data.SqlClient.SqlConnection ($adminCs -replace "Initial Catalog=[^;]+", 'Initial Catalog=msdb'); $cn.Open()
    try {
        $cmd = $cn.CreateCommand()
        $cmd.CommandText = "EXEC msdb.dbo.sp_send_dbmail @profile_name = @p, @recipients = @to, @subject = @s, @body = @b, @body_format = 'HTML'"
        [void]$cmd.Parameters.AddWithValue('@p', $MailProfile)
        [void]$cmd.Parameters.AddWithValue('@to', $MailTo)
        [void]$cmd.Parameters.AddWithValue('@s', $subject)
        $pb = $cmd.Parameters.Add('@b', [System.Data.SqlDbType]::NVarChar, -1); $pb.Value = $html
        [void]$cmd.ExecuteNonQuery()
    } finally { $cn.Close() }
}
if ($SubjectOnly) { return $subject }
[pscustomobject]@{ Subject = $subject; Tone = $tone; Sent = [bool]$MailTo; OutFile = $OutFile }
