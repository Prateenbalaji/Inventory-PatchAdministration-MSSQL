# Patch Administration

A Windows desktop tool that lets SQL Server DBAs **patch many SQL Server instances safely and in parallel**: CUs and security updates, AlwaysOn-aware, with pre-patch backups, health checks before and after, an HTML report and alerts.

- **App:** C# WinForms on .NET Framework 4.7.2. Nothing to install on the servers.
- **Patching:** PowerShell over WinRM.
- **State:** stored in a SQL Server database (`patch.*` tables), so the whole team sees the same runs.

> **Use at your own risk.** This tool stops SQL Server services and can restart Windows. Try it in a non-production environment first, and read the safety rules below.

## Features

**Server list**
- Add servers by hand or import them from an inventory database.
- Filter by environment, SQL version, application, "problems only" and more.
- Columns for current CU, **latest CU released by Microsoft** (from the public [dbatools build index](https://dataplat.github.io/assets/dbatools-buildref-index.json)), approved patch and compliance.

**Checks** (run across servers at the same time)
- **Connectivity:** DNS, ping, port and SQL login.
- **AlwaysOn health:** role, sync state and queues.
- **SQL health:** services, databases, error log and AG.
- **Pending Windows reboot.**

**Patch repository**
- Scans a share of CU/SP installers, one folder per version.
- Approve one patch per SQL version.
- Downloads newer updates through dbatools.

**Patch runs** (Run Now, or scheduled per server or at a time)
- **Several servers at once**, with safety rules:
  - never two instances on the same host at the same time;
  - never two replicas of the same AG at the same time;
  - AG secondaries first, then automatic failover (synchronous only, waits until failover-ready), then the old primary, then fail back to the replica you choose.
- **Pre-patch backup** through a backup Agent job. A server whose backup fails is not patched. The run also checks every user database has a fresh full backup in msdb. Separately, a copy-only system database backup is taken right before install.
- **Install:**
  - runs straight from the share, mapped inside the WinRM session with a "patch account", so there's no double-hop;
  - tries the short name, then the FQDN, then the IP;
  - falls back to copying the installer to `C$`, and always cleans up afterwards.
- **Restarts only when setup asks for it** (exit 3010), and only if you allowed it.
- **After patching:**
  - build verification;
  - SQL health with re-checks (Agent delayed start, AG reconnect);
  - per-database health: state, access, suspect pages, AG sync;
  - optional `DBCC CHECKDB WITH PHYSICAL_ONLY`.
- **Alerts:** Database Mail to a DBA list. Optional paging through an Agent job that mails your ticketing system, with a specific title such as `ErrorAlert: PAGER - Patch - DATABASE HEALTH FAILED after patching SRV\INST (run 5)`.

**Reports and notices**
- **HTML summary report** for the DBAs, with a card per server listing every database.
- **"Patched – all databases online" mail to application owners.** It's sent only when that is actually true.

**Reboot Now**
- Restarts servers several at a time, never two AG partners together, and waits for each to come back.

**Safety rails**
- **Never patches or reboots the server that hosts the Admin database** the tool itself depends on.
- **Production runs** with no backup, or with a reboot already pending, need a second confirmation.
- **The runner waits out an Admin DB outage** (up to 30 min) instead of dying.

## Requirements

| What | Notes |
|---|---|
| Windows PC with .NET Framework 4.7.2+ and Windows PowerShell 5.1 | Where you run the app. Scheduled runs need this PC on and you logged on. |
| .NET SDK (any recent) | To build it: `dotnet build -c Release` |
| A SQL Server database for the tool ("Admin DB") | The app creates the `patch` schema on first start (`SQL\01_CreatePatchSchema.sql`). Database Mail and SQL Agent on that instance for alerts and paging. |
| Your Windows login | `sysadmin` (or enough rights) on the target instances for the SQL checks. |
| A "patch account" | Local admin plus WinRM on the servers, and read access to the patch share. Entered in a pop-up per run, kept encrypted (DPAPI) only for that run. |
| A file share with the installers | One folder per version: `SQL2019\SQLServer2019-KB5xxxxxx-x64.exe`, ... |
| [Ola Hallengren's maintenance solution](https://ola.hallengren.com) | Optional. Matches the backup folder layout used for system database backups. |

## Quick start

The step-by-step guide is in **[HOW TO USE](HOW%20TO%20USE.md)**. In short:

1. Clone and build:
   ```powershell
   dotnet build -c Release
   ```
2. Edit `bin\Release\net472\Patch Administration.exe.config` (from `App.config`). At minimum set:
   - `ProdAdminServer` / `TestAdminServer`
   - `AdminDatabase`
   - `PatchRepository`
   - `AlertMailTo`, `AlertMailProfile`
   - `SystemBackupDirectory`
   - `AdHocBackupJob`
3. Start `Patch Administration.exe` and accept **Create / Upgrade Patch Tables**.
4. Add servers. Then run **Verify Connectivity**, **Check AG** and **Health Check**.
5. Open **Patch Repository**, approve a patch per version, and try **Run Patch** on a test server.
6. Optional: run `SQL\02_CreatePageDbaJob.sql` to create the paging job. First edit the recipient (`servicedesk@example.com`) and the mail profile.

## Inventory integration (optional)

The tool was written next to an existing in-house **inventory database** and reuses some of its objects. Without them the core still works, but two features are unavailable: **Import from Inventory**, and the **pre-patch backup** (use "No backup" or add your own).

| Object (in the Admin DB) | Used for | Columns / parameters the tool reads |
|---|---|---|
| `app.vw_Instance` | Import servers | `instance_id, AliasName, AliasInstancePointerName, InstanceName, ServiceCode, Listener, VirtualPointer, environment_id, Application, AppAcronym, isClustered, Inactive, version_id, subVersion` |
| `app.vw_Environment` | Environment names | `id, description` |
| `dbo.vw_Version` | Version names in the import window | `version_id, Version` |
| `dbo.tb_Instance` | Instance id lookup for backups | `instance_id, [@@servername], ignore` |
| `dbo.tb_MasterJob`, `dbo.tb_TargetJobSchedule`, `app.sp_iTargetJob`, `app.sp_uTargetJob` | Scheduling the backup job (`AdHocBackupJob`) once on a target server, through an MSX/TSX "master job" | see `PatchRuns.ScheduleBackups` and `Invoke-TargetJobBackup` in `Scripts\PatchRunner.ps1` |

To use this tool without such an inventory, you can create views with those names over your own CMDB. Alternatively, replace `Invoke-TargetJobBackup` with a direct `sp_start_job` of a backup job that exists on every server. Contributions that make this pluggable are welcome.

## Configuration reference

All settings are in `App.config` and are commented there. The main ones:

| Key | Default | Meaning |
|---|---|---|
| `PatchParallelism` | 4 | Default "patch at the same time" in the Run Patch window |
| `RebootParallelism` | 4 | Reboot Now: servers restarted at once |
| `CheckParallelism` | 8 | Checks run at once |
| `CopyFallback` | true | Copy the installer to `C$\SQLPatch` when a server can't read the share |
| `BackupLeadMin` / `BackupMBps` / `BackupTimeoutMin` | 30 / 100 / 240 | Scheduled backup lead time, assumed speed, timeout |
| `HealthSettleMin` | 10 | Re-check a post-patch FAIL for this long before it counts |
| `AutoSendRunReport` | false | Mail the summary automatically at the end of every run |

## Project layout

```
*.cs                    WinForms app (frmMain = main window, frmRunPatch = Run Patch, PatchRuns = run creation, ...)
Scripts\PatchRunner.ps1 the runner: one process per run, plus one worker per server when patching in parallel
Scripts\HealthCheck.sql SQL health check (also used before and after patching)
Scripts\RunReport.ps1   HTML summary report     Scripts\AppOwnerNotice.ps1  application-owner mail
Scripts\CheckReboot.ps1 / RebootServer.ps1      reboot check / Reboot Now
SQL\01_CreatePatchSchema.sql   patch.* schema (idempotent, run by the app)
SQL\02_CreatePageDbaJob.sql    optional paging Agent job
```

## License

MIT – see [LICENSE](LICENSE).
