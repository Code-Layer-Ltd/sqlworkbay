# SQL Server setup

Choose **SQL Server** in the connection dialog. Enter a host or a named instance such as `DBHOST\REPORTING`. For an explicit TCP port, enter the host and port separately. Choose Windows authentication to use your current Windows identity, or choose SQL Server login and supply its credentials.

Leave **Database** blank to connect to the account's default database, then choose a database in Object Explorer. If SQL Server rejects the requested database, check that it exists on the selected instance and that your account has access. [SQL Server login and database errors](https://learn.microsoft.com/en-us/sql/relational-databases/errors-events/mssqlserver-18456-database-engine-error)

The default TLS setting verifies the server certificate using Windows trust. Install a private CA through your organization's normal trust process. Use **Certificate host** when the endpoint uses an alias and you need to supply the identity expected in the certificate. For a disposable development instance with a self-signed certificate, the **Encrypt without verifying identity** setting keeps transport encryption and skips identity verification. [SqlClient connection options](https://learn.microsoft.com/en-us/sql/connect/ado-net/connection-options)

## Queries and editing

- Run T-SQL scripts or a selection with **F5**. Standalone `GO` and `GO n` lines split batches on the same connection. Transactions and temporary tables can span batches. Local variables belong to their batch. SQLCMD commands such as `:r` and `:setvar` require a SQLCMD client. [GO semantics](https://learn.microsoft.com/en-us/sql/t-sql/language-elements/sql-server-utilities-statements-go)
- The default SELECT limit caps rows retained for simple SELECT batches without an explicit `TOP` or `OFFSET … FETCH`. Stored procedure and mixed-statement output follows the submitted script. The default cap bounds local storage and the app still reads the server's full result.
- Grid editing requires a single source table with a qualified schema name, its projected primary key, and editable projected columns. Project a `rowversion` column to include it in conflict detection. The app reads updated values after triggers run. Tables with enabled `INSTEAD OF UPDATE` triggers require user-written updates.
- The table designer opens a reviewable script in a query tab. Some alterations require a hand-written migration, including changes to an existing identity definition. Full-text and spatial index steps follow SQL Server's server and index prerequisites. [Full-text indexes](https://learn.microsoft.com/en-us/sql/t-sql/statements/create-fulltext-index-transact-sql) · [Spatial indexes](https://learn.microsoft.com/en-us/sql/t-sql/statements/create-spatial-index-transact-sql)

## Server tools

| Tool | Access and setup |
| --- | --- |
| Object Explorer | The active account sees databases it can access and metadata the server makes visible to that account. [Metadata visibility](https://learn.microsoft.com/en-us/sql/relational-databases/security/metadata-visibility-configuration) |
| Explain | The account needs the statement permissions and `SHOWPLAN` on referenced databases. Explain compiles an eligible statement on the query tab's session and displays its estimated XML plan. [SHOWPLAN_XML](https://learn.microsoft.com/en-us/sql/t-sql/statements/set-showplan-xml-transact-sql) |
| Execute with Actual Plan | The account needs statement permissions and `SHOWPLAN` on every referenced database. The selected SQL executes in the query tab session, and the actual XML plan appears alongside regular query output. The visual plan aggregates row counts and CPU time across workers and shows the longest worker elapsed time. [STATISTICS XML](https://learn.microsoft.com/en-us/sql/t-sql/statements/set-statistics-xml-transact-sql) |
| Process List | Instance-wide sessions and requests require `VIEW SERVER PERFORMANCE STATE`. [Session visibility](https://learn.microsoft.com/en-us/sql/relational-databases/system-dynamic-management-views/sys-dm-exec-sessions-transact-sql) |
| Query Profiler, Top statements | Select a database with Query Store enabled and grant `VIEW DATABASE PERFORMANCE STATE` to the monitoring account. The pane ranks captured statements by elapsed time over Query Store intervals intersecting the last 24 hours. [Query Store runtime statistics](https://learn.microsoft.com/en-us/sql/relational-databases/system-catalog-views/sys-query-store-runtime-stats-transact-sql) |
| Query Profiler, Recent statements | Have a DBA provision and start the Extended Events capture described below. Reading the capture requires `VIEW SERVER PERFORMANCE STATE`. [Extended Events targets](https://learn.microsoft.com/en-us/sql/relational-databases/extended-events/targets-for-extended-events-in-sql-server) |
| Server Diagnostics, Health, Waits, and Blocking | Grant `VIEW SERVER PERFORMANCE STATE` to read instance-wide counters, waits, and blocked requests. Activity samples are kept in the open tab. [SQL Server wait statistics](https://learn.microsoft.com/en-us/sql/relational-databases/system-dynamic-management-views/sys-dm-os-wait-stats-transact-sql) |
| Server Diagnostics, Workload History | Enable Query Store in the selected database and grant `VIEW DATABASE PERFORMANCE STATE`. Select a time window or compare it with the preceding window for regressions. Runtime and wait statistics use whole Query Store intervals. [Query Store runtime statistics](https://learn.microsoft.com/en-us/sql/relational-databases/system-catalog-views/sys-query-store-runtime-stats-transact-sql) · [Query Store wait statistics](https://learn.microsoft.com/en-us/sql/relational-databases/system-catalog-views/sys-query-store-wait-stats-transact-sql) |
| Server Diagnostics, Deadlocks and Extended Events | Grant `VIEW SERVER PERFORMANCE STATE`. Deadlocks combines retained `xml_deadlock_report` events from the `system_health` ring buffer and local rollover files. Reports appear as the server dispatches them to these targets. Extended Events shows active sessions and reads their ring buffer or current local event file. File reads are limited to recent retained events. [SQL Server deadlock guide](https://learn.microsoft.com/en-us/sql/relational-databases/sql-server-deadlocks-guide) |

### Extended Events capture for recent statements

SQL Workbay reads the active `SqlWorkbay_RecentStatements` ring buffer and can also use an existing `OpenSQL_RecentStatements` capture. The example captures SQL text for the selected database and stores it in server memory. Replace the sample database ID `7` with the value from `SELECT DB_ID(N'YourDatabase');` in both filters. Choose the capture scope and access together with your DBA.

```sql
CREATE EVENT SESSION [SqlWorkbay_RecentStatements] ON SERVER
ADD EVENT sqlserver.sql_statement_completed
(
    ACTION (sqlserver.database_name, sqlserver.session_id, sqlserver.client_app_name)
    WHERE ([sqlserver].[database_id] = (7))
),
ADD EVENT sqlserver.sp_statement_completed
(
    ACTION (sqlserver.database_name, sqlserver.session_id, sqlserver.client_app_name)
    WHERE ([sqlserver].[database_id] = (7))
)
ADD TARGET package0.ring_buffer (SET MAX_MEMORY = (1024), MAX_EVENTS_LIMIT = (500))
WITH (MAX_DISPATCH_LATENCY = 5 SECONDS);
GO
ALTER EVENT SESSION [SqlWorkbay_RecentStatements] ON SERVER STATE = START;
GO
```

Stopping the capture clears its in-memory history. To remove the capture the DBA provisioned, use the following statements. [Create event session](https://learn.microsoft.com/en-us/sql/t-sql/statements/create-event-session-transact-sql)

```sql
ALTER EVENT SESSION [SqlWorkbay_RecentStatements] ON SERVER STATE = STOP;
DROP EVENT SESSION [SqlWorkbay_RecentStatements] ON SERVER;
```
