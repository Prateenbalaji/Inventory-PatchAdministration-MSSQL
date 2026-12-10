# How to use Patch Administration

This guide goes from downloading the repository to a first patch run. For what the tool does and its requirements, see [README.md](README.md).

> Try everything on **non-production** servers first. The tool stops SQL Server services and can restart Windows.

---

## 1. Get it and build it (once)

1. Download the repository: **Code → Download ZIP**, then extract it. Or:
   ```powershell
   git clone https://github.com/Prateenbalaji/Inventory-PatchAdministration-MSSQL
   ```
2. Install the [.NET SDK](https://dotnet.microsoft.com/download) if you don't have it. The app itself targets .NET Framework 4.7.2, which is already on any supported Windows.
3. In the repository folder, run:
   ```powershell
   dotnet build -c Release
   ```
4. The app is now in `bin\Release\net472\Patch Administration.exe`, with its `Scripts\` and `SQL\` folders next to it.

## 2. Point it at your environment (once)

Edit `bin\Release\net472\Patch Administration.exe.config`. It's a copy of `App.config`, and every setting is commented.

| Setting | Set it to |
|---|---|
| `ProdAdminServer` / `TestAdminServer` | SQL instance(s) that hold the tool's database ("Admin DB") |
| `AdminDatabase` | Database name on that instance (created beforehand, e.g. `Admin`) |
| `PatchRepository` | Share with the installers, one folder per version: `SQL2019\SQLServer2019-KB5xxxxxx-x64.exe`, `SQL2022\…` |
| `SystemBackupDirectory` | Share where the copy-only system database backups go, written by the SQL Server service account |
| `AlertMailTo`, `AlertMailProfile` | DBA mail list and the Database Mail profile on the Admin server |
| `RunReportMailTo`, `AppOwnerCc` | Who gets the HTML summary, and Cc/Reply-To for the application-owner mails |
| `AdHocBackupJob` | Name of the backup Agent job used before patching. See the README "Inventory integration" section, or patch with **No backup**. |
| `PageDbaJob` | Agent job that pages the on-call DBA (optional, see step 7) |

Optional limits:
- `PatchParallelism`: servers patched at once, default 4.
- `RebootParallelism`: servers restarted at once by Reboot Now, default 4.
- `CheckParallelism`: servers checked at once, default 8.
- `HealthSettleMin`: how long a post-patch health FAIL is re-checked before it counts, default 10 minutes.

## 3. First start

1. Run **Patch Administration.exe** as yourself. Your Windows login is used for every SQL connection.
2. It offers to **create / upgrade the patch tables** (`patch.*`) in the Admin DB. Click **Yes**. You can rerun this any time from **Admin → Create / Upgrade Patch Tables**.
3. Use **Admin → Change Environment** to switch between the Prod and Test Admin servers.

## 4. Add and check servers

1. Add servers:
   - **Add**: type `HOST\INSTANCE`, or just `HOST` for a default instance, and set environment and application.
   - **Import**: pick servers from your inventory database. Only available if you have the views listed in the README. Use the **Version** filter, **With CU only**, **Not in patch list yet**, then **Select All (shown)** → **Import Checked**.
2. Select servers, or none to use all visible, and run the checks:

   | Button | What it does |
   |---|---|
   | **Verify Connectivity** (F6) | DNS, ping, port, SQL login, current version / CU |
   | **Check AG** (F7) / **Check All** (F8) | AlwaysOn role, sync health, queues. "Patch Readiness" shows if it's OK to patch. |
   | **Health Check** (Ctrl+H) | Services, databases online, error log, AG health. Read-only. |
   | **Check Reboot** (Ctrl+B) | Is a Windows reboot already pending? Needs the patch account. Read-only. |

3. Fix anything red before patching. **Problems only** shows just the servers that need attention.

The grid shows **Current CU**, **Latest CU** (newest from Microsoft: green when up to date, yellow when behind), **Approved Patch** and **Compliance**.

## 5. Approve the patches

1. Open **Patch Repository** (Ctrl+R). It scans `PatchRepository` and lists the installers per SQL version.
2. **Approve** one installer per version. That's what Run Patch installs. The Compliance column then shows *Compliant* / *Behind* for each server.
3. Optional: the window also lists newer CUs from Microsoft's build list and can download them to the share using dbatools.

## 6. Patch

1. Select the servers, then click **Run Now** (start immediately) or **Run Patch…** (now or scheduled).
2. In the Run Patch window:

   | Option | Meaning |
   |---|---|
   | **When** | Now, at each server's schedule window, or at a set time. Scheduled runs need this PC on and you logged on. |
   | **Patch at the same time** | How many servers at once. The rules always apply: never two instances on one host, never two replicas of one AG; AG primaries go after their secondaries. |
   | **Allow server restart…** | Restart only if setup asks for it (exit 3010). Otherwise the server is flagged "reboot pending". |
   | **AlwaysOn: patch secondaries first, then fail over** | Recommended for AGs. Choose which replica keeps the primary afterwards. |
   | **Pre-patch backup** | Ad hoc backup job (a server whose backup fails is **not** patched) or No backup |
   | **If SQL health FAILS after patch** | Mail the DBA list / mail and page / log only |
   | **Integrity check** | `DBCC CHECKDB WITH PHYSICAL_ONLY` after patching |
   | **When the run finishes – mails** | DBA summary address, plus one row per application with the owners' emails. Owners are mailed only if their servers are patched **and** every database is online. |

3. Click **Start / Schedule**. Read the confirmation; production runs with no backup or a pending reboot ask a second time.
4. Enter the **patch account** when asked: local admin and WinRM on the servers, read access to the share. It's stored encrypted (Windows DPAPI) for this run only.

The server that hosts the Admin DB is **never** patched or rebooted by the tool. Patch it by hand, out of hours.

## 7. Watch and follow up

- **Patch Runs / Progress** (F9) shows every run and server: Prechecks → Backup → Installing → Restarting → Verifying → **Done** / Skipped / Failed, with a live log underneath. **Cancel Selected Run** stops servers that haven't started.
- When a run finishes:
  - **View Run Report**: HTML summary with a card per server listing every database.
  - **Send Summary Report…**: mails it.
  - **Notify App Owners…**: "patched – all databases online" mail, if you didn't set it up before the run.
- Servers showing **Reboot Pending**: run **Check Reboot**, then **Reboot Now**. It restarts several at a time, never two AG partners together, and waits for each to come back.
- **Paging (optional):** edit the recipient and mail profile in `SQL\02_CreatePageDbaJob.sql`, then run it on the Admin server. Choose "Mail + page" in Run Patch to use it.

## 8. Suggested first runs

1. One **non-production standalone** server: Run Now, restart allowed, alerts by mail only.
2. A non-production **AG pair**, with "patch secondaries first, then fail over" on.
3. Several non-production servers at once ("Patch at the same time" = 3).
4. Then production, in an agreed window, starting with one low-risk server.

## Troubleshooting

| Symptom | Look at |
|---|---|
| Server Failed at Prechecks | Run log: connectivity, or no approved patch for its version |
| "Share not reachable … falling back to copying" | The patch account can't read `PatchRepository` from that server. The installer is copied to `C$\SQLPatch` and cleaned up afterwards. |
| Backup FAIL, server not patched | The backup job's history on that server; the run log lists the databases with no fresh full backup |
| Post-patch health FAIL | Run log and the alert mail. Usually a service or database not online yet; it's re-checked for `HealthSettleMin` minutes first. |
| Worker window closed unexpectedly | `%LOCALAPPDATA%\PatchAdministration\RunLogs\run_<run>_server_<id>.log` |
