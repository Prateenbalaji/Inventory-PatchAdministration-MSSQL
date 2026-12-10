<#
.SYNOPSIS
    Patch Administration "Reboot Now": restarts Windows on the servers in -HostsFile one after another and waits for each to come back. The app starts one of these per host, several at once (never two hosts of the same AG together).
    Input : -HostsFile with one "server_id|hostname" per line (one line per host), optional -CredentialFile (patch account, DPAPI).
    Output: tab-separated lines as it goes:
              server_id <TAB> STEP <TAB> text      progress (shown in the app's status bar)
              server_id <TAB> OK|ERROR <TAB> text  final result for that host
    A host that does not come back stops the remaining reboots (nothing else is restarted).
#>
param(
    [Parameter(Mandatory)][string]$HostsFile,
    [string]$CredentialFile,
    [int]$DownTimeoutMin = 10,     # time for the server to go down after the restart command
    [int]$UpTimeoutMin = 30        # time for it to answer WinRM again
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

function Out-Line($id, $kind, $text) { [Console]::Out.WriteLine("$id`t$kind`t$(($text -replace '\s+', ' ').Trim())"); [Console]::Out.Flush() }
function Get-Boot($h) { Invoke-Command -ComputerName $h @credArgs -ScriptBlock { (Get-CimInstance Win32_OperatingSystem).LastBootUpTime } -ErrorAction Stop }

$stop = $false
foreach ($line in Get-Content -LiteralPath $HostsFile) {
    if (-not $line.Trim()) { continue }
    $id, $hostName = $line.Split('|', 2)
    if ($stop) { Out-Line $id 'ERROR' "Not restarted - an earlier server did not come back"; continue }
    try {
        $boot = Get-Boot $hostName
        Out-Line $id 'STEP' "$hostName : restarting (last boot $($boot.ToString('MM/dd HH:mm')))"
        Invoke-Command -ComputerName $hostName @credArgs -ScriptBlock { Restart-Computer -Force } -ErrorAction Stop

        # wait until the old boot is gone (WinRM down, or a newer boot time)
        $deadline = (Get-Date).AddMinutes($DownTimeoutMin); $down = $false
        while ((Get-Date) -lt $deadline) {
            Start-Sleep -Seconds 10
            try { $b = Get-Boot $hostName; if ($b -gt $boot) { $down = $true; break } } catch { $down = $true; break }
        }
        if (-not $down) { throw "restart was requested but $hostName did not go down within $DownTimeoutMin min" }
        Out-Line $id 'STEP' "$hostName : down, waiting for it to come back"

        $deadline = (Get-Date).AddMinutes($UpTimeoutMin); $newBoot = $null
        while ((Get-Date) -lt $deadline) {
            Start-Sleep -Seconds 15
            try { $b = Get-Boot $hostName; if ($b -gt $boot) { $newBoot = $b; break } } catch { }
        }
        if (-not $newBoot) { $stop = $true; throw "$hostName did not come back within $UpTimeoutMin min - check the console" }

        # SQL services back? (automatic services that are not running, e.g. Agent delayed start is fine to report)
        Start-Sleep -Seconds 20
        $svc = Invoke-Command -ComputerName $hostName @credArgs -ErrorAction Stop -ScriptBlock {
            Get-CimInstance Win32_Service -Filter "Name LIKE 'MSSQL%' OR Name LIKE 'SQLAgent%' OR Name = 'SQLSERVERAGENT'" |
                Select-Object Name, State, StartMode
        }
        $notUp = @($svc | Where-Object { $_.StartMode -eq 'Auto' -and $_.State -ne 'Running' } | ForEach-Object { $_.Name })
        $txt = "Restarted - up since $($newBoot.ToString('MM/dd HH:mm'))"
        if ($notUp.Count) { $txt += "; not running yet: $($notUp -join ', ')" } else { $txt += "; SQL services running" }
        Out-Line $id 'OK' $txt
    }
    catch { Out-Line $id 'ERROR' $_.Exception.Message }
}
