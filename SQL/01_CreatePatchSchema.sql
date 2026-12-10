/* =====================================================================
   Patch Administration - schema for the Admin database
   Run against: SQLADMIN01 (prod) / SQLADMINTEST01 (test), DB = Admin
   Safe to re-run: every object is created only if missing.
   ===================================================================== */
IF SCHEMA_ID('patch') IS NULL EXEC('CREATE SCHEMA patch AUTHORIZATION dbo');
GO

/* One row per server / SQL instance that gets patched */
IF OBJECT_ID('patch.Server') IS NULL
CREATE TABLE patch.Server
(
    server_id        int IDENTITY(1,1) NOT NULL CONSTRAINT PK_patch_Server PRIMARY KEY,
    ServerName       nvarchar(256)  NOT NULL,          -- connect name: HOST, HOST\INSTANCE or HOST,PORT
    HostName         nvarchar(128)  NULL,
    instance_id      int            NULL,              -- link to app.vw_Instance (Inventory)
    Environment      nvarchar(100)  NULL,
    Application      nvarchar(256)  NULL,
    Notes            nvarchar(max)  NULL,
    Inactive         bit            NOT NULL CONSTRAINT DF_patch_Server_Inactive DEFAULT (0),

    /* last connectivity / AG check results */
    LastCheckDT      datetime2(0)   NULL,
    DnsOK            bit            NULL,
    PingOK           bit            NULL,
    PortOK           bit            NULL,
    SqlOK            bit            NULL,
    CheckMessage     nvarchar(4000) NULL,
    SqlServerName    nvarchar(256)  NULL,
    SqlVersion       nvarchar(50)   NULL,
    ProductLevel     nvarchar(50)   NULL,
    UpdateLevel      nvarchar(50)   NULL,
    Edition          nvarchar(128)  NULL,
    IsHadrEnabled    bit            NULL,
    IsClustered      bit            NULL,
    SqlStartDT       datetime2(0)   NULL,
    AGNames          nvarchar(1000) NULL,
    AGRole           nvarchar(100)  NULL,
    AGHealth         nvarchar(50)   NULL,
    PatchReadiness   nvarchar(200)  NULL,

    CreatedBy        nvarchar(128)  NOT NULL CONSTRAINT DF_patch_Server_CreatedBy DEFAULT (SUSER_SNAME()),
    CreatedDT        datetime2(0)   NOT NULL CONSTRAINT DF_patch_Server_CreatedDT DEFAULT (SYSDATETIME()),
    LastModifiedBy   nvarchar(128)  NULL,
    LastModifiedDT   datetime2(0)   NULL,
    CONSTRAINT UQ_patch_Server_ServerName UNIQUE (ServerName)
);
GO

/* Exactly ONE schedule per server (UNIQUE server_id) */
IF OBJECT_ID('patch.Schedule') IS NULL
CREATE TABLE patch.Schedule
(
    schedule_id      int IDENTITY(1,1) NOT NULL CONSTRAINT PK_patch_Schedule PRIMARY KEY,
    server_id        int           NOT NULL CONSTRAINT FK_patch_Schedule_Server REFERENCES patch.Server(server_id) ON DELETE CASCADE,
    PatchGroup       nvarchar(50)  NULL,                -- e.g. Wave 1, Wave 2, Non-prod
    ScheduleType     varchar(20)   NOT NULL,            -- PatchTuesday | NthWeekday | OneTime
    OffsetDays       int           NULL,                -- PatchTuesday: days after 2nd Tuesday
    WeekOfMonth      tinyint       NULL,                -- NthWeekday: 1-4, 5 = last
    WeekDay          tinyint       NULL,                -- NthWeekday: 0 = Sunday .. 6 = Saturday
    OneTimeDate      date          NULL,                -- OneTime
    StartTime        time(0)       NOT NULL,
    DurationMin      int           NOT NULL CONSTRAINT DF_patch_Schedule_Duration DEFAULT (120),
    PatchOrder       int           NOT NULL CONSTRAINT DF_patch_Schedule_Order DEFAULT (1),
    IsEnabled        bit           NOT NULL CONSTRAINT DF_patch_Schedule_Enabled DEFAULT (1),
    Notes            nvarchar(max) NULL,
    LastPatchedDT    datetime2(0)  NULL,
    LastPatchedBy    nvarchar(128) NULL,
    LastModifiedBy   nvarchar(128) NULL,
    LastModifiedDT   datetime2(0)  NULL,
    CONSTRAINT UQ_patch_Schedule_Server UNIQUE (server_id),
    CONSTRAINT CK_patch_Schedule_Type CHECK (ScheduleType IN ('PatchTuesday','NthWeekday','OneTime'))
);
GO

/* Latest AG replica snapshot per checked server */
IF OBJECT_ID('patch.AGReplicaStatus') IS NULL
CREATE TABLE patch.AGReplicaStatus
(
    ag_status_id      bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_patch_AGReplicaStatus PRIMARY KEY,
    server_id         int           NOT NULL CONSTRAINT FK_patch_AGReplicaStatus_Server REFERENCES patch.Server(server_id) ON DELETE CASCADE,
    CheckDT           datetime2(0)  NOT NULL,
    AGName            sysname       NOT NULL,
    ReplicaServer     nvarchar(256) NOT NULL,
    Role              nvarchar(60)  NULL,
    AvailabilityMode  nvarchar(60)  NULL,
    FailoverMode      nvarchar(60)  NULL,
    SyncHealth        nvarchar(60)  NULL,
    ConnectedState    nvarchar(60)  NULL,
    Listener          nvarchar(256) NULL,
    IsLocal           bit           NULL,
    DbCount           int           NULL,
    DbNotSynced       int           NULL,
    MaxLogSendQueueKB bigint        NULL,
    MaxRedoQueueKB    bigint        NULL
);
GO

/* History of every check run */
IF OBJECT_ID('patch.CheckLog') IS NULL
CREATE TABLE patch.CheckLog
(
    log_id     bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_patch_CheckLog PRIMARY KEY,
    server_id  int           NOT NULL CONSTRAINT FK_patch_CheckLog_Server REFERENCES patch.Server(server_id) ON DELETE CASCADE,
    CheckDT    datetime2(0)  NOT NULL CONSTRAINT DF_patch_CheckLog_DT DEFAULT (SYSDATETIME()),
    CheckType  varchar(20)   NOT NULL,                  -- Connectivity | AG | Patched
    Success    bit           NOT NULL,
    Detail     nvarchar(max) NULL,
    CheckedBy  nvarchar(128) NOT NULL CONSTRAINT DF_patch_CheckLog_By DEFAULT (SUSER_SNAME())
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_patch_CheckLog_Server')
    CREATE INDEX IX_patch_CheckLog_Server ON patch.CheckLog(server_id, CheckDT DESC);
GO

/* v1.1: can the server itself see the approved patch file on the share? */
IF COL_LENGTH('patch.Server', 'PatchFileOK') IS NULL
    ALTER TABLE patch.Server ADD PatchFileOK bit NULL, PatchFileCheck nvarchar(600) NULL;
GO

/* v1.3: Last Patched lives on the server (a server without a schedule can still be patched) */
IF COL_LENGTH('patch.Server', 'LastPatchedDT') IS NULL
    ALTER TABLE patch.Server ADD LastPatchedDT datetime2(0) NULL, LastPatchedBy nvarchar(128) NULL;
GO
/* backfill from schedules and from 'Patched' history (e.g. runs that finished before v1.3) */
UPDATE s SET LastPatchedDT = x.DT, LastPatchedBy = x.ByWho
FROM patch.Server s
CROSS APPLY (SELECT TOP (1) DT, ByWho FROM (
                SELECT sc.LastPatchedDT AS DT, sc.LastPatchedBy AS ByWho FROM patch.Schedule sc WHERE sc.server_id = s.server_id AND sc.LastPatchedDT IS NOT NULL
                UNION ALL
                SELECT l.CheckDT, l.CheckedBy FROM patch.CheckLog l WHERE l.server_id = s.server_id AND l.CheckType = 'Patched' AND l.Success = 1
             ) h ORDER BY DT DESC) x
WHERE s.LastPatchedDT IS NULL;
GO

/* v1.2: patch execution - one run = one or more servers patched in sequence by PatchRunner.ps1 */
IF OBJECT_ID('patch.PatchRun') IS NULL
CREATE TABLE patch.PatchRun
(
    run_id        int IDENTITY(1,1) NOT NULL CONSTRAINT PK_patch_PatchRun PRIMARY KEY,
    Status        varchar(20)   NOT NULL CONSTRAINT DF_patch_PatchRun_Status DEFAULT ('Queued'),  -- Queued | Running | Done | Failed | Cancelled
    ScheduledDT   datetime2(0)  NULL,          -- NULL = run now
    AllowRestart  bit           NOT NULL CONSTRAINT DF_patch_PatchRun_Restart DEFAULT (0),
    AllowPrimary  bit           NOT NULL CONSTRAINT DF_patch_PatchRun_Primary DEFAULT (0),
    TaskName      nvarchar(200) NULL,          -- Windows scheduled task on the DBA PC
    RunnerHost    nvarchar(128) NULL,
    CreatedBy     nvarchar(128) NOT NULL CONSTRAINT DF_patch_PatchRun_By DEFAULT (SUSER_SNAME()),
    CreatedDT     datetime2(0)  NOT NULL CONSTRAINT DF_patch_PatchRun_DT DEFAULT (SYSDATETIME()),
    StartedDT     datetime2(0)  NULL,
    EndedDT       datetime2(0)  NULL
);
GO
IF OBJECT_ID('patch.PatchRunServer') IS NULL
CREATE TABLE patch.PatchRunServer
(
    run_server_id int IDENTITY(1,1) NOT NULL CONSTRAINT PK_patch_PatchRunServer PRIMARY KEY,
    run_id        int           NOT NULL CONSTRAINT FK_patch_PatchRunServer_Run REFERENCES patch.PatchRun(run_id) ON DELETE CASCADE,
    server_id     int           NOT NULL,
    Seq           int           NOT NULL,
    ServerName    nvarchar(256) NOT NULL,
    HostName      nvarchar(128) NULL,
    TargetKB      varchar(20)   NULL,
    TargetLabel   nvarchar(50)  NULL,
    TargetBuild   varchar(30)   NOT NULL,
    TargetFile    nvarchar(400) NOT NULL,
    Status        varchar(20)   NOT NULL CONSTRAINT DF_patch_PatchRunServer_Status DEFAULT ('Queued'),
                  -- Queued | Prechecks | Copying | Installing | Restarting | Verifying | Done | Skipped | Failed | Cancelled
    Step          nvarchar(1000) NULL,
    BuildBefore   varchar(30)   NULL,
    BuildAfter    varchar(30)   NULL,
    ExitCode      int           NULL,
    StartedDT     datetime2(0)  NULL,
    EndedDT       datetime2(0)  NULL,
    LastUpdateDT  datetime2(0)  NULL
);
GO
IF OBJECT_ID('patch.PatchRunLog') IS NULL
CREATE TABLE patch.PatchRunLog
(
    log_id        bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_patch_PatchRunLog PRIMARY KEY,
    run_id        int           NOT NULL CONSTRAINT FK_patch_PatchRunLog_Run REFERENCES patch.PatchRun(run_id) ON DELETE CASCADE,
    run_server_id int           NULL,
    LogDT         datetime2(0)  NOT NULL CONSTRAINT DF_patch_PatchRunLog_DT DEFAULT (SYSDATETIME()),
    Level         varchar(10)   NOT NULL CONSTRAINT DF_patch_PatchRunLog_Level DEFAULT ('Info'),
    Message       nvarchar(max) NOT NULL
);
GO

/* Approved patch per SQL major version (13 = 2016, 14 = 2017, 15 = 2019, 16 = 2022, 17 = 2025).
   TargetFile is relative to the patch repository (\\fileserver\SQL_Source). */
IF OBJECT_ID('patch.PatchTarget') IS NULL
CREATE TABLE patch.PatchTarget
(
    MajorVersion   int           NOT NULL CONSTRAINT PK_patch_PatchTarget PRIMARY KEY,
    TargetBuild    varchar(30)   NOT NULL,              -- e.g. 16.0.4295.3 (= installer file version)
    TargetFile     nvarchar(400) NOT NULL,              -- e.g. SQL2022\SQLServer2022-KB5104824-x64_CU27.exe
    TargetKB       varchar(20)   NULL,
    TargetLabel    nvarchar(50)  NULL,                  -- e.g. CU27
    ModifiedBy     nvarchar(128) NOT NULL CONSTRAINT DF_patch_PatchTarget_By DEFAULT (SUSER_SNAME()),
    ModifiedDT     datetime2(0)  NOT NULL CONSTRAINT DF_patch_PatchTarget_DT DEFAULT (SYSDATETIME())
);
GO

/* v1.4: pending Windows reboot per server (set by the patch runner: before patching and after exit 3010) */
IF COL_LENGTH('patch.Server', 'RebootPending') IS NULL
    ALTER TABLE patch.Server ADD RebootPending bit NULL, RebootPendingReason nvarchar(400) NULL, RebootCheckDT datetime2(0) NULL;
GO
/* backfill: servers whose latest successful patch ended with 3010 and no restart */
UPDATE s SET RebootPending = 1, RebootPendingReason = N'SQL patch exit 3010 (run ' + CAST(x.run_id AS nvarchar(10)) + N')', RebootCheckDT = x.EndedDT
FROM patch.Server s
CROSS APPLY (SELECT TOP (1) rs.run_id, rs.ExitCode, rs.EndedDT, r.AllowRestart
             FROM patch.PatchRunServer rs JOIN patch.PatchRun r ON r.run_id = rs.run_id
             WHERE rs.server_id = s.server_id AND rs.Status = 'Done'
             ORDER BY rs.EndedDT DESC) x
WHERE s.RebootPending IS NULL AND x.ExitCode = 3010 AND x.AllowRestart = 0;
GO

/* v1.5: SQL health checks, pre-patch backup and DBA alerting */
IF OBJECT_ID('patch.HealthCheck') IS NULL
CREATE TABLE patch.HealthCheck
(
    health_id     bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_patch_HealthCheck PRIMARY KEY,
    server_id     int           NOT NULL CONSTRAINT FK_patch_HealthCheck_Server REFERENCES patch.Server(server_id) ON DELETE CASCADE,
    run_server_id int           NULL,                   -- set when taken by a patch run
    Phase         varchar(10)   NOT NULL,               -- Manual | Pre | Post
    CheckDT       datetime2(0)  NOT NULL CONSTRAINT DF_patch_HealthCheck_DT DEFAULT (SYSDATETIME()),
    Status        varchar(4)    NOT NULL,               -- OK | WARN | FAIL
    Summary       nvarchar(1000) NULL,
    Detail        nvarchar(max) NULL,                   -- one line per check: STATUS  Area  Detail
    CheckedBy     nvarchar(128) NOT NULL CONSTRAINT DF_patch_HealthCheck_By DEFAULT (SUSER_SNAME())
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_patch_HealthCheck_Server')
    CREATE INDEX IX_patch_HealthCheck_Server ON patch.HealthCheck(server_id, CheckDT DESC);
GO
IF COL_LENGTH('patch.Server', 'HealthStatus') IS NULL
    ALTER TABLE patch.Server ADD HealthStatus varchar(4) NULL, HealthDT datetime2(0) NULL, HealthSummary nvarchar(1000) NULL;
GO
IF COL_LENGTH('patch.PatchRun', 'BackupMethod') IS NULL
    ALTER TABLE patch.PatchRun ADD
        BackupMethod varchar(10) NOT NULL CONSTRAINT DF_patch_PatchRun_Backup DEFAULT ('None'),   -- None | AdHoc | Rubrik
        AlertMode    varchar(10) NOT NULL CONSTRAINT DF_patch_PatchRun_Alert  DEFAULT ('None');   -- None | Mail | Page
GO
IF COL_LENGTH('patch.PatchRunServer', 'BackupStatus') IS NULL
    ALTER TABLE patch.PatchRunServer ADD BackupStatus nvarchar(100) NULL, PreHealth varchar(4) NULL, PostHealth varchar(4) NULL;
GO

/* v1.6: scheduled runs start the backup (Inventory One-time target job) BackupLeadMin minutes before the window */
IF COL_LENGTH('patch.PatchRun', 'BackupLeadMin') IS NULL
    ALTER TABLE patch.PatchRun ADD BackupLeadMin int NULL;
GO
IF COL_LENGTH('patch.PatchRunServer', 'BackupStartDT') IS NULL
    ALTER TABLE patch.PatchRunServer ADD BackupStartDT datetime2(0) NULL, BackupJob nvarchar(128) NULL, inventory_instance_id int NULL;
GO

/* v1.7: per-server backup estimate (lead time), system DB backup before install, post-patch integrity check */
IF COL_LENGTH('patch.PatchRun', 'IntegrityCheck') IS NULL
    ALTER TABLE patch.PatchRun ADD IntegrityCheck bit NOT NULL CONSTRAINT DF_patch_PatchRun_Integrity DEFAULT (0);
GO
IF COL_LENGTH('patch.PatchRunServer', 'BackupEstMin') IS NULL
    ALTER TABLE patch.PatchRunServer ADD
        BackupEstMin    int NULL,              -- estimated full backup minutes (size / measured throughput)
        BackupSizeGB    decimal(12,1) NULL,
        SystemBackup    nvarchar(100) NULL,    -- OK / FAIL ... (copy-only SYSTEM_DATABASES right before install)
        IntegrityStatus nvarchar(200) NULL;    -- OK n DBs / FAIL ... (DBCC CHECKDB PHYSICAL_ONLY after patch)
GO

/* v1.8: AlwaysOn pairs - patch secondaries first, fail over automatically, patch the old primary, keep the primary where chosen */
IF COL_LENGTH('patch.PatchRun', 'AgFailover') IS NULL
    ALTER TABLE patch.PatchRun ADD AgFailover bit NOT NULL CONSTRAINT DF_patch_PatchRun_AgFailover DEFAULT (0);
GO
IF COL_LENGTH('patch.PatchRunServer', 'Failover') IS NULL
    ALTER TABLE patch.PatchRunServer ADD Failover nvarchar(300) NULL;      -- result of the planned failover before patching a primary
GO
IF OBJECT_ID('patch.PatchRunAG') IS NULL
CREATE TABLE patch.PatchRunAG
(
    run_id          int           NOT NULL CONSTRAINT FK_patch_PatchRunAG_Run REFERENCES patch.PatchRun(run_id) ON DELETE CASCADE,
    AGName          sysname       NOT NULL,
    OriginalPrimary nvarchar(256) NULL,     -- primary when the run was created
    KeepPrimary     nvarchar(256) NULL,     -- replica that must be primary at the end; NULL = leave it where it ends up
    Status          nvarchar(400) NULL,     -- result of the final failover / keep-primary step
    CONSTRAINT PK_patch_PatchRunAG PRIMARY KEY (run_id, AGName)
);
GO
/* remembered "keep primary on" choice per AG ('' = leave where it ends up, NULL row = original primary) */
IF OBJECT_ID('patch.AGPreference') IS NULL
CREATE TABLE patch.AGPreference
(
    AGName      sysname       NOT NULL CONSTRAINT PK_patch_AGPreference PRIMARY KEY,
    KeepPrimary nvarchar(256) NULL,
    ModifiedBy  nvarchar(128) NOT NULL CONSTRAINT DF_patch_AGPreference_By DEFAULT (SUSER_SNAME()),
    ModifiedDT  datetime2(0)  NOT NULL CONSTRAINT DF_patch_AGPreference_DT DEFAULT (SYSDATETIME())
);
GO

/* v1.9: per-database health after patching (state, access, AG sync, suspect pages, last full backup, CHECKDB result) */
IF OBJECT_ID('patch.DbHealth') IS NULL
CREATE TABLE patch.DbHealth
(
    db_health_id  int IDENTITY(1,1) NOT NULL CONSTRAINT PK_patch_DbHealth PRIMARY KEY,
    run_server_id int            NOT NULL,
    DatabaseName  sysname        NOT NULL,
    CheckDT       datetime2(0)   NOT NULL CONSTRAINT DF_patch_DbHealth_DT DEFAULT (SYSDATETIME()),
    Status        varchar(4)     NOT NULL,          -- OK | WARN | FAIL
    State         nvarchar(60)   NULL,              -- sys.databases.state_desc
    UserAccess    nvarchar(60)   NULL,
    ReadOnly      bit            NULL,
    RecoveryModel nvarchar(60)   NULL,
    AGName        sysname        NULL,
    AGSync        nvarchar(60)   NULL,              -- synchronization_state_desc
    AGHealth      nvarchar(60)   NULL,              -- synchronization_health_desc
    SuspectPages  int            NULL,              -- msdb.dbo.suspect_pages (823/824/checksum)
    LastFullDT    datetime2(0)   NULL,
    LogReuseWait  nvarchar(60)   NULL,
    CheckDb       nvarchar(300)  NULL,              -- DBCC CHECKDB result in this run (when the run has the integrity check)
    Detail        nvarchar(500)  NULL
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_patch_DbHealth_RunServer')
    CREATE INDEX IX_patch_DbHealth_RunServer ON patch.DbHealth (run_server_id, DatabaseName);
GO
IF COL_LENGTH('patch.PatchRunServer', 'DbHealth') IS NULL
    ALTER TABLE patch.PatchRunServer ADD DbHealth nvarchar(300) NULL;   -- summary: OK 11 of 11 databases healthy / FAIL ...
GO
/* application owners to notify after patching (addresses the DBA enters in "Notify App Owners"; remembered per server) */
IF COL_LENGTH('patch.Server', 'AppOwnerEmail') IS NULL
    ALTER TABLE patch.Server ADD AppOwnerEmail nvarchar(1000) NULL;
GO
IF COL_LENGTH('patch.PatchRunServer', 'OwnerNotifiedDT') IS NULL
    ALTER TABLE patch.PatchRunServer ADD OwnerNotifiedDT datetime2(0) NULL, OwnerNotifiedTo nvarchar(1000) NULL;
GO
/* v1.10: mails chosen in the Run Patch window, sent by the runner when the run finishes
   PatchRun.ReportMailTo = DBA summary report recipients (NULL = none)
   PatchRunNotify        = one row per application: owners mailed "patched, all databases online" */
IF COL_LENGTH('patch.PatchRun', 'ReportMailTo') IS NULL
    ALTER TABLE patch.PatchRun ADD ReportMailTo nvarchar(1000) NULL;
GO
/* how many servers the runner patches at the same time (never two on one host or two replicas of one AG); NULL = 1 */
IF COL_LENGTH('patch.PatchRun', 'MaxParallel') IS NULL
    ALTER TABLE patch.PatchRun ADD MaxParallel int NULL;
GO
IF OBJECT_ID('patch.PatchRunNotify') IS NULL
    CREATE TABLE patch.PatchRunNotify
    (
        notify_id   int IDENTITY(1,1) NOT NULL CONSTRAINT PK_patch_PatchRunNotify PRIMARY KEY,
        run_id      int NOT NULL CONSTRAINT FK_patch_PatchRunNotify_Run REFERENCES patch.PatchRun (run_id) ON DELETE CASCADE,
        Application nvarchar(200) NOT NULL,
        MailTo      nvarchar(1000) NOT NULL,
        ServerIds   varchar(1000) NOT NULL,          -- patch.Server server_id list (comma separated)
        Status      nvarchar(1000) NULL,             -- NULL = not yet; 'Sent ...' / 'Not sent - ...'
        SentDT      datetime2(0) NULL
    );
GO
/* pages for the on-call DBA: the runner adds a row, then starts the 'Page DBA - Patch' Agent job,
   which mails every unsent row to ServiceNow with its own (specific) title */
IF OBJECT_ID('patch.PageRequest') IS NULL
    CREATE TABLE patch.PageRequest
    (
        page_id    int IDENTITY(1,1) NOT NULL CONSTRAINT PK_patch_PageRequest PRIMARY KEY,
        run_id     int NULL,
        ServerName nvarchar(256) NULL,
        Subject    nvarchar(255) NOT NULL,
        Body       nvarchar(max) NULL,
        CreatedDT  datetime2(0) NOT NULL CONSTRAINT DF_patch_PageRequest_Created DEFAULT SYSDATETIME(),
        SentDT     datetime2(0) NULL
    );
GO
