<#
.SYNOPSIS
    "Your server is patched" mail for application owners (the app's Notify App Owners button).
    Only patched confirmation + a LIVE check that every database is online, then asks the owners to check their
    application connections and to page the on-call DBA if anything is wrong.
    Refuses to send when a selected server is not patched or any database is not ONLINE right now.

.EXAMPLE
    .\AppOwnerNotice.ps1 -RunId 4 -AdminServer SQLADMIN01 -OutFile C:\Temp\notice.html          # preview only
    .\AppOwnerNotice.ps1 -RunId 4 -AdminServer SQLADMIN01 -RunServerIds 4,5 -MailTo owner@example.com
#>
param(
    [Parameter(Mandatory)][int]$RunId,
    [Parameter(Mandatory)][string]$AdminServer,
    [string]$AdminDb = 'Admin',
    [string]$RunServerIds,                    # comma separated patch.PatchRunServer ids; empty = every patched server of the run
    [string]$MailTo,                          # empty = do not send
    [string]$Cc,
    [string]$ReplyTo,
    [string]$MailProfile = 'DBA_Mail_Profile',
    [string]$DbaContact = 'page the on-call DBA',
    [string]$OutFile
)
$ErrorActionPreference = 'Stop'
$adminCs = "Data Source=$AdminServer;Initial Catalog=$AdminDb;Integrated Security=True;Application Name=Patch Administration Notice"

function Get-Rows([string]$Cs, [string]$Sql, [hashtable]$P = @{}) {
    $cn = New-Object System.Data.SqlClient.SqlConnection $Cs; $cn.Open()
    try {
        $cmd = $cn.CreateCommand(); $cmd.CommandText = $Sql; $cmd.CommandTimeout = 60
        foreach ($k in $P.Keys) { [void]$cmd.Parameters.AddWithValue("@$k", $P[$k]) }
        $dt = New-Object System.Data.DataTable; $dt.Load($cmd.ExecuteReader()); return ,$dt
    } finally { $cn.Close() }
}
function E($v) { if ($null -eq $v -or $v -is [DBNull]) { '' } else { [System.Net.WebUtility]::HtmlEncode([string]$v) } }
function V($v) { if ($null -eq $v -or $v -is [DBNull]) { '' } else { [string]$v } }

$srv = Get-Rows $adminCs @"
SELECT rs.run_server_id, rs.ServerName, rs.Status, rs.BuildAfter, rs.TargetLabel, rs.EndedDT, s.Application, s.RebootPending
FROM patch.PatchRunServer rs LEFT JOIN patch.Server s ON s.server_id = rs.server_id
WHERE rs.run_id = @r ORDER BY rs.Seq
"@ @{ r = $RunId }
$rows = @($srv.Rows)
if ($RunServerIds) {
    $ids = @($RunServerIds -split '[,; ]+' | Where-Object { $_ } | ForEach-Object { [int]$_ })
    $rows = @($rows | Where-Object { [int]$_.run_server_id -in $ids })
} else { $rows = @($rows | Where-Object { $_.Status -eq 'Done' }) }
if ($rows.Count -eq 0) { throw "No patched servers selected in run $RunId." }

$problems = @()
$servers = foreach ($r in $rows) {
    if ($r.Status -ne 'Done') { $problems += "$($r.ServerName) is not patched (status $($r.Status))"; continue }
    # live: every database must be ONLINE now (AG secondary copies count as online)
    try {
        $dbs = @((Get-Rows "Data Source=$($r.ServerName);Initial Catalog=master;Integrated Security=True;Connect Timeout=15;Application Name=Patch Administration Notice" @"
SELECT d.name, d.database_id, d.state_desc,
       CASE WHEN h.database_id IS NULL THEN 0 ELSE 1 END AS InAG
FROM sys.databases d LEFT JOIN sys.dm_hadr_database_replica_states h ON h.database_id = d.database_id AND h.is_local = 1
WHERE d.database_id <> 2 AND d.source_database_id IS NULL ORDER BY d.name
"@).Rows)
        $ver = (Get-Rows "Data Source=$($r.ServerName);Initial Catalog=master;Integrated Security=True;Connect Timeout=15" "SELECT CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(30)) AS v, CAST(SERVERPROPERTY('ProductUpdateLevel') AS nvarchar(30)) AS u").Rows[0]
    } catch { $problems += "$($r.ServerName): cannot connect to check the databases ($($_.Exception.Message.Trim()))"; continue }
    $bad = @($dbs | Where-Object { $_.state_desc -ne 'ONLINE' -and -not ($_.state_desc -eq 'RESTORING' -and $_.InAG -eq 1) })
    if ($bad.Count) { $problems += "$($r.ServerName): database(s) not online: " + (($bad | ForEach-Object { "$($_.name) ($($_.state_desc))" }) -join ', ') }
    [pscustomobject]@{
        Name = [string]$r.ServerName; App = V $r.Application; Done = $r.EndedDT
        Version = ((V $ver.v) + $(if (V $ver.u) { " ($(V $ver.u))" }))
        User = @($dbs | Where-Object { [int]$_.database_id -gt 4 }); SysCount = @($dbs | Where-Object { [int]$_.database_id -le 4 }).Count
    }
}
if ($problems.Count) { throw ("Not sent - fix these first:`n - " + ($problems -join "`n - ")) }
$servers = @($servers)

# ------------------------------------------------------------------ HTML (plain, for non-DBA readers)
$font = 'font-family:Segoe UI,Arial,sans-serif'
$ok = '#137333'; $okBg = '#e6f4ea'
$sb = New-Object System.Text.StringBuilder
[void]$sb.Append(@"
<!DOCTYPE html><html><head><meta charset="utf-8"><title>SQL Server patching complete</title></head>
<body style="margin:0;padding:0;background:#f6f7f9;$font">
<table width="100%" cellpadding="0" cellspacing="0" style="background:#f6f7f9"><tr><td align="center" style="padding:16px 8px">
<table width="100%" cellpadding="0" cellspacing="0" style="max-width:760px;background:#ffffff;border:1px solid #dadce0;$font">
<tr><td style="background:$ok;color:#ffffff;padding:14px 20px">
  <div style="font-size:20px;font-weight:600">SQL Server patching complete</div>
  <div style="font-size:13px;margin-top:3px;opacity:.95">All databases are online</div>
</td></tr>
<tr><td style="padding:16px 20px;font-size:14px;color:#202124">
<p style="margin:0 0 12px 0">Hello,</p>
<p style="margin:0 0 14px 0">The scheduled SQL Server patching for the server(s) below is <b>complete</b>. SQL Server is running on the new version and <b>every database is online</b>.</p>
"@)
foreach ($s in $servers) {
    $when = if ($s.Done -is [DBNull] -or $null -eq $s.Done) { '' } else { ([datetime]$s.Done).ToString('ddd MM/dd/yyyy HH:mm') }
    [void]$sb.Append(@"
<table width="100%" cellpadding="0" cellspacing="0" style="border:1px solid #dadce0;margin:0 0 14px 0">
<tr><td colspan="2" style="background:#f1f3f4;padding:8px 10px;font-size:14px"><b>$(E $s.Name)</b>$(if ($s.App) { " &middot; $(E $s.App)" })</td></tr>
<tr><td style="padding:6px 10px;font-size:13px;color:#5f6368;width:160px;border-top:1px solid #e0e0e0">Patched</td><td style="padding:6px 10px;font-size:13px;border-top:1px solid #e0e0e0"><span style="color:$ok;font-weight:600">&#10004; Yes</span> &nbsp;$(E $when)</td></tr>
<tr><td style="padding:6px 10px;font-size:13px;color:#5f6368;border-top:1px solid #e0e0e0">SQL Server version</td><td style="padding:6px 10px;font-size:13px;border-top:1px solid #e0e0e0">$(E $s.Version)</td></tr>
<tr><td style="padding:6px 10px;font-size:13px;color:#5f6368;border-top:1px solid #e0e0e0;vertical-align:top">Databases</td><td style="padding:6px 10px;font-size:13px;border-top:1px solid #e0e0e0">
"@)
    if ($s.User.Count) {
        [void]$sb.Append("<span style=`"color:$ok;font-weight:600`">$($s.User.Count) of $($s.User.Count) online</span><br>")
        [void]$sb.Append('<table cellpadding="0" cellspacing="0" style="margin-top:4px">')
        foreach ($d in $s.User) { [void]$sb.Append("<tr><td style=`"padding:2px 12px 2px 0;font-size:13px`">$(E $d.name)</td><td style=`"padding:2px 0;font-size:12px;color:$ok`">&#10004; Online</td></tr>") }
        [void]$sb.Append('</table>')
    } else { [void]$sb.Append("<span style=`"color:$ok;font-weight:600`">All online</span> (no application databases on this server)") }
    [void]$sb.Append('</td></tr></table>')
}
[void]$sb.Append(@"
<table width="100%" cellpadding="0" cellspacing="0" style="margin:4px 0 14px 0"><tr><td style="width:4px;background:#1a4fb0"></td>
<td style="background:#e8f0fe;padding:10px 12px;font-size:14px;color:#202124">
<b>Please check your application now</b> &mdash; confirm it connects to the database and works normally.<br>
If anything is not working, <b>$(E $DbaContact)</b> right away.
</td></tr></table>
<p style="margin:0;font-size:14px">Thank you,<br>Database Administration team</p>
</td></tr></table></td></tr></table></body></html>
"@)
$html = $sb.ToString()
$names = ($servers | ForEach-Object { $_.Name }) -join ', '
$apps = @($servers | Where-Object App | ForEach-Object App | Select-Object -Unique)
$subject = "SQL Server patching complete - $(if ($apps.Count) { ($apps -join ', ') + ' - ' })$names - all databases online"
if ($subject.Length -gt 250) { $subject = $subject.Substring(0, 247) + '...' }

if ($OutFile) { [System.IO.File]::WriteAllText($OutFile, $html, (New-Object System.Text.UTF8Encoding $true)) }
if ($MailTo) {
    $cn = New-Object System.Data.SqlClient.SqlConnection ($adminCs -replace "Initial Catalog=[^;]+", 'Initial Catalog=msdb'); $cn.Open()
    try {
        $cmd = $cn.CreateCommand()
        $cmd.CommandText = "EXEC msdb.dbo.sp_send_dbmail @profile_name = @p, @recipients = @to, @copy_recipients = @cc, @reply_to = @rt, @subject = @s, @body = @b, @body_format = 'HTML'"
        [void]$cmd.Parameters.AddWithValue('@p', $MailProfile)
        [void]$cmd.Parameters.AddWithValue('@to', $MailTo)
        [void]$cmd.Parameters.AddWithValue('@cc', $(if ($Cc) { $Cc } else { [DBNull]::Value }))
        [void]$cmd.Parameters.AddWithValue('@rt', $(if ($ReplyTo) { $ReplyTo } else { [DBNull]::Value }))
        [void]$cmd.Parameters.AddWithValue('@s', $subject)
        $pb = $cmd.Parameters.Add('@b', [System.Data.SqlDbType]::NVarChar, -1); $pb.Value = $html
        [void]$cmd.ExecuteNonQuery()
    } finally { $cn.Close() }
    # record who was told (column exists from schema v1.9)
    try {
        $ids = ($rows | ForEach-Object { [int]$_.run_server_id }) -join ','
        $null = Get-Rows $adminCs "IF COL_LENGTH('patch.PatchRunServer','OwnerNotifiedDT') IS NOT NULL EXEC sp_executesql N'UPDATE patch.PatchRunServer SET OwnerNotifiedDT = SYSDATETIME(), OwnerNotifiedTo = @to WHERE run_server_id IN ($ids)', N'@to nvarchar(1000)', @to = @to; SELECT 1 AS x" @{ to = $MailTo }
    } catch { }
}
$subject
