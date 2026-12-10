<#
.SYNOPSIS
    Patch Administration: checks for a pending Windows reboot on servers WITHOUT patching anything.
    Uses the same signals as PatchRunner.ps1 (and SQL setup's RebootRequiredCheck).
    Input : -HostsFile with one "server_id|hostname" per line, optional -CredentialFile (patch account, DPAPI).
    Output: one tab-separated line per server:  server_id <TAB> PENDING|NO|ERROR <TAB> detail
#>
param(
    [Parameter(Mandatory)][string]$HostsFile,
    [string]$CredentialFile
)
$ErrorActionPreference = 'Stop'

$credArgs = @{}
if ($CredentialFile -and (Test-Path -LiteralPath $CredentialFile)) {
    Add-Type -AssemblyName System.Security
    $lines = (Get-Content -LiteralPath $CredentialFile -Raw) -split "`n"
    $bytes = [System.Security.Cryptography.ProtectedData]::Unprotect([Convert]::FromBase64String($lines[1].Trim()),
                [Text.Encoding]::UTF8.GetBytes('PatchAdministration.PatchAccount'), 'CurrentUser')
    $sec = New-Object System.Security.SecureString
    foreach ($ch in [Text.Encoding]::UTF8.GetString($bytes).ToCharArray()) { $sec.AppendChar($ch) }
    [Array]::Clear($bytes, 0, $bytes.Length)
    $sec.MakeReadOnly()
    $credArgs = @{ Credential = (New-Object System.Management.Automation.PSCredential ($lines[0].Trim(), $sec)) }
}

$check = {
    $r = @()
    if (Test-Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending') { $r += 'Windows servicing (CBS)' }
    if (Test-Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired') { $r += 'Windows Update' }
    $pf = @((Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager' -Name PendingFileRenameOperations -ErrorAction SilentlyContinue).PendingFileRenameOperations)
    $n = @($pf | Where-Object { $_ }).Count
    if ($n -gt 0) { $r += "$n pending file rename(s)" }
    $a = (Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\ComputerName\ActiveComputerName' -ErrorAction SilentlyContinue).ComputerName
    $p = (Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\ComputerName\ComputerName' -ErrorAction SilentlyContinue).ComputerName
    if ($a -and $p -and $a -ne $p) { $r += 'computer rename' }
    $boot = (Get-CimInstance Win32_OperatingSystem).LastBootUpTime
    [pscustomobject]@{ Reasons = $r; Boot = $boot.ToString('MM/dd/yyyy HH:mm') }
}

# all servers at the same time (Invoke-Command fans out, up to 32 at once); one host can carry several instances
$ids = @{}
foreach ($line in Get-Content -LiteralPath $HostsFile) {
    if (-not $line.Trim()) { continue }
    $id, $hostName = $line.Split('|', 2)
    $k = $hostName.Trim().ToUpperInvariant()
    if (-not $ids.ContainsKey($k)) { $ids[$k] = @() }
    $ids[$k] += $id
}
if ($ids.Count -eq 0) { return }
$errs = $null
$all = @(Invoke-Command -ComputerName @($ids.Keys) @credArgs -ScriptBlock $check -ThrottleLimit 32 -ErrorAction SilentlyContinue -ErrorVariable errs)
$done = @{}
foreach ($res in $all) {
    $k = ([string]$res.PSComputerName).ToUpperInvariant()
    if (-not $ids.ContainsKey($k)) { continue }
    $done[$k] = $true
    $reasons = @($res.Reasons)
    foreach ($id in $ids[$k]) {
        if ($reasons.Count -gt 0) { "$id`tPENDING`t$($reasons -join '; ') (last boot $($res.Boot))" }
        else                      { "$id`tNO`tNo reboot pending (last boot $($res.Boot))" }
    }
}
foreach ($k in @($ids.Keys | Where-Object { -not $done.ContainsKey($_) })) {
    # error text for this host (connection errors name the computer)
    $e = @($errs | Where-Object { "$($_.TargetObject)" -eq $k -or "$($_.OriginInfo.PSComputerName)" -eq $k -or $_.Exception.Message -match [regex]::Escape($k) }) | Select-Object -First 1
    $msg = if ($e) { ($e.Exception.Message -replace '\s+', ' ').Trim() } else { 'no answer from the server (WinRM)' }
    foreach ($id in $ids[$k]) { "$id`tERROR`t$msg" }
}
