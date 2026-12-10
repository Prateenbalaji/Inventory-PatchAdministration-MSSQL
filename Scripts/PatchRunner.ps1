<#
.SYNOPSIS
    Patch Administration runner: patches the servers of one patch.PatchRun, one at a time, and writes
    every step to patch.PatchRunServer / patch.PatchRunLog so the app can show live progress.

    Per server:  Prechecks -> Copying -> Installing -> (Restarting) -> Verifying -> Done | Skipped | Failed
    Runs as the logged-on DBA (Windows auth to SQL, WinRM and \\HOST\C$). Nothing is stored.

.EXAMPLE
    .\PatchRunner.ps1 -RunId 12 -AdminServer SQLADMIN01 -Repository \\fileserver\SQL_Source
#>
param(
    [Parameter(Mandatory)][int]$RunId,
    [Parameter(Mandatory)][string]$AdminServer,
    [string]$AdminDb = 'Admin',
    [Parameter(Mandatory)][string]$Repository,
    [string]$CredentialFile,            # patch account: "user`nDPAPI(base64)" written by the app (only this user on this PC can read it)
    [switch]$NoCopyFallback,            # fail instead of copying to C$ when a server cannot reach the share
    [int]$InstallTimeoutMin = 180,
    [int]$RebootTimeoutMin = 30,
    [int]$BackupTimeoutMin = 240,
    [string]$AlertMailTo = 'sql-alerts@example.com',   # detail mail when post-patch health FAILS (or backup fails)
    [string]$MailProfile = 'DBA_Mail_Profile',             # Database Mail profile on the Admin (DBA) server
    [string]$PageJob = 'Page DBA',                        # Agent job on the Admin server that pages the on-call DBA
    [string]$AdHocJob = 'DBA - Backup - Ad hoc',         # MSX master job (Inventory target job) for the pre-patch backup
    [string]$RubrikJob = '',                             # no longer used (Rubrik removed 12/02/2026) - accepted so older scheduled tasks still start
    [string]$SystemBackupDirectory = '\\fileserver\sql-backup',  # copy-only SYSTEM_DATABASES right before install
    [int]$HealthSettleMin = 10,                # post-patch: re-check a FAIL for up to this long (Agent delayed start, AG reconnect)
    [string]$ReportMailTo = '',                # HTML run summary (Scripts\RunReport.ps1) mailed at the end of every run; empty = PatchRun.ReportMailTo
    [string]$AppOwnerCc = '',                  # app owner mails (patch.PatchRunNotify): Cc + Reply-To
    [string]$AppOwnerDbaContact = 'page the on-call DBA',
    [int]$RunServerId = 0,                     # internal: patch only this server (a worker started by the main runner); 0 = main runner
    [int]$AdminRetryMin = 30                   # Admin DB unreachable: keep retrying this long before giving up
)
$ErrorActionPreference = 'Stop'
$Host.UI.RawUI.WindowTitle = if ($RunServerId) { "Patch Administration - run $RunId server $RunServerId" } else { "Patch Administration - patch run $RunId" }
$adminCs = "Data Source=$AdminServer;Initial Catalog=$AdminDb;Integrated Security=True;Application Name=Patch Administration Runner"

# ------------------------------------------------------------------ SQL helpers
function Get-TargetCs([string]$Instance, [string]$Db = 'master') {
    "Data Source=$Instance;Initial Catalog=$Db;Integrated Security=True;Connect Timeout=15;Application Name=Patch Administration Runner"
}

function Invoke-Sql([string]$Cs, [string]$Sql, [hashtable]$P = @{}, [switch]$NonQuery, [int]$Timeout = 120) {
    $cn = New-Object System.Data.SqlClient.SqlConnection $Cs
    $cn.Open()
    try {
        $cmd = $cn.CreateCommand(); $cmd.CommandText = $Sql; $cmd.CommandTimeout = $Timeout
        foreach ($k in $P.Keys) { $v = $P[$k]; if ($null -eq $v) { $v = [DBNull]::Value }; [void]$cmd.Parameters.AddWithValue("@$k", $v) }
        if ($NonQuery) { [void]$cmd.ExecuteNonQuery(); return }
        $dt = New-Object System.Data.DataTable
        $dt.Load($cmd.ExecuteReader())
        return ,$dt
    } finally { $cn.Close() }
}

function Invoke-AdminSql([string]$Sql, [hashtable]$P = @{}, [switch]$NonQuery) {
    # The Admin DB can be briefly unreachable (restart, failover, script upgrade mode): wait for it - up to
    # $AdminRetryMin - instead of dying and leaving the run stuck as Running.
    $deadline = (Get-Date).AddMinutes($AdminRetryMin); $warned = $false
    while ($true) {
        try {
            $cn = New-Object System.Data.SqlClient.SqlConnection $adminCs
            $cn.Open()
            try {
                $cmd = $cn.CreateCommand(); $cmd.CommandText = $Sql; $cmd.CommandTimeout = 60
                foreach ($k in $P.Keys) { $v = $P[$k]; if ($null -eq $v) { $v = [DBNull]::Value }; [void]$cmd.Parameters.AddWithValue("@$k", $v) }
                if ($NonQuery) { [void]$cmd.ExecuteNonQuery(); return }
                $dt = New-Object System.Data.DataTable
                $dt.Load($cmd.ExecuteReader())
                return ,$dt
            } finally { $cn.Close() }
        } catch {
            $ex = $_.Exception
            while ($ex -and -not ($ex -is [System.Data.SqlClient.SqlException])) { $ex = $ex.InnerException }
            $transient = $ex -and ($ex.Number -in -2, 2, 53, 64, 121, 233, 4060, 10053, 10054, 10060, 10061, 11001, 18401, 40613 -or $ex.Class -ge 20)
            if (-not $transient -or (Get-Date) -gt $deadline) { throw }
            if (-not $warned) { Write-Host ("{0:HH:mm:ss} Admin DB {1} not reachable ({2}) - waiting for it, up to {3} min" -f (Get-Date), $AdminServer, $ex.Number, $AdminRetryMin) -ForegroundColor Yellow; $warned = $true }
            Start-Sleep -Seconds 15
        }
    }
}

function Write-RunLog([object]$RsId, [string]$Message, [string]$Level = 'Info') {
    $color = @{ Info = 'Gray'; Warn = 'Yellow'; Error = 'Red'; Ok = 'Green' }[$Level]
    Write-Host ("{0:HH:mm:ss} {1}" -f (Get-Date), $Message) -ForegroundColor $color
    try {
        Invoke-AdminSql "INSERT patch.PatchRunLog (run_id, run_server_id, Level, Message) VALUES (@r, @s, @l, @m)" `
            @{ r = $RunId; s = $RsId; l = $Level; m = $Message } -NonQuery
    } catch { Write-Host "  (could not write log to Admin DB: $($_.Exception.Message))" -ForegroundColor DarkYellow }
}

function Set-ServerState([int]$RsId, [string]$Status, [string]$Step, [hashtable]$Extra = @{}, [switch]$NoLog) {
    $set = "Status = @st, Step = @step, LastUpdateDT = SYSDATETIME()"
    if ($Status -eq 'Prechecks') { $set += ", StartedDT = SYSDATETIME()" }
    if ($Status -in 'Done', 'Skipped', 'Failed', 'Cancelled') { $set += ", EndedDT = SYSDATETIME()" }
    $p = @{ id = $RsId; st = $Status; step = $Step }
    foreach ($k in $Extra.Keys) { $set += ", $k = @$k"; $p[$k] = $Extra[$k] }
    Invoke-AdminSql "UPDATE patch.PatchRunServer SET $set WHERE run_server_id = @id" $p -NonQuery
    if ($NoLog) { Write-Host ("{0:HH:mm:ss} {1}" -f (Get-Date), $Step) -ForegroundColor DarkGray; return }
    Write-RunLog $RsId "[$Status] $Step" $(if ($Status -eq 'Failed') { 'Error' } elseif ($Status -in 'Done') { 'Ok' } elseif ($Status -eq 'Skipped') { 'Warn' } else { 'Info' })
}

function Test-Cancelled { (Invoke-AdminSql "SELECT Status FROM patch.PatchRun WHERE run_id = @r" @{ r = $RunId }).Rows[0].Status -eq 'Cancelled' }

# ------------------------------------------------------------------ target SQL helpers
function Get-SqlState([string]$Instance) {
    $cn = New-Object System.Data.SqlClient.SqlConnection "Data Source=$Instance;Initial Catalog=master;Integrated Security=True;Connect Timeout=15;Application Name=Patch Administration Runner"
    $cn.Open()
    try {
        $cmd = $cn.CreateCommand()
        $cmd.CommandText = @"
SELECT CAST(@@SERVERNAME AS nvarchar(256)) AS SqlName,
       CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(50)) AS Build,
       CAST(SERVERPROPERTY('ProductUpdateLevel') AS nvarchar(50)) AS UpdateLevel,
       CAST(ISNULL(SERVERPROPERTY('IsHadrEnabled'),0) AS int) AS Hadr,
       CASE WHEN OBJECT_ID('sys.dm_hadr_availability_replica_states') IS NULL THEN 0
            ELSE (SELECT COUNT(*) FROM sys.dm_hadr_availability_replica_states WHERE is_local = 1 AND role_desc = 'PRIMARY') END AS PrimaryCount
"@
        $r = $cmd.ExecuteReader(); [void]$r.Read()
        [pscustomobject]@{ SqlName = $r['SqlName']; Build = $r['Build']; UpdateLevel = $(if ($r['UpdateLevel'] -is [DBNull]) { '' } else { $r['UpdateLevel'] }); Hadr = $r['Hadr']; PrimaryCount = $r['PrimaryCount'] }
    } finally { $cn.Close() }
}

# 13.3.7024.30 (2016 SP file) and 13.0.7024.30 compare equal: major + build + revision only
function ConvertTo-Build([string]$s) {
    if ($s -match '^(\d+)\.\d+\.(\d+)(?:\.(\d+))?') { [version]::new([int]$matches[1], 0, [int]$matches[2], $(if ($matches[3]) { [int]$matches[3] } else { 0 })) }
}

# Pending Windows reboot on the host: the same signals SQL setup's RebootRequiredCheck looks at (our switches skip that rule).
function Get-PendingReboot([string]$HostName) {
    @(Invoke-Command -ComputerName $HostName @credArgs -ErrorAction Stop -ScriptBlock {
        $r = @()
        if (Test-Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending') { $r += 'Windows servicing (CBS)' }
        if (Test-Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired') { $r += 'Windows Update' }
        $pf = @((Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager' -Name PendingFileRenameOperations -ErrorAction SilentlyContinue).PendingFileRenameOperations)
        $n = @($pf | Where-Object { $_ }).Count
        if ($n -gt 0) { $r += "$n pending file rename(s)" }
        $a = (Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\ComputerName\ActiveComputerName' -ErrorAction SilentlyContinue).ComputerName
        $p = (Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\ComputerName\ComputerName' -ErrorAction SilentlyContinue).ComputerName
        if ($a -and $p -and $a -ne $p) { $r += 'computer rename' }
        $r
    })
}

function Set-ServerReboot([int]$ServerId, [bool]$Pending, [string]$Reason) {
    Invoke-AdminSql "UPDATE patch.Server SET RebootPending = @p, RebootPendingReason = @r, RebootCheckDT = SYSDATETIME() WHERE server_id = @id" `
        @{ p = $Pending; r = $(if ($Pending) { $Reason } else { $null }); id = $ServerId } -NonQuery
}

function Wait-Sql([string]$Instance) {
    for ($i = 1; $i -le 20; $i++) { try { return Get-SqlState $Instance } catch { Start-Sleep -Seconds 30 } }
    $null
}

# ------------------------------------------------------------------ SQL health (Scripts\HealthCheck.sql, same as the app's Health Check)
$healthFile = Join-Path $PSScriptRoot 'HealthCheck.sql'
$healthSql = if (Test-Path -LiteralPath $healthFile) { Get-Content -LiteralPath $healthFile -Raw } else { $null }

# $SettleMin > 0 (post-patch): right after a restart SQL Agent may still be starting (Automatic - Delayed Start) and AG
# replicas are reconnecting, so a FAIL is re-checked every 30 s for up to $SettleMin minutes before it counts.
function Invoke-Health($s, [int]$RsId, [string]$Instance, [string]$Phase, [int]$SettleMin = 0) {
    if (-not $healthSql) { Write-RunLog $RsId "HealthCheck.sql not found next to the runner - $Phase health check skipped" 'Warn'; return $null }
    $sw = [Diagnostics.Stopwatch]::StartNew(); $tries = 0
    while ($true) {
        $tries++
        $status = 'FAIL'; $summary = ''; $detail = ''
        try {
            $t = Invoke-Sql (Get-TargetCs $Instance) $healthSql -Timeout 180
            $rows = @($t.Rows)
            $st = $rows | ForEach-Object { [string]$_.Status }
            $status = if ($st -contains 'FAIL') { 'FAIL' } elseif ($st -contains 'WARN') { 'WARN' } else { 'OK' }
            $bad = @($rows | Where-Object { $_.Status -ne 'OK' } | ForEach-Object { "$($_.Area): $($_.Detail)" })
            $summary = if ($bad.Count -eq 0) { 'All checks OK' } else { (($bad | Select-Object -First 4) -join '; ') + $(if ($bad.Count -gt 4) { " (+$($bad.Count - 4) more)" }) }
            $detail = ($rows | ForEach-Object { '{0,-5} {1,-14} {2}' -f $_.Status, $_.Area, $_.Detail }) -join "`n"
        } catch { $summary = "Health check could not run: $($_.Exception.Message.Trim())"; $detail = $summary }
        if ($status -ne 'FAIL' -or $sw.Elapsed.TotalMinutes -ge $SettleMin) { break }
        Set-ServerState $RsId 'Verifying' ("Waiting for {0} to settle after restart ({1:mm\:ss} of {2} min): {3}" -f $Instance, $sw.Elapsed, $SettleMin, $summary) -NoLog
        Start-Sleep -Seconds 30
    }
    if ($tries -gt 1) { $summary += $(if ($status -eq 'FAIL') { " (still failing after $SettleMin min)" } else { " (after {0:N0} min settling)" -f $sw.Elapsed.TotalMinutes }) }
    if ($summary.Length -gt 1000) { $summary = $summary.Substring(0, 997) + '...' }
    $col = if ($Phase -eq 'Pre') { 'PreHealth' } else { 'PostHealth' }
    Invoke-AdminSql @"
INSERT patch.HealthCheck (server_id, run_server_id, Phase, Status, Summary, Detail) VALUES (@sid, @rs, @ph, @st, @sum, @det);
UPDATE patch.Server SET HealthStatus = @st, HealthDT = SYSDATETIME(), HealthSummary = @sum WHERE server_id = @sid;
UPDATE patch.PatchRunServer SET $col = @st WHERE run_server_id = @rs;
INSERT patch.CheckLog (server_id, CheckType, Success, Detail) VALUES (@sid, 'Health', CASE WHEN @st = 'FAIL' THEN 0 ELSE 1 END, @log);
"@ @{ sid = [int]$s.server_id; rs = $RsId; ph = $Phase; st = $status; sum = $summary; det = $detail; log = "Health ($Phase-patch, run $RunId) $($status): $summary" } -NonQuery
    $lvl = @{ OK = 'Ok'; WARN = 'Warn'; FAIL = 'Error' }[$status]
    Write-RunLog $RsId "SQL health $($Phase.ToLower())-patch: $status - $summary`n$detail" $lvl
    [pscustomobject]@{ Status = $status; Summary = $summary; Detail = $detail }
}

# ------------------------------------------------------------------ alerts (Database Mail + 'Page DBA' job on the Admin/DBA server)
function Send-DbaAlert([object]$RsId, [string]$Subject, [string]$Body, [switch]$Page) {
    if ($AlertMode -eq 'None') { return }
    $msdbCs = "Data Source=$AdminServer;Initial Catalog=msdb;Integrated Security=True;Application Name=Patch Administration Runner"
    try {
        Invoke-Sql $msdbCs "EXEC msdb.dbo.sp_send_dbmail @profile_name = @p, @recipients = @to, @subject = @s, @body = @b" `
            @{ p = $MailProfile; to = $AlertMailTo; s = $Subject; b = $Body } -NonQuery
        Write-RunLog $RsId "Alert mail sent to $AlertMailTo : $Subject" 'Warn'
    } catch { Write-RunLog $RsId "Could not send the alert mail: $($_.Exception.Message.Trim())" 'Error' }
    if ($Page -and $AlertMode -eq 'Page') {
        # specific ServiceNow title: "ErrorAlert: PAGER - Patch - <what failed> <server> (run N)"; the job mails every unsent row
        $title = 'ErrorAlert: PAGER - Patch - ' + ($Subject -replace '^\[Patch Administration\]\s*', '')
        if ($title.Length -gt 255) { $title = $title.Substring(0, 252) + '...' }
        $pBody = $Body; if ($pBody.Length -gt 3500) { $pBody = $pBody.Substring(0, 3500) + "`n..." }
        $pBody += "`n`nFull details: mail '$Subject' to $AlertMailTo"
        $srvName = if ($RsId) { try { [string](Invoke-AdminSql "SELECT ServerName FROM patch.PatchRunServer WHERE run_server_id = @rs" @{ rs = $RsId }).Rows[0].ServerName } catch { $null } } else { $null }
        try {
            Invoke-AdminSql "IF OBJECT_ID('patch.PageRequest') IS NOT NULL INSERT patch.PageRequest (run_id, ServerName, Subject, Body) VALUES (@r, @n, @s, @b)" `
                @{ r = $RunId; n = $(if ($srvName) { $srvName } else { [DBNull]::Value }); s = $title; b = $pBody } -NonQuery
        } catch { Write-RunLog $RsId "Could not queue the page text (the page goes out with the generic title): $($_.Exception.Message.Trim())" 'Warn' }
        try {
            Invoke-Sql $msdbCs "EXEC msdb.dbo.sp_start_job @job_name = @j" @{ j = $PageJob } -NonQuery
            Write-RunLog $RsId "On-call DBA paged: '$title' (job '$PageJob' on $AdminServer)" 'Warn'
        } catch {
            $m = $_.Exception.Message.Trim()
            if ($m -match 'already running') { Write-RunLog $RsId "On-call DBA paged: '$title' (job '$PageJob' was already running and sends it)" 'Warn' }
            else { Write-RunLog $RsId "Could not start '$PageJob' on $AdminServer : $m" 'Error' }
        }
    }
}

# ------------------------------------------------------------------ pre-patch backup
function Set-BackupStatus([int]$RsId, [string]$Text) {
    Invoke-AdminSql "UPDATE patch.PatchRunServer SET BackupStatus = @b WHERE run_server_id = @id" @{ b = $Text; id = $RsId } -NonQuery
}

function Get-InventoryInstanceId($s, [string]$SqlName) {
    $r = Invoke-AdminSql "SELECT TOP (1) instance_id FROM dbo.tb_Instance WHERE [@@servername] = @n AND ignore = 0" @{ n = $SqlName }
    if ($r.Rows.Count -gt 0) { return [int]$r.Rows[0].instance_id }
    $r = Invoke-AdminSql "SELECT instance_id FROM patch.Server WHERE server_id = @id AND instance_id IS NOT NULL" @{ id = [int]$s.server_id }
    if ($r.Rows.Count -gt 0) { return [int]$r.Rows[0].instance_id }
    $null
}

# every ONLINE user database needs a FULL backup finished after $Since.
# AG databases: one backup per AG is enough (same data on every replica). The backup job (Ola DatabaseBackup) skips an AG
# database on a replica that is not the AG's preferred backup replica (automated_backup_preference), so there it counts as
# covered by the preferred replica. Whether the AG database really HAS a fresh backup is enforced right before the failover
# onto the patched replica (Test-AgBackups) - that is when the database gets upgraded.
function Test-FreshBackups([string]$Instance, [datetime]$Since) {
    $t = Invoke-Sql (Get-TargetCs $Instance) @"
SELECT d.name,
       CASE WHEN h.database_id IS NULL THEN 0 ELSE 1 END AS InAG,
       CASE WHEN h.database_id IS NULL THEN 1 ELSE sys.fn_hadr_backup_is_preferred_replica(d.name) END AS Preferred,
       (SELECT MAX(b.backup_finish_date) FROM msdb.dbo.backupset b WHERE b.database_name = d.name AND b.type = 'D' AND b.backup_finish_date >= @since) AS Fresh
FROM sys.databases d
LEFT JOIN sys.dm_hadr_database_replica_states h ON h.database_id = d.database_id AND h.is_local = 1
WHERE d.database_id > 4 AND d.state_desc = 'ONLINE' AND d.source_database_id IS NULL
"@ @{ since = $Since }
    $rows = @($t.Rows)
    if ($rows.Count -eq 0) { return [pscustomobject]@{ Status = 'OK'; Text = 'no user databases'; Missing = @() } }
    # missing = no fresh full here, and this replica was supposed to take it (non-AG, or AG preferred backup replica)
    $missing = @($rows | Where-Object { $_.Fresh -is [DBNull] -and [int]$_.Preferred -eq 1 } | ForEach-Object name)
    $elsewhere = @($rows | Where-Object { $_.Fresh -is [DBNull] -and [int]$_.Preferred -eq 0 } | ForEach-Object name)
    $here = $rows.Count - $missing.Count - $elsewhere.Count
    if ($missing.Count -gt 0) { return [pscustomobject]@{ Status = 'FAIL'; Text = "$here of $($rows.Count) backed up; NO backup for: $($missing -join ', ')"; Missing = $missing } }
    $txt = "all $($rows.Count) user databases backed up"
    if ($elsewhere.Count) { $txt = "$here backed up here + $($elsewhere.Count) AG database(s) on the AG's preferred backup replica ($($elsewhere -join ', '))" }
    [pscustomobject]@{ Status = 'OK'; Text = $txt; Missing = @() }
}

# Right before failing an AG over onto the patched replica: every database of the AG must have a FULL backup finished
# after $Since on SOME replica (msdb is per replica, so each replica's history is checked). No backup = no failover.
function Test-AgBackups([string]$Primary, [string]$Ag, [datetime]$Since) {
    $dbs = @((Invoke-Sql (Get-TargetCs $Primary) @"
SELECT adc.database_name AS name FROM sys.availability_databases_cluster adc
JOIN sys.availability_groups ag ON ag.group_id = adc.group_id WHERE ag.name = @ag
"@ @{ ag = $Ag }).Rows | ForEach-Object name)
    if ($dbs.Count -eq 0) { return [pscustomobject]@{ Status = 'OK'; Text = "AG $Ag has no databases" } }
    $found = @{}
    $replicas = @($Primary) + @(Get-AgReplicas $Primary $Ag | ForEach-Object Replica | Where-Object { $_ -ne $Primary })
    $unreachable = @()
    foreach ($r in $replicas) {
        try {
            foreach ($b in (Invoke-Sql (Get-TargetCs $r 'msdb') @"
SELECT b.database_name AS name, MAX(b.backup_finish_date) AS done FROM msdb.dbo.backupset b
WHERE b.type = 'D' AND b.backup_finish_date >= @since GROUP BY b.database_name
"@ @{ since = $Since }).Rows) {
                if ($b.name -in $dbs -and -not $found.ContainsKey($b.name)) { $found[$b.name] = "$r $(([datetime]$b.done).ToString('HH:mm'))" }
            }
        } catch { $unreachable += $r }
    }
    $missing = @($dbs | Where-Object { -not $found.ContainsKey($_) })
    $note = if ($unreachable.Count) { " (could not read backup history on $($unreachable -join ', '))" } else { '' }
    if ($missing.Count) {
        return [pscustomobject]@{ Status = 'FAIL'; Text = "AG $Ag : no full backup since $($Since.ToString('MM/dd HH:mm')) on any replica for $($missing -join ', ')$note" }
    }
    [pscustomobject]@{ Status = 'OK'; Text = "AG $Ag : all $($dbs.Count) database(s) backed up (" + (($dbs | ForEach-Object { "$_ on $($found[$_])" }) -join ', ') + ")$note" }
}

# Pre-patch backup = an Inventory MSX target job run One-time (app.sp_iTargetJob / sp_uTargetJob = the Inventory app's "add target
# job"); the DBA box's 'Start Target Jobs' (every minute) starts it at startDT, falling back to sp_start_job on the target.
#   AdHoc : 'DBA - Backup - Ad hoc'  (Ola copy-only FULL, synchronous -> job outcome + backup history)
#   (Rubrik was removed 12/02/2026 - a run that still says Rubrik uses the ad hoc job)
# Scheduled runs: the app already scheduled the job BackupLeadMin minutes before the window ($ScheduledStart); the runner only
# waits for it. Run Now: the runner schedules it 2 minutes from now and waits.
function Invoke-TargetJobBackup($s, [int]$RsId, [string]$Instance, [string]$SqlName, [string]$Method, [object]$ScheduledStart) {
    if ($Method -ne 'AdHoc') { Write-RunLog $RsId "Backup method '$Method' is no longer supported - using the ad hoc backup job '$AdHocJob'" 'Warn'; $Method = 'AdHoc' }
    $job = $AdHocJob
    $msdb = Get-TargetCs $Instance 'msdb'
    $jobSql = "SELECT COUNT(*) AS n FROM msdb.dbo.sysjobs WHERE name = @j"
    $opArgs = "@failureOperator = 'DBA SQL Alerts', @successOperator = 'DBA SQL Alerts'"

    if ($ScheduledStart -and $ScheduledStart -isnot [DBNull]) {
        $dt = [datetime]$ScheduledStart
        Write-RunLog $RsId "Pre-patch backup '$job' was scheduled for $($dt.ToString('ddd HH:mm')) (Inventory target job) - checking it"
    } else {
        $instId = Get-InventoryInstanceId $s $SqlName
        if (-not $instId) { return [pscustomobject]@{ Status = 'FAIL'; Text = "$SqlName not found in Inventory (dbo.tb_Instance)" } }
        $mj = Invoke-AdminSql "SELECT master_job_id FROM dbo.tb_MasterJob WHERE name = @n" @{ n = $job }
        if ($mj.Rows.Count -eq 0) { return [pscustomobject]@{ Status = 'FAIL'; Text = "master job '$job' not found in dbo.tb_MasterJob" } }
        $mjId = [int]$mj.Rows[0].master_job_id
        # enlist through Inventory with a start time far away, wait for the MSX download, then schedule 2 minutes from now
        $row = Invoke-AdminSql "SELECT ignore FROM dbo.tb_TargetJobSchedule WHERE master_job_id = @m AND instance_id = @i" @{ m = $mjId; i = $instId }
        if ($row.Rows.Count -eq 0 -or [bool]$row.Rows[0].ignore) {
            Set-ServerState $RsId 'Backup' "Adding Inventory target job '$job' for $SqlName"
            Invoke-AdminSql "DECLARE @dt smalldatetime = DATEADD(DAY, 1, GETDATE()); EXEC app.sp_iTargetJob @master_job_id = @m, @instance_id = @i, @frequency_id = 7, @startDT = @dt, @interval = NULL, @endDate = NULL, @endTime = NULL, $opArgs" `
                @{ m = $mjId; i = $instId } -NonQuery
        }
        $sw = [Diagnostics.Stopwatch]::StartNew()
        while ([int](Invoke-Sql $msdb $jobSql @{ j = $job }).Rows[0].n -eq 0) {
            if ($sw.Elapsed.TotalMinutes -gt 10) { return [pscustomobject]@{ Status = 'FAIL'; Text = "'$job' did not arrive on $SqlName from the MSX server within 10 min" } }
            Set-ServerState $RsId 'Backup' ("Waiting for MSX to download '$job' to $SqlName - {0:mm\:ss}" -f $sw.Elapsed) -NoLog
            Start-Sleep -Seconds 20
        }
        $dt = [datetime](Invoke-AdminSql "SELECT CAST(DATEADD(MINUTE, 2, DATEADD(MINUTE, DATEDIFF(MINUTE, 0, GETDATE()), 0)) AS smalldatetime) AS dt").Rows[0].dt
        Invoke-AdminSql "EXEC app.sp_uTargetJob @master_job_id = @m, @instance_id = @i, @frequency_id = 7, @startDT = @dt, @interval = NULL, @endDate = NULL, @endTime = NULL, $opArgs, @isEnabled = 1" `
            @{ m = $mjId; i = $instId; dt = $dt } -NonQuery
        Invoke-AdminSql "UPDATE patch.PatchRunServer SET BackupStartDT = @dt, BackupJob = @j WHERE run_server_id = @id" @{ dt = $dt; j = $job; id = $RsId } -NonQuery
        Set-ServerState $RsId 'Backup' "'$job' scheduled One-time at $($dt.ToString('HH:mm')) for $SqlName (Inventory target job)"
    }
    $since = $dt.AddMinutes(-1)
    # big servers: at least 3x their estimated backup time
    $est = 0
    try { if ($null -ne $s.BackupEstMin -and $s.BackupEstMin -isnot [DBNull]) { $est = [int]$s.BackupEstMin } } catch { }
    $timeoutMin = [Math]::Max($BackupTimeoutMin, 3 * $est)
    $deadline = $dt.AddMinutes($timeoutMin)
    if ([int](Invoke-Sql $msdb $jobSql @{ j = $job }).Rows[0].n -eq 0) {
        return [pscustomobject]@{ Status = 'FAIL'; Text = "'$job' is not on $SqlName (MSX download did not happen before the backup time)" }
    }

    # wait for the job to start, then to finish
    $actSql = @"
SELECT TOP (1) a.start_execution_date, a.stop_execution_date
FROM msdb.dbo.sysjobactivity a JOIN msdb.dbo.sysjobs j ON j.job_id = a.job_id
WHERE j.name = @j AND a.session_id = (SELECT MAX(session_id) FROM msdb.dbo.syssessions) AND a.start_execution_date >= @since
ORDER BY a.start_execution_date DESC
"@
    $kicked = $false
    while ($true) {
        $a = Invoke-Sql $msdb $actSql @{ j = $job; since = $since }
        if ($a.Rows.Count -gt 0 -and $a.Rows[0].stop_execution_date -isnot [DBNull]) { break }
        $running = $a.Rows.Count -gt 0
        if (-not $running -and -not $kicked -and (Get-Date) -gt $dt.AddMinutes(5)) {
            Write-RunLog $RsId "DBA box did not start '$job' within 5 min of $($dt.ToString('HH:mm')) - starting it directly on $SqlName" 'Warn'
            Invoke-Sql $msdb "EXEC msdb.dbo.sp_start_job @job_name = @j" @{ j = $job } -NonQuery
            $kicked = $true
        }
        if ((Get-Date) -gt $deadline) { return [pscustomobject]@{ Status = 'FAIL'; Text = "'$job' did not finish within $timeoutMin min of $($dt.ToString('HH:mm'))" } }
        $what = if ($running) { "Running '$job' on $SqlName - started $($a.Rows[0].start_execution_date.ToString('HH:mm'))" }
                elseif ((Get-Date) -lt $dt) { "Backup '$job' starts at $($dt.ToString('HH:mm')) on $SqlName" }
                else { "Waiting for '$job' to start on $SqlName (due $($dt.ToString('HH:mm')))" }
        Set-ServerState $RsId 'Backup' $what -NoLog
        Start-Sleep -Seconds 20
    }

    # job outcome = the backup step (1)
    $stepId = 1
    $h = Invoke-Sql $msdb @"
SELECT TOP (1) h.run_status, h.message FROM msdb.dbo.sysjobhistory h JOIN msdb.dbo.sysjobs j ON j.job_id = h.job_id
WHERE j.name = @j AND h.step_id = @step AND msdb.dbo.agent_datetime(h.run_date, h.run_time) >= @since
ORDER BY h.instance_id DESC
"@ @{ j = $job; step = $stepId; since = $since }
    $jobErr = $null
    if ($h.Rows.Count -gt 0 -and [int]$h.Rows[0].run_status -ne 1) {
        $msg = ([string]$h.Rows[0].message); if ($msg.Length -gt 300) { $msg = $msg.Substring(0, 300) + '...' }
        $jobErr = "'$job' failed: $msg"
        return [pscustomobject]@{ Status = 'FAIL'; Text = $jobErr }
    }
    Test-FreshBackups $Instance $since

}

# ------------------------------------------------------------------ system databases: copy-only right before install
# A CU's upgrade scripts change master / msdb, so they are backed up as late as possible: plain BACKUP ... COPY_ONLY,
# CHECKSUM (the SQL service account writes the file - no double hop; an Ola DatabaseBackup that calls a linked server and
# fails from a remote session). Same share and Ola folder layout as the ad hoc job so the housekeeping cleans it up:
#   <dir>\<SERVER$INSTANCE>\<db>\FULL_COPY_ONLY\<SERVER$INSTANCE>_<db>_FULL_COPY_ONLY_yyyyMMdd_HHmmss.bak
# Returns Status OK | FAIL and Text.
function Invoke-SystemBackup([int]$RsId, [string]$Instance) {
    $cs = Get-TargetCs $Instance
    $info = (Invoke-Sql $cs "SELECT REPLACE(CAST(@@SERVERNAME AS nvarchar(256)), '\', '$') AS SrvDir, CAST(SERVERPROPERTY('EngineEdition') AS int) AS Ed, GETDATE() AS Now").Rows[0]
    $since = [datetime]$info.Now
    $stamp = $since.ToString('yyyyMMdd_HHmmss')
    $compress = if ([int]$info.Ed -eq 4) { '' } else { ', COMPRESSION' }      # Express cannot compress
    Set-ServerState $RsId 'Backup' "Copy-only backup of master, model, msdb to $SystemBackupDirectory"
    foreach ($db in 'master', 'model', 'msdb') {
        $dir = Join-Path (Join-Path (Join-Path $SystemBackupDirectory $info.SrvDir) $db) 'FULL_COPY_ONLY'
        $file = Join-Path $dir "$($info.SrvDir)_$($db)_FULL_COPY_ONLY_$stamp.bak"
        try {
            Invoke-Sql $cs "EXEC master.dbo.xp_create_subdir @d" @{ d = $dir } -NonQuery
            Invoke-Sql $cs "BACKUP DATABASE [$db] TO DISK = @f WITH COPY_ONLY, CHECKSUM, INIT$compress, NAME = @n" `
                @{ f = $file; n = "Patch Administration pre-patch copy-only (run $RunId)" } -NonQuery -Timeout 3600
        } catch { return [pscustomobject]@{ Status = 'FAIL'; Text = "BACKUP DATABASE [$db] to $file failed: $($_.Exception.Message.Trim())" } }
    }
    $t = Invoke-Sql (Get-TargetCs $Instance 'msdb') @"
SELECT d.name, (SELECT MAX(b.backup_finish_date) FROM msdb.dbo.backupset b WHERE b.database_name = d.name AND b.type = 'D' AND b.backup_finish_date >= @since) AS Fresh
FROM sys.databases d WHERE d.name IN ('master', 'model', 'msdb')
"@ @{ since = $since.AddMinutes(-1) }
    $missing = @($t.Rows | Where-Object { $_.Fresh -is [DBNull] } | ForEach-Object name)
    if ($missing.Count -gt 0) { return [pscustomobject]@{ Status = 'FAIL'; Text = "no backup recorded for: $($missing -join ', ')" } }
    [pscustomobject]@{ Status = 'OK'; Text = 'master, model, msdb backed up (copy-only)' }
}

# ------------------------------------------------------------------ integrity after patching
# DBCC CHECKDB WITH PHYSICAL_ONLY on every ONLINE database (not tempdb / snapshots). AG databases that are not readable on
# this replica are skipped (checked on the replica where they are readable). Returns Status OK | WARN | FAIL and Text.
function Invoke-IntegrityCheck([int]$RsId, [string]$Instance) {
    $cs = Get-TargetCs $Instance
    $dbs = @((Invoke-Sql $cs "SELECT name FROM sys.databases WHERE database_id <> 2 AND state_desc = 'ONLINE' AND source_database_id IS NULL ORDER BY CASE WHEN database_id <= 4 THEN 0 ELSE 1 END, name").Rows | ForEach-Object name)
    $ok = @(); $bad = @(); $skipped = @()
    $n = 0
    foreach ($db in $dbs) {
        $n++
        Set-ServerState $RsId 'Verifying' ("Integrity check {0}/{1}: DBCC CHECKDB [{2}] WITH PHYSICAL_ONLY" -f $n, $dbs.Count, $db) -NoLog
        try {
            Invoke-Sql $cs ("DBCC CHECKDB ([{0}]) WITH PHYSICAL_ONLY, NO_INFOMSGS;" -f ($db -replace '\]', ']]')) -NonQuery -Timeout 14400
            $ok += $db
        } catch {
            $m = $_.Exception.Message.Trim()
            if ($m -match 'availability group|not accessible|is not available|cannot be opened|secondary replica') { $skipped += $db }
            else { $bad += "$db : $(($m -split "`n")[0])" }
        }
    }
    $txt = "$($ok.Count) of $($dbs.Count) databases clean" + $(if ($skipped.Count) { "; skipped (AG, not readable here): $($skipped -join ', ')" })
    if ($bad.Count -gt 0) { return [pscustomobject]@{ Status = 'FAIL'; Text = "CORRUPTION/ERRORS in $($bad.Count) database(s): $($bad -join ' | '); $txt" } }
    [pscustomobject]@{ Status = $(if ($skipped.Count) { 'WARN' } else { 'OK' }); Text = $txt; Ok = $ok; Bad = $bad; Skipped = $skipped }
}

# ------------------------------------------------------------------ per-database health after patching
# FAIL: not ONLINE (AG/mirror RESTORING excepted), suspect pages, AG NOT_HEALTHY.  WARN: not MULTI_USER, AG PARTIALLY_HEALTHY / not synchronizing.
# A FAIL is re-checked every 30 s for up to $SettleMin (AG databases catching up after the restart).
function Invoke-DbHealth([int]$RsId, [string]$Instance, [int]$SettleMin = 5) {
    $sql = @"
SELECT d.name, d.database_id, d.state_desc, d.user_access_desc, d.is_read_only, d.recovery_model_desc, d.log_reuse_wait_desc,
       ag.name AS ag_name, drs.synchronization_state_desc AS ag_sync, drs.synchronization_health_desc AS ag_health,
       (SELECT COUNT(*) FROM msdb.dbo.suspect_pages sp WHERE sp.database_id = d.database_id AND sp.event_type IN (1, 2, 3)) AS suspect,
       (SELECT MAX(b.backup_finish_date) FROM msdb.dbo.backupset b WHERE b.database_name = d.name AND b.type = 'D') AS last_full
FROM sys.databases d
LEFT JOIN sys.dm_hadr_database_replica_states drs ON drs.database_id = d.database_id AND drs.is_local = 1
LEFT JOIN sys.availability_groups ag ON ag.group_id = drs.group_id
WHERE d.database_id <> 2 AND d.source_database_id IS NULL
ORDER BY CASE WHEN d.database_id <= 4 THEN 0 ELSE 1 END, d.name
"@
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while ($true) {
        $res = foreach ($d in (Invoke-Sql (Get-TargetCs $Instance) $sql).Rows) {
            $why = @(); $st = 'OK'
            $inAg = $d.ag_name -isnot [DBNull]
            if ($d.state_desc -ne 'ONLINE' -and -not ($d.state_desc -eq 'RESTORING' -and $inAg)) { $st = 'FAIL'; $why += "state $($d.state_desc)" }
            if ([int]$d.suspect -gt 0) { $st = 'FAIL'; $why += "$($d.suspect) suspect page(s) in msdb.dbo.suspect_pages" }
            if ($inAg -and $d.ag_health -eq 'NOT_HEALTHY') { $st = 'FAIL'; $why += "AG $($d.ag_name) $($d.ag_sync) / NOT_HEALTHY" }
            if ($st -ne 'FAIL') {
                if ($d.user_access_desc -ne 'MULTI_USER') { $st = 'WARN'; $why += $d.user_access_desc }
                if ($inAg -and $d.ag_health -eq 'PARTIALLY_HEALTHY') { $st = 'WARN'; $why += "AG $($d.ag_name) PARTIALLY_HEALTHY" }
                if ($inAg -and $d.ag_sync -in 'NOT SYNCHRONIZING', 'REVERTING', 'INITIALIZING') { $st = 'WARN'; $why += "AG $($d.ag_name) $($d.ag_sync)" }
            }
            [pscustomobject]@{ Name = [string]$d.name; Status = $st; Row = $d; Why = ($why -join '; ') }
        }
        $res = @($res)
        if (-not ($res | Where-Object Status -eq 'FAIL') -or $sw.Elapsed.TotalMinutes -ge $SettleMin) { break }
        Set-ServerState $RsId 'Verifying' ("Database health: {0} database(s) failing, re-checking ({1:mm\:ss} of {2} min)" -f @($res | Where-Object Status -eq 'FAIL').Count, $sw.Elapsed, $SettleMin) -NoLog
        Start-Sleep -Seconds 30
    }
    foreach ($x in $res) {
        $d = $x.Row
        Invoke-AdminSql @"
INSERT patch.DbHealth (run_server_id, DatabaseName, Status, State, UserAccess, ReadOnly, RecoveryModel, AGName, AGSync, AGHealth, SuspectPages, LastFullDT, LogReuseWait, Detail)
VALUES (@rs, @n, @st, @state, @acc, @ro, @rec, @ag, @sync, @health, @sus, @full, @logw, @det)
"@ @{ rs = $RsId; n = $x.Name; st = $x.Status; state = $d.state_desc; acc = $d.user_access_desc; ro = [bool]$d.is_read_only; rec = $d.recovery_model_desc
       ag = $(if ($d.ag_name -is [DBNull]) { $null } else { $d.ag_name }); sync = $(if ($d.ag_sync -is [DBNull]) { $null } else { $d.ag_sync })
       health = $(if ($d.ag_health -is [DBNull]) { $null } else { $d.ag_health }); sus = [int]$d.suspect
       full = $(if ($d.last_full -is [DBNull]) { $null } else { $d.last_full }); logw = $d.log_reuse_wait_desc; det = $(if ($x.Why) { $x.Why } else { $null }) } -NonQuery
    }
    $fail = @($res | Where-Object Status -eq 'FAIL'); $warn = @($res | Where-Object Status -eq 'WARN')
    $status = if ($fail.Count) { 'FAIL' } elseif ($warn.Count) { 'WARN' } else { 'OK' }
    $txt = "$($res.Count - $fail.Count - $warn.Count) of $($res.Count) databases healthy" +
        $(if ($fail.Count) { "; FAIL: " + (($fail | ForEach-Object { "$($_.Name) ($($_.Why))" }) -join ', ') }) +
        $(if ($warn.Count) { "; WARN: " + (($warn | ForEach-Object { "$($_.Name) ($($_.Why))" }) -join ', ') })
    $sum = "$status $txt"; if ($sum.Length -gt 300) { $sum = $sum.Substring(0, 297) + '...' }
    Invoke-AdminSql "UPDATE patch.PatchRunServer SET DbHealth = @t WHERE run_server_id = @id" @{ t = $sum; id = $RsId } -NonQuery
    Write-RunLog $RsId "Database health after patching: $sum" $(@{ OK = 'Ok'; WARN = 'Warn'; FAIL = 'Error' }[$status])
    [pscustomobject]@{ Status = $status; Text = $txt; Rows = $res }
}

# ------------------------------------------------------------------ AlwaysOn: planned failover
# Only SYNCHRONOUS_COMMIT replicas, only when every AG database on the new primary is failover-ready (no data loss).
function Get-PrimaryAgs([string]$Instance) {
    @((Invoke-Sql (Get-TargetCs $Instance) @"
SELECT ag.name FROM sys.availability_groups ag
JOIN sys.dm_hadr_availability_replica_states rs ON rs.group_id = ag.group_id
WHERE rs.is_local = 1 AND rs.role_desc = 'PRIMARY'
"@).Rows | ForEach-Object name)
}

function Get-AgReplicas([string]$Instance, [string]$Ag) {
    # full picture only when $Instance is the primary; a secondary sees just itself
    @((Invoke-Sql (Get-TargetCs $Instance) @"
SELECT ar.replica_server_name AS Replica, ar.availability_mode_desc AS Mode, ISNULL(rs.role_desc, '') AS Role,
       ISNULL(rs.connected_state_desc, '') AS Conn, ISNULL(rs.synchronization_health_desc, '') AS Health
FROM sys.availability_groups ag
JOIN sys.availability_replicas ar ON ar.group_id = ag.group_id
LEFT JOIN sys.dm_hadr_availability_replica_states rs ON rs.replica_id = ar.replica_id
WHERE ag.name = @ag
"@ @{ ag = $Ag }).Rows)
}

function Get-AgPrimary([string]$Instance, [string]$Ag) {
    $r = Invoke-Sql (Get-TargetCs $Instance) @"
SELECT gs.primary_replica FROM sys.dm_hadr_availability_group_states gs
JOIN sys.availability_groups ag ON ag.group_id = gs.group_id WHERE ag.name = @ag
"@ @{ ag = $Ag }
    if ($r.Rows.Count -gt 0 -and $r.Rows[0].primary_replica -isnot [DBNull]) { [string]$r.Rows[0].primary_replica } else { $null }
}

# synchronous secondaries already on (or past) the target build - the failover targets, preferred replica first
function Get-FailoverCandidates([string]$Primary, [string]$Ag, [version]$Target, [string]$Prefer) {
    $c = @()
    foreach ($r in (Get-AgReplicas $Primary $Ag)) {
        if ($r.Replica -eq $Primary -or $r.Mode -ne 'SYNCHRONOUS_COMMIT') { continue }
        try { $b = ConvertTo-Build (Get-SqlState $r.Replica).Build } catch { continue }
        if ($b -ge $Target) { $c += [pscustomobject]@{ Replica = [string]$r.Replica; Build = $b; Conn = $r.Conn; Health = $r.Health } }
    }
    @($c | Sort-Object @{ Expression = { if ($Prefer -and $_.Replica -eq $Prefer) { 0 } else { 1 } } }, Replica)
}

function Write-Progress2([object]$RsId, [string]$Text) {
    if ($RsId) { Set-ServerState ([int]$RsId) 'Failover' $Text -NoLog } else { Write-Host ("{0:HH:mm:ss} {1}" -f (Get-Date), $Text) -ForegroundColor DarkGray }
}

# planned failover of $Ag to $To (run ON the new primary). Waits up to $WaitMin for failover readiness first, then
# for the old primary to reconnect as a healthy secondary. Returns Status OK | WARN | FAIL and Text.
function Invoke-AgFailover([object]$RsId, [string]$Ag, [string]$To, [string]$From, [int]$WaitMin = 10) {
    $cs = Get-TargetCs $To
    $readySql = @"
SELECT dbs = COUNT(*), notReady = SUM(CASE WHEN c.is_failover_ready = 1 THEN 0 ELSE 1 END),
       role = (SELECT rs.role_desc FROM sys.dm_hadr_availability_replica_states rs JOIN sys.availability_groups g ON g.group_id = rs.group_id WHERE g.name = @ag AND rs.is_local = 1)
FROM sys.dm_hadr_database_replica_cluster_states c
JOIN sys.availability_replicas ar ON ar.replica_id = c.replica_id
JOIN sys.availability_groups ag ON ag.group_id = ar.group_id
WHERE ag.name = @ag AND ar.replica_server_name = @@SERVERNAME
"@
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while ($true) {
        $r = (Invoke-Sql $cs $readySql @{ ag = $Ag }).Rows[0]
        if ([string]$r.role -eq 'PRIMARY') { return [pscustomobject]@{ Status = 'OK'; Text = "$Ag already primary on $To" } }
        $dbs = if ($r.dbs -is [DBNull]) { 0 } else { [int]$r.dbs }; $nr = if ($r.notReady -is [DBNull]) { 0 } else { [int]$r.notReady }
        if ($dbs -gt 0 -and $nr -eq 0) { break }
        if ($sw.Elapsed.TotalMinutes -ge $WaitMin) { return [pscustomobject]@{ Status = 'FAIL'; Text = "$Ag on $To not failover-ready after $WaitMin min ($nr of $dbs databases not synchronized) - no failover done" } }
        Write-Progress2 $RsId ("Waiting for {0} on {1} to be failover-ready ({2} of {3} databases not synchronized) {4:mm\:ss}" -f $Ag, $To, $nr, $dbs, $sw.Elapsed)
        Start-Sleep -Seconds 15
    }
    Write-RunLog $RsId "Failing over $Ag from $From to $To (planned, no data loss)" 'Warn'
    try { Invoke-Sql $cs "ALTER AVAILABILITY GROUP [$($Ag -replace '\]', ']]')] FAILOVER;" -NonQuery -Timeout 600 }
    catch { return [pscustomobject]@{ Status = 'FAIL'; Text = "ALTER AVAILABILITY GROUP [$Ag] FAILOVER on $To failed: $($_.Exception.Message.Trim())" } }
    $p = Get-AgPrimary $To $Ag
    if ($p -ne $To) { return [pscustomobject]@{ Status = 'FAIL'; Text = "failover command ran, but the primary of $Ag is '$p', not $To" } }
    # old primary back as a connected, healthy secondary
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while ($true) {
        $old = Get-AgReplicas $To $Ag | Where-Object { $_.Replica -eq $From }
        if ($old -and $old.Conn -eq 'CONNECTED' -and $old.Health -eq 'HEALTHY') { return [pscustomobject]@{ Status = 'OK'; Text = "$Ag now primary on $To; $From is a healthy secondary" } }
        if ($sw.Elapsed.TotalMinutes -ge $WaitMin) { return [pscustomobject]@{ Status = 'WARN'; Text = "$Ag now primary on $To, but $From is $($old.Conn) / $($old.Health) after $WaitMin min" } }
        Write-Progress2 $RsId ("{0} primary on {1}; waiting for {2} to resync ({3} / {4}) {5:mm\:ss}" -f $Ag, $To, $From, $old.Conn, $old.Health, $sw.Elapsed)
        Start-Sleep -Seconds 15
    }
}

# ------------------------------------------------------------------ one server
# Copy fallback clean-up: removes the installer this runner copied to the server's C:\SQLPatch (and the folder when it is
# empty), whatever the outcome of the install. Logged, never fatal.
function Remove-CopiedInstaller([int]$RsId, [string]$HostName, [string]$Exe) {
    try {
        $r = Invoke-Command -ComputerName $HostName @credArgs -ArgumentList $Exe -ErrorAction Stop -ScriptBlock {
            param($f)
            $mb = 0
            if (Test-Path -LiteralPath $f) { $mb = [int]((Get-Item -LiteralPath $f).Length / 1MB); Remove-Item -LiteralPath $f -Force -ErrorAction Stop }
            $dir = Split-Path $f -Parent
            $left = @(Get-ChildItem -LiteralPath $dir -Force -ErrorAction SilentlyContinue)
            if ((Test-Path -LiteralPath $dir) -and $left.Count -eq 0) { Remove-Item -LiteralPath $dir -Force -ErrorAction SilentlyContinue; $dirGone = $true } else { $dirGone = $false }
            [pscustomobject]@{ MB = $mb; DirGone = $dirGone; Left = ($left | ForEach-Object { $_.Name }) -join ', ' }
        }
        $msg = "Clean-up: removed $Exe ($($r.MB) MB)" + $(if ($r.DirGone) { ' and the empty C:\SQLPatch folder' } elseif ($r.Left) { "; C:\SQLPatch kept - other files in it: $($r.Left)" } else { '' })
        Write-RunLog $RsId $msg 'Ok'
    } catch {
        Write-RunLog $RsId "Clean-up FAILED - delete $Exe on $HostName by hand: $($_.Exception.Message.Trim())" 'Warn'
    }
}

function Invoke-PatchServer($s, [bool]$AllowRestart, [bool]$AllowPrimary) {
    $rs = [int]$s.run_server_id
    $inst = [string]$s.ServerName
    $hostName = if ($s.HostName -isnot [DBNull] -and $s.HostName) { [string]$s.HostName } else { ($inst -split '[\\,]')[0] }
    $instName = if ($inst -match '\\([^,]+)') { $matches[1] } else { 'MSSQLSERVER' }
    $target = ConvertTo-Build $s.TargetBuild
    $file = Join-Path $Repository $s.TargetFile
    $leaf = Split-Path $file -Leaf

    # 1. Prechecks
    Set-ServerState $rs 'Prechecks' "Connecting to $inst"
    # never the machine that hosts the Admin DB: setup stops SQL there and the runner loses its own database,
    # logging, alert mail and paging (run 6, 11/26/2026)
    $machine = (($hostName -split '\.')[0]).Trim()
    if ($machine -and ($machine -eq (($AdminServer -split '[\\,]')[0] -split '\.')[0] -or ($script:AdminMachine -and $machine -eq $script:AdminMachine))) {
        Set-ServerState $rs 'Skipped' "Not patched: $hostName hosts the Admin DB this runner uses ($AdminServer) - patch it by hand, out of hours"; return
    }
    $before = Get-SqlState $inst
    Set-ServerState $rs 'Prechecks' "On $($before.Build) $($before.UpdateLevel); target $($s.TargetLabel) $($s.TargetBuild)" @{ BuildBefore = $before.Build }
    if ((ConvertTo-Build $before.Build) -ge $target) {
        Set-ServerState $rs 'Skipped' "Already on or after the target build ($($before.Build))"; return
    }
    $agPlan = @()
    if ($before.PrimaryCount -gt 0) {
        if ($AgFailover) {
            # every AG this instance is primary of needs a patched synchronous secondary to fail over to
            foreach ($ag in (Get-PrimaryAgs $inst)) {
                $keep = $null
                $k = Invoke-AdminSql "SELECT KeepPrimary FROM patch.PatchRunAG WHERE run_id = @r AND AGName = @a" @{ r = $RunId; a = $ag }
                if ($k.Rows.Count -gt 0 -and $k.Rows[0].KeepPrimary -isnot [DBNull]) { $keep = [string]$k.Rows[0].KeepPrimary }
                $cand = @(Get-FailoverCandidates $inst $ag $target $keep)
                if ($cand.Count -eq 0) {
                    Set-ServerState $rs 'Skipped' "AG PRIMARY of $ag and no synchronous secondary is on $($s.TargetBuild) yet - patch the secondaries first"; return
                }
                $agPlan += [pscustomobject]@{ AG = $ag; To = $cand[0].Replica }
            }
            Write-RunLog $rs ("AG primary: will fail over " + (($agPlan | ForEach-Object { "$($_.AG) -> $($_.To)" }) -join ', ') + " before installing")
        } elseif (-not $AllowPrimary) {
            Set-ServerState $rs 'Skipped' "AG PRIMARY - fail over to a patched secondary first (or allow primaries / AG failover for this run)"; return
        }
    }
    try {
        if ($cred) { [void](Test-WSMan -ComputerName $hostName -Credential $cred -Authentication Default -ErrorAction Stop) }
        else       { [void](Test-WSMan -ComputerName $hostName -ErrorAction Stop) }
        [void](Invoke-Command -ComputerName $hostName @credArgs -ScriptBlock { 1 } -ErrorAction Stop)
    }
    catch { Set-ServerState $rs 'Failed' "WinRM / remote PowerShell refused on $hostName as $runAs ($($_.Exception.Message.Trim()))"; return }
    if (-not (Test-Path -LiteralPath $file)) { Set-ServerState $rs 'Failed' "Patch file not found: $file"; return }

    # 1b. Pending Windows reboot: recorded and logged as a warning, but the patch CONTINUES (team practice:
    #     setup runs with /SkipRules=RebootRequiredCheck). No reboot before patching.
    $sid = [int]$s.server_id
    try {
        $pending = Get-PendingReboot $hostName
        Set-ServerReboot $sid ($pending.Count -gt 0) ($pending -join '; ')
        if ($pending.Count -gt 0) { Write-RunLog $rs "Reboot already pending on $hostName ($($pending -join '; ')) - patching anyway" 'Warn' }
    }
    catch { Write-RunLog $rs "Could not check for a pending reboot on $hostName ($($_.Exception.Message.Trim())) - continuing" 'Warn' }

    # 2. Can the server read the installer straight from the DBA share? The share is mapped INSIDE the remote
    #    session with the patch account, so there is no double hop and nothing is copied to the server.
    $shareRoot = $Repository.TrimEnd('\')
    $copied = $false
    $shareErr = 'no patch account entered (remote session cannot use your login for the share)'
    $fromShare = $false
    if ($cred) {
        # servers in other domains (e.g. test.contoso.local) cannot resolve the short name: also try the share
        # server's full DNS name and its IP address before falling back to copying
        $roots = @($shareRoot)
        if ($shareRoot -match '^\\\\([^\\]+)(\\.*)$') {
            $shareHost = $matches[1]; $rest = $matches[2]
            try {
                $he = [System.Net.Dns]::GetHostEntry($shareHost)
                if ($he.HostName -and $he.HostName -ne $shareHost) { $roots += "\\$($he.HostName)$rest" }
                $ip4 = $he.AddressList | Where-Object AddressFamily -eq 'InterNetwork' | Select-Object -First 1
                if ($ip4) { $roots += "\\$($ip4.IPAddressToString)$rest" }
            } catch { }
        }
        $errs = @()
        foreach ($root in ($roots | Select-Object -Unique)) {
            $f = $root + $file.Substring($shareRoot.Length)
            try {
                $ok = [bool](Invoke-Command -ComputerName $hostName @credArgs -ArgumentList $root, $f, $cred -ErrorAction Stop -ScriptBlock {
                    param($root, $f, $c)
                    New-PSDrive -Name PatchSrc -PSProvider FileSystem -Root $root -Credential $c -ErrorAction Stop | Out-Null
                    Test-Path -LiteralPath $f
                })
                if ($ok) { $fromShare = $true; $shareRoot = $root; $file = $f; break }
                $errs += "$root : file not visible from the server"
            } catch { $errs += "$root : $($_.Exception.Message.Trim())" }
        }
        if (-not $fromShare) { $shareErr = $errs -join ' | ' }
    }

    if (-not $fromShare -and $NoCopyFallback) {
        Set-ServerState $rs 'Failed' "Share $shareRoot not reachable from $hostName as $runAs ($shareErr)"; return
    }

    # 2b. SQL health before patching (baseline - logged, never blocks)
    Set-ServerState $rs 'Prechecks' "SQL health check before patching"
    $preHealth = Invoke-Health $s $rs $inst 'Pre'

    # 2c. Pre-patch backup. A failed backup = this server is NOT patched.
    if ($BackupMethod -ne 'None') {
        $label = "'$AdHocJob'"
        Set-ServerState $rs 'Backup' "Pre-patch backup ($label) for $($before.SqlName)"
        Set-BackupStatus $rs "Running ($BackupMethod)"
        $bsw = [Diagnostics.Stopwatch]::StartNew()
        try {
            $bk = Invoke-TargetJobBackup $s $rs $inst $before.SqlName $BackupMethod $s.BackupStartDT
        } catch { $bk = [pscustomobject]@{ Status = 'FAIL'; Text = $_.Exception.Message.Trim() } }
        $mins = [int]$bsw.Elapsed.TotalMinutes
        Set-BackupStatus $rs ("{0} {1} ({2} min)" -f $bk.Status, $BackupMethod, $mins)
        if ($bk.Status -eq 'FAIL') {
            Set-ServerState $rs 'Failed' "Pre-patch backup FAILED ($label): $($bk.Text) - server NOT patched"
            Send-DbaAlert $rs "[Patch Administration] Pre-patch backup FAILED - $inst not patched (run $RunId)" `
                "Patch run $RunId on $env:COMPUTERNAME ($env:USERDOMAIN\$env:USERNAME)`n`nServer: $inst`nBackup: $label`nResult: $($bk.Text)`n`nThe server was NOT patched."
            return
        }
        Write-RunLog $rs "Pre-patch backup $($bk.Status) ($label, $mins min): $($bk.Text)" $(if ($bk.Status -eq 'OK') { 'Ok' } else { 'Warn' })

        # system databases last, right before install (the CU upgrade scripts change master / msdb)
        try { $sb = Invoke-SystemBackup $rs $inst } catch { $sb = [pscustomobject]@{ Status = 'FAIL'; Text = $_.Exception.Message.Trim() } }
        $sbTxt = "$($sb.Status) $($sb.Text)"; if ($sbTxt.Length -gt 100) { $sbTxt = $sbTxt.Substring(0, 97) + '...' }
        Invoke-AdminSql "UPDATE patch.PatchRunServer SET SystemBackup = @t WHERE run_server_id = @id" @{ t = $sbTxt; id = $rs } -NonQuery
        if ($sb.Status -ne 'OK') {
            Set-ServerState $rs 'Failed' "System database backup FAILED: $($sb.Text) - server NOT patched"
            Send-DbaAlert $rs "[Patch Administration] System database backup FAILED - $inst not patched (run $RunId)" `
                "Patch run $RunId on $env:COMPUTERNAME ($env:USERDOMAIN\$env:USERNAME)`n`nServer: $inst`nSystem database backup to $SystemBackupDirectory : $($sb.Text)`n`nThe server was NOT patched."
            return
        }
        Write-RunLog $rs "System databases backed up: $($sb.Text)" 'Ok'
    } else {
        Set-BackupStatus $rs 'Skipped (none chosen)'
    }

    # 2d. AG primary: planned failover to the patched secondary AFTER the backups (AG databases were backed up here as primary)
    if ($agPlan.Count -gt 0) {
        # hard gate: the AG databases get upgraded when they come up on the patched replica -> they must have a fresh full backup
        if ($BackupMethod -ne 'None') {
            $bs = (Invoke-AdminSql "SELECT BackupStartDT FROM patch.PatchRunServer WHERE run_server_id = @id" @{ id = $rs }).Rows[0].BackupStartDT
            $agSince = if ($bs -isnot [DBNull] -and $bs) { ([datetime]$bs).AddMinutes(-1) } else { (Get-Date).AddHours(-12) }
            foreach ($p in $agPlan) {
                try { $ab = Test-AgBackups $inst $p.AG $agSince } catch { $ab = [pscustomobject]@{ Status = 'FAIL'; Text = "AG $($p.AG) : backup check could not run: $($_.Exception.Message.Trim())" } }
                Write-RunLog $rs "AG backup check before failover $($ab.Status): $($ab.Text)" $(if ($ab.Status -eq 'OK') { 'Ok' } else { 'Error' })
                if ($ab.Status -ne 'OK') {
                    $t = "FAIL not failed over - $($ab.Text)"; if ($t.Length -gt 300) { $t = $t.Substring(0, 297) + '...' }
                    Invoke-AdminSql "UPDATE patch.PatchRunServer SET Failover = @f WHERE run_server_id = @id" @{ f = $t; id = $rs } -NonQuery
                    Set-ServerState $rs 'Failed' "No fresh backup of the AG databases - AG NOT failed over, server NOT patched: $($ab.Text)"
                    Send-DbaAlert $rs "[Patch Administration] AG databases not backed up - $inst not patched (run $RunId)" `
                        "Patch run $RunId on $env:COMPUTERNAME ($env:USERDOMAIN\$env:USERNAME)`n`nServer: $inst (AG primary)`nAG: $($p.AG) -> $($p.To)`n$($ab.Text)`n`nThe AG was NOT failed over and the server was NOT patched."
                    return
                }
            }
        } else {
            Write-RunLog $rs "No pre-patch backup chosen for this run - AG databases are failed over onto the patched replica WITHOUT a fresh backup" 'Warn'
        }
        $fo = @()
        foreach ($p in $agPlan) {
            try { $res = Invoke-AgFailover $rs $p.AG $p.To $inst } catch { $res = [pscustomobject]@{ Status = 'FAIL'; Text = $_.Exception.Message.Trim() } }
            $fo += "$($res.Status) $($res.Text)"
            Write-RunLog $rs "Failover $($res.Status): $($res.Text)" $(@{ OK = 'Ok'; WARN = 'Warn'; FAIL = 'Error' }[$res.Status])
            if ($res.Status -eq 'FAIL') {
                $t = ($fo -join ' | '); if ($t.Length -gt 300) { $t = $t.Substring(0, 297) + '...' }
                Invoke-AdminSql "UPDATE patch.PatchRunServer SET Failover = @f WHERE run_server_id = @id" @{ f = $t; id = $rs } -NonQuery
                Set-ServerState $rs 'Failed' "AG failover FAILED: $($res.Text) - server NOT patched"
                Send-DbaAlert $rs "[Patch Administration] AG failover FAILED - $inst not patched (run $RunId)" `
                    "Patch run $RunId on $env:COMPUTERNAME ($env:USERDOMAIN\$env:USERNAME)`n`nServer: $inst`nAG: $($p.AG) -> $($p.To)`nResult: $($res.Text)`n`nThe server was NOT patched. Check the AG."
                return
            }
        }
        $t = ($fo -join ' | '); if ($t.Length -gt 300) { $t = $t.Substring(0, 297) + '...' }
        Invoke-AdminSql "UPDATE patch.PatchRunServer SET Failover = @f WHERE run_server_id = @id" @{ f = $t; id = $rs } -NonQuery
        $now = Get-SqlState $inst
        if ($now.PrimaryCount -gt 0) { Set-ServerState $rs 'Failed' "Still PRIMARY of an AG after failover - server NOT patched"; return }
    }

    if ($fromShare) {
        $exe = $file
        Write-RunLog $rs "$hostName reads the installer directly from $shareRoot as $runAs"
    } elseif ($NoCopyFallback) {
        Set-ServerState $rs 'Failed' "Share $shareRoot not reachable from $hostName as $runAs ($shareErr)"; return
    } else {
        # fallback: copy the installer to the server's C:\SQLPatch
        Write-RunLog $rs "Share not reachable from $hostName ($shareErr) - falling back to copying the installer" 'Warn'
        $size = (Get-Item -LiteralPath $file).Length
        Set-ServerState $rs 'Copying' "Copying $leaf ($([int]($size / 1MB)) MB) to \\$hostName\C$\SQLPatch as $runAs"
        $drv = "PatchC$rs"
        if ($cred) {
            # map by IP: Windows refuses a 2nd SMB session to the same name with other credentials (error 1219)
            $ip = ([System.Net.Dns]::GetHostAddresses($hostName) | Where-Object AddressFamily -eq 'InterNetwork' | Select-Object -First 1).IPAddressToString
            New-PSDrive -Name $drv -PSProvider FileSystem -Root "\\$ip\C$" -Credential $cred -ErrorAction Stop | Out-Null
            $remoteDir = "$($drv):\SQLPatch"
        } else { $remoteDir = "\\$hostName\C$\SQLPatch" }
        try {
            New-Item -ItemType Directory -Force -Path $remoteDir | Out-Null
            $sw = [Diagnostics.Stopwatch]::StartNew()
            $dest = Join-Path $remoteDir $leaf
            if (-not (Test-Path -LiteralPath $dest) -or (Get-Item -LiteralPath $dest).Length -ne $size) {
                try { Copy-Item -LiteralPath $file -Destination $remoteDir -Force }
                catch { Remove-CopiedInstaller $rs $hostName "C:\SQLPatch\$leaf"; throw }      # no half-copied installer left behind
            }
            Write-RunLog $rs "Copied in $([int]$sw.Elapsed.TotalSeconds) s"
        } finally { if ($cred) { Remove-PSDrive $drv -ErrorAction SilentlyContinue } }
        $exe = "C:\SQLPatch\$leaf"
        $copied = $true
    }

    # 3. Install. Process.Start with UseShellExecute=false: no "Open File - Security Warning" for a UNC exe
    #    (that prompt would hang invisibly in a remote session).
    $setupArgs = "/quiet /IAcceptSQLServerLicenseTerms /Action=Patch /InstanceName=$instName /SkipRules=RebootRequiredCheck"
    Set-ServerState $rs 'Installing' "Running $exe $setupArgs"
    $job = Invoke-Command -ComputerName $hostName @credArgs -AsJob -ArgumentList $exe, $setupArgs, $(if ($copied) { $null } else { $shareRoot }), $cred -ScriptBlock {
        param($exe, $a, $root, $c)
        if ($root) { New-PSDrive -Name PatchSrc -PSProvider FileSystem -Root $root -Credential $c -ErrorAction Stop | Out-Null }
        $psi = New-Object System.Diagnostics.ProcessStartInfo $exe, $a
        $psi.UseShellExecute = $false
        $p = [System.Diagnostics.Process]::Start($psi)
        $p.WaitForExit()
        $p.ExitCode
    }
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while ($job.State -eq 'Running') {
        Start-Sleep -Seconds 15
        Set-ServerState $rs 'Installing' ("Installing {0} on {1} - elapsed {2:hh\:mm\:ss}" -f $s.TargetLabel, $hostName, $sw.Elapsed) -NoLog
        if ($sw.Elapsed.TotalMinutes -gt $InstallTimeoutMin) {
            Stop-Job $job; Remove-Job $job -Force
            Set-ServerState $rs 'Failed' "Installer still running after $InstallTimeoutMin min - check the server$(if ($copied) { "; delete $exe on $hostName when setup has finished" })"; return
        }
    }
    try { $exit = [int](Receive-Job $job -ErrorAction Stop | Select-Object -Last 1) }
    finally {
        Remove-Job $job -Force
        if ($copied) { Remove-CopiedInstaller $rs $hostName $exe }       # setup has finished - the copy is no longer needed
    }

    # setup Summary.txt from the server, into the run log
    try {
        $summary = Invoke-Command -ComputerName $hostName @credArgs -ScriptBlock {
            $f = Get-ChildItem 'C:\Program Files\Microsoft SQL Server\*\Setup Bootstrap\Log\Summary.txt' -ErrorAction SilentlyContinue |
                 Sort-Object LastWriteTime -Descending | Select-Object -First 1
            if ($f) { (Get-Content $f.FullName -TotalCount 25) -join "`n" }
        }
        if ($summary) { Write-RunLog $rs ("Setup Summary.txt:`n" + $summary) }
    } catch { }

    # 0 = success, 3010 = success / reboot required
    if ($exit -ne 0 -and $exit -ne 3010) {
        Set-ServerState $rs 'Failed' "Installer exit code $exit - see Summary.txt in the log" @{ ExitCode = $exit }; return
    }
    Invoke-AdminSql "UPDATE patch.PatchRunServer SET ExitCode = @e WHERE run_server_id = @id" @{ e = $exit; id = $rs } -NonQuery

    # 4. Reboot when the installer asks for it
    if ($exit -eq 3010) {
        if ($AllowRestart) {
            Set-ServerState $rs 'Restarting' "Installer requested a reboot - restarting $hostName"
            Restart-Computer -ComputerName $hostName @credArgs -Force -Wait -For WinRM -Timeout ($RebootTimeoutMin * 60) -Delay 15
            Write-RunLog $rs "$hostName is back"
            try { $p2 = Get-PendingReboot $hostName; Set-ServerReboot $sid ($p2.Count -gt 0) ($p2 -join '; ') } catch { }
        } else {
            Set-ServerReboot $sid $true "SQL patch exit 3010 (run $RunId)"
            Write-RunLog $rs "Reboot REQUIRED on $hostName (exit 3010) - restart was not allowed for this run; the server is flagged Reboot Pending" 'Warn'
        }
    } else {
        # exit 0: the installer does not need a reboot -> no restart. Refresh the flag (an older pending reboot may still be there).
        Write-RunLog $rs "Installer did not request a reboot (exit 0) - no restart"
        try { $p2 = Get-PendingReboot $hostName; Set-ServerReboot $sid ($p2.Count -gt 0) ($p2 -join '; ') } catch { }
    }

    # 5. Verify
    Set-ServerState $rs 'Verifying' "Waiting for $inst to accept connections"
    $after = Wait-Sql $inst
    if (-not $after) { Set-ServerState $rs 'Failed' "SQL Server did not come back within 10 minutes"; return }


    if ((ConvertTo-Build $after.Build) -ge $target) {
        Invoke-AdminSql @"
UPDATE patch.Server   SET SqlVersion = @b, UpdateLevel = @u, LastPatchedDT = SYSDATETIME(), LastPatchedBy = SUSER_SNAME(), LastModifiedDT = SYSDATETIME() WHERE server_id = @sid;
UPDATE patch.Schedule SET LastPatchedDT = SYSDATETIME(), LastPatchedBy = SUSER_SNAME() WHERE server_id = @sid;
INSERT patch.CheckLog (server_id, CheckType, Success, Detail) VALUES (@sid, 'Patched', 1, @d);
"@ @{ b = $after.Build; u = $after.UpdateLevel; sid = [int]$s.server_id; d = "Patch run $RunId : $($before.Build) -> $($after.Build) ($($s.TargetLabel) $($s.TargetKB))" } -NonQuery
        # 6. SQL health after patching -> alert the DBAs when it FAILS
        Set-ServerState $rs 'Verifying' "SQL health check after patching" @{ BuildAfter = $after.Build }
        $postHealth = Invoke-Health $s $rs $inst 'Post' -SettleMin $HealthSettleMin
        $hTxt = if ($postHealth) { " - health $($postHealth.Status)" } else { '' }
        Set-ServerState $rs 'Done' "Patched $($before.Build) -> $($after.Build) $($after.UpdateLevel)$(if ($exit -eq 3010 -and -not $AllowRestart) { ' - REBOOT PENDING' })$hTxt" @{ BuildAfter = $after.Build }
        if ($postHealth -and $postHealth.Status -eq 'FAIL') {
            $was = if ($preHealth) { "Health BEFORE patching: $($preHealth.Status) - $($preHealth.Summary)" } else { 'Health before patching: not checked' }
            Send-DbaAlert $rs "[Patch Administration] SQL health FAILED after patching $inst (run $RunId)" `
                ("Patch run $RunId on $env:COMPUTERNAME ($env:USERDOMAIN\$env:USERNAME)`n`nServer: $inst`nPatched: $($before.Build) -> $($after.Build) $($after.UpdateLevel) ($($s.TargetLabel) $($s.TargetKB))`n$was`n`n" +
                 "Health AFTER patching: FAIL`n$($postHealth.Detail)") -Page
        }

        # 6b. per-database health after patching (state, access, AG sync, suspect pages) -> page on FAIL
        Set-ServerState $rs 'Verifying' "Database health check after patching" -NoLog
        try { $dbh = Invoke-DbHealth $rs $inst }
        catch {
            $dbh = $null
            $m = "WARN database health check could not run: $($_.Exception.Message.Trim())"; if ($m.Length -gt 300) { $m = $m.Substring(0, 297) + '...' }
            Invoke-AdminSql "UPDATE patch.PatchRunServer SET DbHealth = @t WHERE run_server_id = @id" @{ t = $m; id = $rs } -NonQuery
            Write-RunLog $rs $m 'Warn'
        }
        if ($dbh) {
            $hTxt += " - databases $($dbh.Status)"
            Set-ServerState $rs 'Done' "Patched $($before.Build) -> $($after.Build) $($after.UpdateLevel)$(if ($exit -eq 3010 -and -not $AllowRestart) { ' - REBOOT PENDING' })$hTxt" @{ BuildAfter = $after.Build } -NoLog
            if ($dbh.Status -eq 'FAIL' -and -not ($postHealth -and $postHealth.Status -eq 'FAIL')) {
                $lines = ($dbh.Rows | Where-Object Status -ne 'OK' | ForEach-Object { '{0,-5} {1,-30} {2}' -f $_.Status, $_.Name, $_.Why }) -join "`n"
                Send-DbaAlert $rs "[Patch Administration] DATABASE HEALTH FAILED after patching $inst (run $RunId)" `
                    ("Patch run $RunId on $env:COMPUTERNAME ($env:USERDOMAIN\$env:USERNAME)`n`nServer: $inst`nPatched: $($before.Build) -> $($after.Build) $($after.UpdateLevel) ($($s.TargetLabel) $($s.TargetKB))`n`n" +
                     "Databases not healthy after patching:`n$lines") -Page
            }
        }

        # 7. integrity after patching (optional per run): DBCC CHECKDB PHYSICAL_ONLY -> page the DBAs on any error
        if ($IntegrityCheck) {
            Set-ServerState $rs 'Verifying' "Integrity check (DBCC CHECKDB WITH PHYSICAL_ONLY) on $inst"
            $isw = [Diagnostics.Stopwatch]::StartNew()
            try { $ic = Invoke-IntegrityCheck $rs $inst } catch { $ic = [pscustomobject]@{ Status = 'FAIL'; Text = "integrity check could not run: $($_.Exception.Message.Trim())" } }
            $icTxt = "$($ic.Status) $($ic.Text) ($([int]$isw.Elapsed.TotalMinutes) min)"; if ($icTxt.Length -gt 200) { $icTxt = $icTxt.Substring(0, 197) + '...' }
            Invoke-AdminSql "UPDATE patch.PatchRunServer SET IntegrityStatus = @t WHERE run_server_id = @id" @{ t = $icTxt; id = $rs } -NonQuery
            Write-RunLog $rs "Integrity check $($ic.Status): $($ic.Text)" $(@{ OK = 'Ok'; WARN = 'Warn'; FAIL = 'Error' }[$ic.Status])
            # per-database CHECKDB result next to the database health rows
            try {
                $per = @()
                foreach ($d in @($ic.Ok))      { $per += @{ n = $d; t = 'OK clean' } }
                foreach ($d in @($ic.Skipped)) { $per += @{ n = $d; t = 'SKIPPED not readable here (AG secondary)' } }
                foreach ($b in @($ic.Bad))     { $i = $b.IndexOf(' : '); if ($i -gt 0) { $per += @{ n = $b.Substring(0, $i); t = ('FAIL ' + $b.Substring($i + 3)) } } }
                foreach ($p in $per) {
                    $t = $p.t; if ($t.Length -gt 300) { $t = $t.Substring(0, 297) + '...' }
                    Invoke-AdminSql "UPDATE patch.DbHealth SET CheckDb = @t WHERE run_server_id = @rs AND DatabaseName = @n" @{ t = $t; rs = $rs; n = $p.n } -NonQuery
                }
            } catch { Write-RunLog $rs "Could not save per-database CHECKDB results: $($_.Exception.Message.Trim())" 'Warn' }
            Set-ServerState $rs 'Done' "Patched $($before.Build) -> $($after.Build) $($after.UpdateLevel)$hTxt - integrity $($ic.Status)" @{ BuildAfter = $after.Build }
            if ($ic.Status -eq 'FAIL') {
                Send-DbaAlert $rs "[Patch Administration] DATABASE INTEGRITY ERRORS after patching $inst (run $RunId)" `
                    ("Patch run $RunId on $env:COMPUTERNAME ($env:USERDOMAIN\$env:USERNAME)`n`nServer: $inst`nPatched: $($before.Build) -> $($after.Build) $($after.UpdateLevel) ($($s.TargetLabel) $($s.TargetKB))`n`n" +
                     "DBCC CHECKDB WITH PHYSICAL_ONLY:`n$($ic.Text)`n`nPre-patch backups: user databases $($s.BackupJob) / system databases in $SystemBackupDirectory")
                # mail only - CHECKDB errors do not page the on-call DBA
            }
        }
    } else {
        Set-ServerState $rs 'Failed' "Build after install is $($after.Build), below target $($s.TargetBuild)" @{ BuildAfter = $after.Build }
    }
}

# ------------------------------------------------------------------ main
$hasPar = [int](Invoke-AdminSql "SELECT CASE WHEN COL_LENGTH('patch.PatchRun','MaxParallel') IS NULL THEN 0 ELSE 1 END AS x").Rows[0].x
$parCol = if ($hasPar) { ', inserted.MaxParallel' } else { ', CAST(1 AS int) AS MaxParallel' }
if ($RunServerId) {
    # worker: the main runner already set the run to Running - just read its settings
    $run = Invoke-AdminSql ("SELECT AllowRestart, AllowPrimary, BackupMethod, AlertMode, IntegrityCheck, AgFailover" + ($parCol -replace 'inserted\.', '') +
                            " FROM patch.PatchRun WHERE run_id = @r AND Status IN ('Running','Cancelled')") @{ r = $RunId }
    if ($run.Rows.Count -eq 0) { Write-Host "Run $RunId is not running." -ForegroundColor Yellow; return }
} else {
    $run = Invoke-AdminSql @"
UPDATE patch.PatchRun SET Status = 'Running', StartedDT = SYSDATETIME(), RunnerHost = HOST_NAME()
OUTPUT inserted.AllowRestart, inserted.AllowPrimary, inserted.BackupMethod, inserted.AlertMode, inserted.IntegrityCheck, inserted.AgFailover$parCol
WHERE run_id = @r AND Status = 'Queued'
"@ @{ r = $RunId }
    if ($run.Rows.Count -eq 0) { Write-Host "Run $RunId is not Queued (already started, finished or cancelled)." -ForegroundColor Yellow; return }
}
$MaxParallel = if ($run.Rows[0].MaxParallel -is [DBNull]) { 1 } else { [Math]::Max(1, [int]$run.Rows[0].MaxParallel) }
# Windows computer behind the Admin server name (e.g. SQLADMIN01-NODE1 behind SQLADMIN01): never patched by this runner
$script:AdminMachine = try { [string](Invoke-AdminSql "SELECT CAST(SERVERPROPERTY('ComputerNamePhysicalNetBIOS') AS nvarchar(128)) AS m").Rows[0].m } catch { '' }
$allowRestart = [bool]$run.Rows[0].AllowRestart
$allowPrimary = [bool]$run.Rows[0].AllowPrimary
$BackupMethod = [string]$run.Rows[0].BackupMethod
$AlertMode    = [string]$run.Rows[0].AlertMode
$IntegrityCheck = [bool]$run.Rows[0].IntegrityCheck
$AgFailover   = [bool]$run.Rows[0].AgFailover

# admin account for server access (C$ copy, remote setup, restart); SQL checks use the current Windows login
$cred = $null; $credArgs = @{}; $runAs = "$env:USERDOMAIN\$env:USERNAME"
if ($CredentialFile -and (Test-Path -LiteralPath $CredentialFile)) {
    try {
        Add-Type -AssemblyName System.Security
        $lines = (Get-Content -LiteralPath $CredentialFile -Raw) -split "`n"
        $bytes = [System.Security.Cryptography.ProtectedData]::Unprotect([Convert]::FromBase64String($lines[1].Trim()),
                    [Text.Encoding]::UTF8.GetBytes('PatchAdministration.PatchAccount'), 'CurrentUser')
        $sec = New-Object System.Security.SecureString
        foreach ($ch in [Text.Encoding]::UTF8.GetString($bytes).ToCharArray()) { $sec.AppendChar($ch) }
        [Array]::Clear($bytes, 0, $bytes.Length)
        $sec.MakeReadOnly()
        $cred = New-Object System.Management.Automation.PSCredential ($lines[0].Trim(), $sec)
        $credArgs = @{ Credential = $cred }; $runAs = $cred.UserName
    }
    catch { Write-RunLog $null "Could not read the saved patch account: $($_.Exception.Message)" 'Warn' }
}
# ------------------------------------------------------------------ worker: one server, started by the main runner
if ($RunServerId) {
    $logDir = Join-Path $env:LOCALAPPDATA 'PatchAdministration\RunLogs'
    try { New-Item -ItemType Directory -Force -Path $logDir | Out-Null; Start-Transcript -Path (Join-Path $logDir "run_${RunId}_server_$RunServerId.log") -Force | Out-Null } catch { }
    $one = Invoke-AdminSql "SELECT * FROM patch.PatchRunServer WHERE run_id = @r AND run_server_id = @id" @{ r = $RunId; id = $RunServerId }
    if ($one.Rows.Count -eq 1) {
        $s = $one.Rows[0]
        if (Test-Cancelled) { Set-ServerState $RunServerId 'Cancelled' 'Run cancelled before this server started' }
        elseif ($s.Status -eq 'Queued') {
            Write-Host "===== $($s.ServerName) -> $($s.TargetLabel) $($s.TargetBuild)" -ForegroundColor Cyan
            try { Invoke-PatchServer $s $allowRestart $allowPrimary }
            catch { Set-ServerState $RunServerId 'Failed' ("Error: " + $_.Exception.Message) }
        }
    }
    try { Stop-Transcript | Out-Null } catch { }
    return
}

Write-RunLog $null "Run $RunId started on $env:COMPUTERNAME by $env:USERDOMAIN\$env:USERNAME, server access as $runAs (restart allowed: $allowRestart, AG primary allowed: $allowPrimary, pre-patch backup: $BackupMethod, alert on health FAIL: $AlertMode$(if ($AlertMode -ne 'None') { " -> $AlertMailTo" }), integrity check: $IntegrityCheck, AG failover: $AgFailover, at the same time: $MaxParallel)"

$servers = Invoke-AdminSql @"
SELECT rs.*, s.AGNames AS SrvAGNames, s.AGRole AS SrvAGRole
FROM patch.PatchRunServer rs LEFT JOIN patch.Server s ON s.server_id = rs.server_id
WHERE rs.run_id = @r AND rs.Status = 'Queued' ORDER BY rs.Seq
"@ @{ r = $RunId }

if ($MaxParallel -le 1 -or $servers.Rows.Count -le 1) {
    foreach ($s in $servers.Rows) {
        if (Test-Cancelled) { Set-ServerState ([int]$s.run_server_id) 'Cancelled' 'Run cancelled before this server started'; continue }
        Write-Host ''
        Write-Host "===== $($s.ServerName) -> $($s.TargetLabel) $($s.TargetBuild)" -ForegroundColor Cyan
        try { Invoke-PatchServer $s $allowRestart $allowPrimary }
        catch { Set-ServerState ([int]$s.run_server_id) 'Failed' ("Error: " + $_.Exception.Message) }
    }
} else {
    # Several servers at the same time, each in its own worker process (this script with -RunServerId). Safety rules:
    #   - never two instances on the same Windows host at once (setup / restart are per host)
    #   - never two replicas of the same AG at once (the AG keeps a working replica)
    #   - an AG primary that will be failed over waits until every other server of its AG(s) in this run has finished
    $hostOf = { param($r) $h = if ($r.HostName -isnot [DBNull] -and "$($r.HostName)") { "$($r.HostName)" } else { ("$($r.ServerName)" -split '[\\,]')[0] }; $h.ToUpperInvariant() }
    $agsOf  = { param($r) @(if ($r.SrvAGNames -isnot [DBNull]) { "$($r.SrvAGNames)" -split ',' | ForEach-Object { $_.Trim().ToUpperInvariant() } | Where-Object { $_ } }) }
    $queue = New-Object System.Collections.ArrayList
    foreach ($s in $servers.Rows) {
        [void]$queue.Add([pscustomobject]@{
            Id = [int]$s.run_server_id; Name = [string]$s.ServerName; Host = (& $hostOf $s); Ags = (& $agsOf $s)
            FailoverPrimary = ($AgFailover -and ("$($s.SrvAGRole)" -like '*PRIMARY*'))
        })
    }
    # worker command line: same arguments as this runner + -RunServerId
    $argBase = foreach ($k in $PSBoundParameters.Keys) {
        if ($k -eq 'RunServerId') { continue }
        $v = $PSBoundParameters[$k]
        if ($v -is [switch]) { if ($v.IsPresent) { "-$k" } } else { "-$k `"$("$v" -replace '"', '')`"" }
    }
    $argBase = "-NoProfile -ExecutionPolicy Bypass -File `"$PSCommandPath`" " + ($argBase -join ' ')
    $running = @{}      # run_server_id -> [pscustomobject]@{ P = process; Q = queue item }
    $finished = 'Done', 'Skipped', 'Failed', 'Cancelled'
    $cancelSeen = $false
    Write-RunLog $null "Patching up to $MaxParallel server(s) at the same time ($($queue.Count) queued)"
    while ($queue.Count -gt 0 -or $running.Count -gt 0) {
        # finished workers
        foreach ($id in @($running.Keys)) {
            $w = $running[$id]
            if (-not $w.P.HasExited) { continue }
            $st = (Invoke-AdminSql "SELECT Status FROM patch.PatchRunServer WHERE run_server_id = @id" @{ id = $id }).Rows[0].Status
            if ($st -notin $finished) {
                Set-ServerState $id 'Failed' "The worker process for this server ended unexpectedly (exit $($w.P.ExitCode)) - see %LOCALAPPDATA%\PatchAdministration\RunLogs\run_${RunId}_server_$id.log"
            }
            Write-Host ("{0:HH:mm:ss} finished: {1} ({2})" -f (Get-Date), $w.Q.Name, $st) -ForegroundColor Cyan
            $running.Remove($id)
        }
        # cancelled: nothing new starts; servers already patching finish their step
        if (-not $cancelSeen -and (Test-Cancelled)) {
            $cancelSeen = $true
            foreach ($q in $queue) { Set-ServerState $q.Id 'Cancelled' 'Run cancelled before this server started' }
            $queue.Clear()
        }
        # start what is allowed
        $startedNow = 0
        foreach ($q in @($queue)) {
            if ($running.Count -ge $MaxParallel) { break }
            $busy = @($running.Values | ForEach-Object { $_.Q })
            if ($busy | Where-Object { $_.Host -eq $q.Host }) { continue }
            if ($q.Ags.Count -and ($busy | Where-Object { @($_.Ags | Where-Object { $q.Ags -contains $_ }).Count })) { continue }
            if ($q.FailoverPrimary) {
                $others = @($queue | Where-Object { $_.Id -ne $q.Id }) + $busy
                $waitFor = @($others | Where-Object { @($_.Ags | Where-Object { $q.Ags -contains $_ }).Count })
                # never wait forever: with nothing running and nothing else startable, go
                if ($waitFor.Count -and -not ($running.Count -eq 0 -and $startedNow -eq 0 -and @($queue | Where-Object { -not $_.FailoverPrimary }).Count -eq 0)) { continue }
            }
            $p = Start-Process -FilePath 'powershell.exe' -ArgumentList "$argBase -RunServerId $($q.Id)" -WindowStyle Minimized -PassThru
            $running[$q.Id] = [pscustomobject]@{ P = $p; Q = $q }
            $queue.Remove($q); $startedNow++
            Write-RunLog $q.Id "Started (worker pid $($p.Id)); $($running.Count) of $MaxParallel running, $($queue.Count) waiting"
        }
        Start-Sleep -Seconds 5
    }
}

# AG pairs: put each AG's primary where the run says (KeepPrimary); NULL = leave it where it ended up
$agFail = 0
if ($AgFailover -and -not (Test-Cancelled)) {
    foreach ($a in (Invoke-AdminSql "SELECT AGName, OriginalPrimary, KeepPrimary FROM patch.PatchRunAG WHERE run_id = @r" @{ r = $RunId }).Rows) {
        $ag = [string]$a.AGName
        $keep = if ($a.KeepPrimary -is [DBNull]) { '' } else { [string]$a.KeepPrimary }
        try {
            $probe = if ($keep) { $keep } else { [string]$a.OriginalPrimary }
            $cur = Get-AgPrimary $probe $ag
            if (-not $keep) { $st = "OK left on $cur (no preferred primary)" }
            elseif ($cur -eq $keep) { $st = "OK $keep is primary" }
            else {
                # only to a replica that is not behind the others (it was patched in this run or already current)
                $mine = Invoke-AdminSql "SELECT TOP (1) Status, TargetBuild FROM patch.PatchRunServer WHERE run_id = @r AND (ServerName = @k OR ServerName LIKE @k + ',%') ORDER BY Seq" @{ r = $RunId; k = $keep }
                $behind = $false
                if ($mine.Rows.Count -gt 0) { $behind = (ConvertTo-Build (Get-SqlState $keep).Build) -lt (ConvertTo-Build $mine.Rows[0].TargetBuild) }
                if ($behind) { $st = "WARN $keep is not on the target build ($($mine.Rows[0].Status)) - primary left on $cur" }
                else {
                    Write-RunLog $null "Keep primary: $ag back to $keep (now on $cur)"
                    $res = Invoke-AgFailover $null $ag $keep $cur
                    $st = "$($res.Status) $($res.Text)"
                }
            }
        } catch { $st = "FAIL $($_.Exception.Message.Trim())" }
        if ($st.Length -gt 400) { $st = $st.Substring(0, 397) + '...' }
        Invoke-AdminSql "UPDATE patch.PatchRunAG SET Status = @s WHERE run_id = @r AND AGName = @a" @{ s = $st; r = $RunId; a = $ag } -NonQuery
        Write-RunLog $null "AG $ag : $st" $(if ($st -like 'OK*') { 'Ok' } elseif ($st -like 'WARN*') { 'Warn' } else { 'Error' })
        if ($st -like 'FAIL*') {
            $agFail++
            Send-DbaAlert $null "[Patch Administration] AG $ag could not be moved back to $keep (run $RunId)" "Patch run $RunId : $st"
        }
    }
}

$sum = (Invoke-AdminSql "SELECT Status, COUNT(*) AS N FROM patch.PatchRunServer WHERE run_id = @r GROUP BY Status" @{ r = $RunId }).Rows
$failed = ($sum | Where-Object Status -eq 'Failed' | Measure-Object N -Sum).Sum
$failed += [int](Invoke-AdminSql "SELECT COUNT(*) AS n FROM patch.PatchRunServer WHERE run_id = @r AND Status = 'Done' AND (PostHealth = 'FAIL' OR IntegrityStatus LIKE 'FAIL%' OR DbHealth LIKE 'FAIL%')" @{ r = $RunId }).Rows[0].n
$failed += $agFail
$final = if (Test-Cancelled) { 'Cancelled' } elseif ($failed -gt 0) { 'Failed' } else { 'Done' }
Invoke-AdminSql "UPDATE patch.PatchRun SET Status = @st, EndedDT = SYSDATETIME() WHERE run_id = @r" @{ st = $final; r = $RunId } -NonQuery
if ($CredentialFile) { Remove-Item -LiteralPath $CredentialFile -Force -ErrorAction SilentlyContinue }
Write-RunLog $null ("Run $RunId finished: $final  (" + (($sum | ForEach-Object { "$($_.Status)=$($_.N)" }) -join ', ') + ")") $(if ($final -eq 'Done') { 'Ok' } else { 'Warn' })

# App owners (chosen per application in the Run Patch window): "patched, all databases online" - only when every
# server of that application in this run is patched and all its databases are online (AppOwnerNotice.ps1 checks live)
$hasNotify = [int](Invoke-AdminSql "SELECT CASE WHEN OBJECT_ID('patch.PatchRunNotify') IS NULL THEN 0 ELSE 1 END AS x").Rows[0].x
if ($hasNotify) {
    $noticeScript = Join-Path $PSScriptRoot 'AppOwnerNotice.ps1'
    foreach ($n in (Invoke-AdminSql "SELECT notify_id, Application, MailTo, ServerIds FROM patch.PatchRunNotify WHERE run_id = @r AND SentDT IS NULL ORDER BY Application" @{ r = $RunId }).Rows) {
        $app = [string]$n.Application
        $ids = @(([string]$n.ServerIds -split ',') | Where-Object { $_ -match '^\d+$' } | ForEach-Object { [int]$_ })
        $rs = @((Invoke-AdminSql "SELECT run_server_id, server_id, ServerName, Status FROM patch.PatchRunServer WHERE run_id = @r" @{ r = $RunId }).Rows |
                Where-Object { $ids -contains [int]$_.server_id })
        $notDone = @($rs | Where-Object { $_.Status -ne 'Done' })
        $st = $null
        if (-not $rs.Count) { $st = 'Not sent - none of its servers are in this run' }
        elseif ($notDone.Count) { $st = 'Not sent - not patched: ' + (($notDone | ForEach-Object { "$($_.ServerName) ($($_.Status))" }) -join ', ') }
        elseif (-not (Test-Path -LiteralPath $noticeScript)) { $st = 'Not sent - AppOwnerNotice.ps1 not found next to the runner' }
        else {
            try {
                $a = @{ RunId = $RunId; AdminServer = $AdminServer; AdminDb = $AdminDb; MailProfile = $MailProfile; DbaContact = $AppOwnerDbaContact
                        RunServerIds = (($rs | ForEach-Object { $_.run_server_id }) -join ','); MailTo = [string]$n.MailTo }
                if ($AppOwnerCc) { $a.Cc = $AppOwnerCc; $a.ReplyTo = $AppOwnerCc }
                $subj = & $noticeScript @a
                $st = 'Sent ' + (Get-Date).ToString('MM/dd HH:mm') + ' to ' + $n.MailTo
                Write-RunLog $null "App owners of $app mailed ($($n.MailTo)): $subj" 'Ok'
            } catch { $st = 'Not sent - ' + ($_.Exception.Message.Trim() -replace '\s+', ' ') }
        }
        if ($st -like 'Not sent*') { Write-RunLog $null "App owners of $app NOT mailed: $($st.Substring(11))" 'Warn' }
        Invoke-AdminSql "UPDATE patch.PatchRunNotify SET Status = @s, SentDT = CASE WHEN @s LIKE 'Sent%' THEN SYSDATETIME() END WHERE notify_id = @id" @{ s = $(if ($st.Length -gt 1000) { $st.Substring(0, 1000) } else { $st }); id = $n.notify_id } -NonQuery
    }
}

# HTML summary report for the DBAs (every run, success or not): address chosen in the Run Patch window, else -ReportMailTo
$runMail = Invoke-AdminSql "SELECT CASE WHEN COL_LENGTH('patch.PatchRun','ReportMailTo') IS NULL THEN NULL ELSE 1 END AS x"
if ($runMail.Rows[0].x -isnot [DBNull]) {
    $m = (Invoke-AdminSql "SELECT ReportMailTo FROM patch.PatchRun WHERE run_id = @r" @{ r = $RunId }).Rows[0].ReportMailTo
    if ($m -isnot [DBNull] -and "$m".Trim()) { $ReportMailTo = "$m".Trim() }
}
if ($ReportMailTo) {
    $reportScript = Join-Path $PSScriptRoot 'RunReport.ps1'
    if (-not (Test-Path -LiteralPath $reportScript)) { Write-RunLog $null "RunReport.ps1 not found next to the runner - no summary mail" 'Warn' }
    else {
        try {
            $rep = & $reportScript -RunId $RunId -AdminServer $AdminServer -AdminDb $AdminDb -MailTo $ReportMailTo -MailProfile $MailProfile
            Write-RunLog $null "Summary report mailed to $ReportMailTo : $($rep.Subject)" 'Info'
        } catch { Write-RunLog $null "Could not send the summary report: $($_.Exception.Message.Trim())" 'Warn' }
    }
}
