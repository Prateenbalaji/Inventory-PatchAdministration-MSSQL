/* Patch Administration - SQL health check (read-only). Used by the app's Health Check button and by PatchRunner.ps1
   before and after patching. Returns one row per finding: Area, Status (OK | WARN | FAIL), Detail. Needs sysadmin (xp_readerrorlog). */
SET NOCOUNT ON;
DECLARE @r TABLE (Seq int IDENTITY, Area nvarchar(40), Status varchar(4), Detail nvarchar(2000));
DECLARE @start datetime = (SELECT sqlserver_start_time FROM sys.dm_os_sys_info);

INSERT @r (Area, Status, Detail)
SELECT 'Instance', 'OK', CONCAT(@@SERVERNAME, '  ', CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(30)), ' ',
       ISNULL(CAST(SERVERPROPERTY('ProductUpdateLevel') AS nvarchar(20)), ''), '  - SQL up since ', CONVERT(varchar(16), @start, 120));

/* services: engine + Agent must be running */
INSERT @r (Area, Status, Detail)
SELECT 'Service',
       CASE WHEN status_desc = 'Running' THEN 'OK' ELSE 'FAIL' END,
       CONCAT(servicename, ': ', status_desc, ' (', startup_type_desc, ')')
FROM sys.dm_server_services
WHERE servicename LIKE 'SQL Server (%' OR servicename LIKE 'SQL Server Agent (%';

/* databases that are not ONLINE (AG databases are judged by the AG checks below) */
INSERT @r (Area, Status, Detail)
SELECT 'Database',
       CASE WHEN d.state_desc IN ('RECOVERY_PENDING', 'SUSPECT', 'EMERGENCY') THEN 'FAIL' ELSE 'WARN' END,
       CONCAT(d.name, ' is ', d.state_desc)
FROM sys.databases d
WHERE d.state_desc <> 'ONLINE'
  AND NOT EXISTS (SELECT 1 FROM sys.dm_hadr_database_replica_states h WHERE h.database_id = d.database_id AND h.is_local = 1);

INSERT @r (Area, Status, Detail)
SELECT 'Databases', 'OK', CONCAT(SUM(CASE WHEN state_desc = 'ONLINE' THEN 1 ELSE 0 END), ' of ', COUNT(*), ' databases ONLINE')
FROM sys.databases;

/* error log since startup */
CREATE TABLE #log (LogDate datetime, ProcessInfo nvarchar(100), Text nvarchar(max));
BEGIN TRY
    INSERT #log EXEC master.sys.xp_readerrorlog 0, 1, N'Script level upgrade';
    INSERT @r (Area, Status, Detail)
    SELECT TOP (5) 'Upgrade script', 'FAIL', LEFT(Text, 500) FROM #log WHERE LogDate >= @start AND Text LIKE '%fail%' ORDER BY LogDate DESC;

    TRUNCATE TABLE #log;
    INSERT #log EXEC master.sys.xp_readerrorlog 0, 1, N'Severity: ';
    DECLARE @sev int = (SELECT COUNT(*) FROM #log WHERE LogDate >= @start AND (Text LIKE '%Severity: 1[7-9]%' OR Text LIKE '%Severity: 2[0-5]%'));
    INSERT @r (Area, Status, Detail)
    VALUES ('Error log', CASE WHEN @sev > 0 THEN 'WARN' ELSE 'OK' END, CONCAT(@sev, ' error(s) of severity 17+ since startup'));
END TRY
BEGIN CATCH
    INSERT @r (Area, Status, Detail) VALUES ('Error log', 'WARN', 'Could not read the error log: ' + ERROR_MESSAGE());
END CATCH;

/* AlwaysOn: local replica connected + healthy, local databases not suspended */
IF CAST(ISNULL(SERVERPROPERTY('IsHadrEnabled'), 0) AS int) = 1
BEGIN
    INSERT @r (Area, Status, Detail)
    SELECT 'AG replica',
           CASE WHEN rs.connected_state_desc = 'DISCONNECTED' THEN 'FAIL'
                WHEN rs.synchronization_health_desc = 'HEALTHY' THEN 'OK'
                WHEN rs.synchronization_health_desc = 'PARTIALLY_HEALTHY' THEN 'WARN' ELSE 'FAIL' END,
           CONCAT(ag.name, ': ', rs.role_desc, ', ', rs.connected_state_desc, ', ', rs.synchronization_health_desc)
    FROM sys.dm_hadr_availability_replica_states rs
    JOIN sys.availability_groups ag ON ag.group_id = rs.group_id
    WHERE rs.is_local = 1;

    INSERT @r (Area, Status, Detail)
    SELECT 'AG database',
           CASE WHEN drs.is_suspended = 1 THEN 'FAIL'
                WHEN drs.synchronization_health_desc = 'PARTIALLY_HEALTHY' THEN 'WARN' ELSE 'FAIL' END,
           CONCAT(ag.name, '.', DB_NAME(drs.database_id), ': ', drs.synchronization_state_desc, ', ', drs.synchronization_health_desc,
                  CASE WHEN drs.is_suspended = 1 THEN CONCAT(' - SUSPENDED (', drs.suspend_reason_desc, ')') ELSE '' END)
    FROM sys.dm_hadr_database_replica_states drs
    JOIN sys.availability_groups ag ON ag.group_id = drs.group_id
    WHERE drs.is_local = 1 AND (drs.is_suspended = 1 OR drs.synchronization_health_desc <> 'HEALTHY');

    INSERT @r (Area, Status, Detail)
    SELECT 'AG databases', 'OK', CONCAT(COUNT(*), ' local AG database(s) HEALTHY')
    FROM sys.dm_hadr_database_replica_states WHERE is_local = 1 AND is_suspended = 0 AND synchronization_health_desc = 'HEALTHY'
    HAVING COUNT(*) > 0;
END;

SELECT Area, Status, Detail FROM @r ORDER BY CASE Status WHEN 'FAIL' THEN 0 WHEN 'WARN' THEN 1 ELSE 2 END, Seq;
