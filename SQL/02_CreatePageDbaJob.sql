/* Page DBA - Patch
   Agent job on the Admin (DBA) server, started by the patch runner when a patched server fails its health checks
   (App.config PageDbaJob). Pages the on-call DBA through ServiceNow (PAGER).
   The runner first adds a row to Admin.patch.PageRequest with a specific title, e.g.
       ErrorAlert: PAGER - Patch - DATABASE HEALTH FAILED after patching SQLDEV01\INST01 (run 5)
   and this job mails every unsent row. Started by hand (or before schema v1.10): one page with the generic title.
   Safe to re-run: creates the job if missing, otherwise replaces its step. */
USE msdb;
GO
DECLARE @cmd nvarchar(max) = N'
SET NOCOUNT ON;
DECLARE @id int, @Subject nvarchar(255), @Body nvarchar(max), @sent int = 0;

IF OBJECT_ID(''Admin.patch.PageRequest'') IS NOT NULL
BEGIN
    WHILE 1 = 1
    BEGIN
        SET @id = NULL;
        SELECT TOP (1) @id = page_id, @Subject = Subject, @Body = Body
        FROM Admin.patch.PageRequest WHERE SentDT IS NULL ORDER BY page_id;
        IF @id IS NULL BREAK;

        EXEC msdb.dbo.sp_send_dbmail
            @profile_name = ''DBA_Mail_Profile'',
            @recipients   = ''servicedesk@example.com'',
            @subject      = @Subject,
            @body         = @Body,
            @importance   = ''High'';

        UPDATE Admin.patch.PageRequest SET SentDT = SYSDATETIME() WHERE page_id = @id;
        SET @sent += 1;
        PRINT ''DBA page sent to ServiceNow: '' + @Subject;
    END
END

IF @sent = 0
BEGIN
    EXEC msdb.dbo.sp_send_dbmail
        @profile_name = ''DBA_Mail_Profile'',
        @recipients   = ''servicedesk@example.com'',
        @subject      = ''ErrorAlert: PAGER - Patch - Page DBA'',
        @body         = ''Patch Administration: a patched server needs attention. Details are in the alert mail to sql-alerts@example.com.'',
        @importance   = ''High'';
    PRINT ''DBA page sent to ServiceNow (generic title).'';
END';

IF NOT EXISTS (SELECT 1 FROM dbo.sysjobs WHERE name = N'Page DBA - Patch')
BEGIN
    EXEC dbo.sp_add_job
         @job_name = N'Page DBA - Patch',
         @owner_login_name = N'sa',
         @enabled = 1,
         @description = N'Started by Patch Administration when a patched server fails its health checks: pages the on-call DBA via ServiceNow (PAGER) with the title queued in Admin.patch.PageRequest. Details go to sql-alerts@example.com.';
    EXEC dbo.sp_add_jobstep @job_name = N'Page DBA - Patch', @step_name = N'Page via ServiceNow',
         @subsystem = N'TSQL', @database_name = N'msdb', @command = @cmd;
    EXEC dbo.sp_add_jobserver @job_name = N'Page DBA - Patch', @server_name = N'(local)';
END
ELSE
BEGIN
    EXEC dbo.sp_update_job @job_name = N'Page DBA - Patch',
         @description = N'Started by Patch Administration when a patched server fails its health checks: pages the on-call DBA via ServiceNow (PAGER) with the title queued in Admin.patch.PageRequest. Details go to sql-alerts@example.com.';
    EXEC dbo.sp_update_jobstep @job_name = N'Page DBA - Patch', @step_id = 1, @command = @cmd;
END
GO
