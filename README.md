# SQL Workbay

SQL Workbay is an open-source Windows client for **MySQL**, **MariaDB**, **SQL Server**, **PostgreSQL**, **SQLite**, **MongoDB**, **Access 97 MDB**, **ODBC**, and **OLE DB**. It combines Object Explorer, tabbed query editors, and engine-specific tools in a native .NET 11 WPF workspace. The server matrix targets MySQL 8.0 and 8.4, MariaDB 11.8, and standalone SQL Server 2022 and 2025.

SQL Workbay is published by [Code Layer Ltd.](https://www.codelayerltd.com/).

## Get started

Download `SqlWorkbay-0.3.1-win-x64.msi` from the [v0.3.1 GitHub release](https://github.com/Code-Layer-Ltd/sqlworkbay/releases/tag/v0.3.1). Run the MSI to install SQL Workbay for your Windows account, then open it from the Start menu. The installer includes .NET. On first launch, SQL Workbay displays the Microsoft SQL Client SNI license terms and remembers acceptance for your Windows account until the terms change.

If you used an earlier build named OpenSQLManagementStudio, close it before starting SQL Workbay. On first launch, SQL Workbay imports your connection profiles, settings, query history, and drafts into `%LOCALAPPDATA%\SqlWorkbay` and can still read saved passwords from Windows Credential Manager.

If you previously ran the app from an unpacked folder and kept that folder, close both copies of the app and run the installed copy once with `--migrate-from` followed by the old folder path.

```powershell
Start-Process "$env:LOCALAPPDATA\Programs\SqlWorkbay\SqlWorkbay.exe" -ArgumentList '--migrate-from "C:\path\to\previous\app"'
```

The app copies missing data files and keeps any files already in `%LOCALAPPDATA%\SqlWorkbay`. When you replace an older unpacked build in the same folder, the app checks that folder automatically. Updates and uninstall preserve the user data folder.

### Build from source

Install the .NET 11 SDK on Windows and run this from the repository root.

```powershell
dotnet run --project src/SqlWorkbay.App -c Release
```

Choose an engine in the connection dialog. SQL Server accepts an instance name or a TCP host and optional port, with Windows authentication or a SQL login. TLS verifies the server identity by default. MySQL accepts a private CA file, and SQL Server uses the Windows trust store. The app remembers the last connection in `connection.json` and named profiles in `connection-profiles.json` under `%LOCALAPPDATA%\SqlWorkbay`. Use the optional Windows Credential Manager checkbox to save a named profile's password. The JSON files contain connection preferences.

On startup, SQL Workbay restores connections that were open when the workspace closed and can be reopened with saved credentials, Windows authentication, or a database file. If no connection can be restored, the connection dialog opens.

Saved passwords are tied to the server, account, and TLS settings. Changing any of these fields clears the saved password in the connection dialog.

Select **Read-only connection** when opening or saving a profile for any provider. A read-only connection allows browsing, CSV export, and one supported `SELECT` or read-only `WITH` query at a time. SQL Workbay blocks writes, scripts with multiple statements, unrecognized function calls, and write actions such as grid edits or schema changes. Access MDB and MongoDB keep their built-in read-only query support. The status bar and Object Explorer mark connections opened in this mode.

SQLite opens the file in read-only mode. Direct MySQL, MariaDB, and PostgreSQL connections also set read-only transaction defaults. Server-side read-only credentials or a read-only database provide the permission boundary for server-side code, including code invoked through views. [SQLite connection modes](https://learn.microsoft.com/en-us/dotnet/standard/data/sqlite/connection-strings#mode) · [MySQL transaction access modes](https://dev.mysql.com/doc/refman/8.0/en/set-transaction.html) · [PostgreSQL connection defaults](https://www.postgresql.org/docs/current/runtime-config-client.html)

Choose **Connect** again to open another connection alongside the first one. Each query tab retains its server and database context. Use the status bar and tab tooltip to check the target. Choose **Disconnect** on a server in Object Explorer to close its sessions and server tools.

If the app closes after an unexpected .NET error, an error dialog shows where to find the crash log. Logs normally go in `%LOCALAPPDATA%\SqlWorkbay\CrashLogs`.

### Connect to MariaDB

Select **MariaDB** in the connection dialog and enter the server, account, and TLS settings. You can browse tables, views, columns, indexes, keys, constraints, and triggers in Object Explorer, run SQL, export results, and open the Process List. **Explain** shows estimated JSON plans and **Execute with Actual Plan** captures runtime metrics for a single SELECT.

### Open an Access 97 MDB file

Choose **Connect → Access MDB**, browse to a Jet 3 `.mdb` file, and select **Open**. Browse local tables and columns in Object Explorer. Right-click a table and choose **Select Top 100 Rows** to preview it, or run a single-table `SELECT` in the query editor. The supported SQL includes column lists, `TOP`, simple `WHERE` comparisons joined by `AND`, `IS NULL`, and `ORDER BY`. Results can be exported to CSV.

`LIKE` and `NOT LIKE` filter Text and Memo columns in SQL Workbay. Use `%` for any sequence of characters and `_` for one character. Matching is case-insensitive. The query displays a warning because the C# matcher may return different results than native SQL `LIKE`.

The built-in C# reader opens unencrypted, password-free Access 97 files in read-only mode without an Access installation or a database driver. Jet 4 `.mdb` and `.accdb` files, saved queries, linked tables, joins, and SQL writes are outside this provider's supported scope. Server administration, execution plans, and result editing are unavailable for file connections.

### Connect to PostgreSQL or open a SQLite file

Choose **PostgreSQL** in the connection dialog and enter the host, account, and optional database. The default port is 5432. SQL Workbay verifies the server identity by default and can use a private CA certificate file. For a local instance configured without TLS, select **Disable TLS**. Changing the active PostgreSQL database opens a new session for the tab, so finish any open transaction before switching.

Choose **SQLite**, browse to an existing `.sqlite`, `.sqlite3`, `.db`, or `.db3` file, and select **Open**. The SQLite runtime is included. The file opens for reading and writing, and Object Explorer shows tables and views in the opened file.

Both providers support SQL execution, table and column completion, **Select Top 100 Rows**, and CSV export. Use SQL statements for changes. Visual design, grid editing, and server administration are available through the dedicated features of MySQL and SQL Server.

### Connect through AWS RDS Data API

Choose **AWS RDS Data API (PostgreSQL)** or **AWS RDS Data API (MySQL)** in the connection dialog. Enter the Aurora cluster ARN, the Secrets Manager secret ARN for its database login, and the database name. SQL Workbay gets the AWS region from the cluster ARN. The cluster must have the Data API enabled, and your AWS identity needs permission to call `rds-data:ExecuteStatement` on the cluster and `secretsmanager:GetSecretValue` on the secret. [AWS Data API setup](https://docs.aws.amazon.com/AmazonRDS/latest/AuroraUserGuide/data-api.html) · [AWS permissions](https://docs.aws.amazon.com/AmazonRDS/latest/AuroraUserGuide/data-api.access.html)

Leave **AWS profile** blank to use the AWS SDK credential chain, or enter a named profile from your local AWS configuration. For an IAM Identity Center profile, sign in with `aws sso login --profile your-profile` before connecting. Select **Test Connection** to check access. SQL Workbay saves the connection settings and uses the AWS SDK to resolve credentials separately. [AWS credential resolution](https://docs.aws.amazon.com/sdk-for-net/v4/developer-guide/creds-assign.html) · [IAM Identity Center setup](https://docs.aws.amazon.com/sdk-for-net/v4/developer-guide/creds-idc.html)

Browse the configured database’s tables, views, and columns in Object Explorer. Run one SQL statement at a time and export query results to CSV. Each statement runs independently with autocommit. Use **Run Current Statement** for scripts and add a SQL `LIMIT` or select fewer columns when results exceed the Data API response limits. Cancel stops the app from waiting for the request. AWS may still finish a submitted statement. [Data API limits](https://docs.aws.amazon.com/AmazonRDS/latest/AuroraUserGuide/data-api.troubleshooting.html)

### Browse and query MongoDB

Choose **Connect → MongoDB** and enter a `mongodb://` or `mongodb+srv://` URI. Include a database in the URI to select it when connecting, for example `mongodb://localhost:27017/shop`. Use a named profile and **Save connection string in Windows Credential Manager** to reuse the URI.

Expand a database's **Collections** folder and choose **Preview 100 Documents** on a collection to open its documents in a query tab. The editor runs one read-only MongoDB query in [Extended JSON](https://www.mongodb.com/docs/manual/reference/mongodb-extended-json/).

```json
{"find": "orders", "filter": {"status": "open"}, "sort": {"createdAt": -1}, "limit": 100}
```

```json
{"aggregate": "orders", "pipeline": [{"$group": {"_id": "$status", "count": {"$sum": 1}}}]}
```

`find` supports `filter`, `projection`, `sort`, `skip`, and `limit`. The workspace's default preview limit applies unless the `find` specifies a limit or the pipeline ends with a `$limit` stage. Results show one document per row in canonical Extended JSON and can be exported to CSV. The grid and CSV shorten documents that exceed 64 Ki characters. Save reusable queries as `.mongo.json` files.

### Connect through ODBC or OLE DB

Choose **ODBC** or **OLE DB** in the connection dialog and paste a connection string for an installed 64-bit driver or provider. For ODBC you can use a configured 64-bit DSN or specify the driver and its options in the string.

```text
DSN=MyDataSource;
Provider=Microsoft.ACE.OLEDB.16.0;Data Source=C:\Data\Example.accdb;
```

Use **Test Connection** to check the string before connecting. Query tabs send SQL in the data source's dialect using your connection's permissions. View results in the grid, export them to CSV, and browse tables, views, and columns when the driver exposes that metadata. **Open SELECT** on a table opens an editable query. The connection string selects the catalog. Server plans, visual design, and grid editing require a dedicated database provider.

The connection string is masked. To reuse it later, give the connection a profile name and select **Save connection string in Windows Credential Manager**. Connection preferences, history, and drafts store connection identifiers without the string.

## Privacy and offline use

SQL Workbay collects no usage telemetry, metrics, or analytics. It has no cloud service and does not upload query text, database contents, or crash logs. Settings, query history, drafts, and crash logs are stored on your computer.

The app works without internet access when your database is local or reachable over a private network. Queries and results travel through the database connections you configure. The GitHub links in the **Help** menu open in your browser when you choose them.

## Features

### Query workspace

- Open independent query tabs with their own active database, session, transaction state, and results.
- See whether a transaction is open above the SQL editor, then use **Commit** or **Rollback** to act on that tab’s session. The controls support MySQL, SQL Server, PostgreSQL, and SQLite. MySQL status requires Performance Schema access and transaction instrumentation. PostgreSQL status uses `track_activities`.
- Closing or replacing a session asks before it can discard an open transaction. **Rollback** marks that tab’s results as stale. Rerun the query before exporting or editing those rows.
- A rollback in SQL submitted from the editor also marks affected results as stale. When the driver executes a script as one batch, SQL Workbay conservatively marks the batch's results as stale.
- Open one or more SQL files with **Ctrl+O**. Save the active script with **Ctrl+S** or save a copy with **Ctrl+Shift+S**. Closing a tab with unsaved edits offers to save them.
- Resume open query tabs after restarting the app, including untitled scripts and edits to SQL files. Drafts are stored in `%LOCALAPPDATA%\SqlWorkbay\QueryDrafts` five seconds after the last change. Closing the app saves any edits still waiting on the timer.
- Write SQL in an editor that colors keywords, functions, strings, numbers, comments, variables, and quoted identifiers. Use **Ctrl+Space** or type a prefix to get suggestions for keywords, functions, databases, tables, views, and columns. Completion can resolve table aliases and projected names in common CTEs and subqueries. Use the arrow keys to browse, **Tab** or **Enter** to insert, and **Esc** to dismiss.
- Use **Ctrl+F** to find text and **Ctrl+H** to replace text in the active SQL tab. Press **F3** or **Shift+F3** to move to the next or previous match.
- Run the editor or selected SQL with **F5**. The output pane opens automatically. The status bar shows elapsed time while the query runs, and **Shift+F5** cancels the active operation.
- Press **Ctrl+Enter** or choose **Query → Run Current Statement** to execute the statement at the caret on a native connection. For generic ODBC and OLE DB connections or scripts with ambiguous statement boundaries, select the SQL to run with **F5**.
- Use the toolbar to connect, disconnect, open a query, change databases, execute, cancel, explain, or toggle results. **Ctrl+N** opens a query and **Ctrl+R** toggles the output pane.
- Click **+** beside the workspace tabs to open a blank query. Drag a tab header to the insertion marker to reorder it. Use **Ctrl+W** to close the selected tab, or right-click a workspace tab to close it, close tabs to the right, or close all tabs.
- Workspace tabs scroll horizontally in one row. To use multiple rows, enable **Wrap workspace tabs onto multiple rows** under **Settings → Appearance**.
- Right-click a query tab to rename or pin it. Click its pin icon to unpin it. Names and pins are restored with the query drafts, and pinned tabs stay at the start of the strip during bulk closes.
- Turn **Word Wrap** on or off from the toolbar or **Settings → Query editor**. It applies to all query tabs.
- Choose **Edit → Format SQL** or press **Alt+Shift+F** to format the selected SQL or the entire query tab. Lists in `SELECT` and conditions joined by `AND` or `OR` in `JOIN ... ON` or `WHERE` use one tab-indented line per item. A single item stays inline. Press **Ctrl+Z** to undo formatting in one step.
- Click the toolbar options drop-down arrow at the end of the toolbar to add or remove buttons, or choose **Customize Toolbar** to reorder commands, show icons only, or restore defaults.
- Choose **Explain** or press **Ctrl+L** to request an estimated plan for a selected statement. Zoom and scroll the operator graph, select a node to inspect its details, or open the raw JSON for MySQL or XML for SQL Server. Plan cards show the table, index, estimated rows, and cost when the engine supplies them.
- Choose **Query → Execute with Actual Plan** or press **Ctrl+Shift+L** to run SQL and capture measured rows and timings. MySQL runs one `SELECT`, including queries with a `WITH` clause, and displays its `EXPLAIN ANALYZE` tree. SQL Server supports statements and scripts, with query results and messages alongside the actual XML plan. [MySQL EXPLAIN ANALYZE](https://dev.mysql.com/doc/refman/8.4/en/explain.html) · [SQL Server setup](docs/sql-server.md)
- Choose **Compare Plans…** from the Query menu or the visual plan to see two estimated or actual captures for the same engine side by side. The comparison highlights added and removed operators and changes in estimates, indexes, and runtime measurements. Recent captures are kept in memory while the workspace is open.

### Results and data editing

- Switch between separate result-set tabs and Messages. Copy selected cells without column headers.
- Choose **Copy with Headers** from the grid menu to include column names. Use **Find…** to search the retained rows across all result pages. Press **Enter** for the next match or **Shift+Enter** for the previous one.
- Choose **View JSON or XML…** to inspect and format a complete structured value captured with the results, including values shortened in the grid. The viewer can switch back to the original text.
- On MySQL and SQL Server, choose **Insert Row…**, **Duplicate Row…**, or **Delete Row…** on a result from one base table. Duplicate and delete require the complete primary key. Delete also requires a projected SQL Server rowversion or a full row with comparable original values. Review the SQL before applying the change on the original query session, then rerun the query to refresh its results.
- Edit supported values directly in the grid with **F2**, a double-click, or **Edit Value**. Stage changes to multiple cells and rows across result pages, with **Set to NULL** available for nullable columns. Choose **Preview** to review the SQL and row count. The app checks each original value and groups changes to the same primary-key row into one `UPDATE`. After execution, the grid and CSV export include the stored values for the updated cells. Unapplied drafts are retained if execution stops.
- Right-click a result tab to export the stored result snapshot to CSV, including rows on later pages. Choose **Export Spreadsheet-Safe CSV** to write formula-like text as text when opening the file in a spreadsheet.
- The JSON and XML viewer retains full values up to 2 Mi characters each within a 256 MiB temporary-storage budget across open workspaces. Larger values and values beyond the budget show their available preview. Formatting runs when you select **Format**.
- Retained grid rows share a 512 MiB local storage budget. If the budget is reached, the grid and CSV show the retained rows and the query reports the limit.
- Browse large results in a virtualized grid with page navigation. The app reads rows in batches and stores later pages in temporary files. The grid and CSV preview up to 256 columns and can shorten large cells.
- When a query returns more than eight result sets, open the later sets through **More results** after the query finishes.

### Object Explorer and server tools

- Navigate databases, tables, and views with the keyboard or mouse. SQL Server databases organize their objects by schema. Expand a table to browse Columns, Keys, Constraints, Triggers, and Indexes.
- Use **Find objects** to filter the tree across all connected databases by any part of a name, ignoring case. The tree keeps matching objects and their parent branches. Search covers databases, schemas, tables, views, columns, indexes, and other metadata exposed by each provider. Press **Enter** or **Down** from the search box to focus the first match. Press **Esc** or clear the filter to restore the previous expansion and selection.
- Drag an object from Object Explorer into the SQL editor to insert its name at the drop point. Tables, views, and routines include their qualifiers, and columns and other table members insert their own quoted names.
- Right-click a catalog folder or view and choose **Refresh** to reload its metadata without rebuilding the rest of Object Explorer.
- Right-click a database, table, view, or index and choose **Properties…** for details. Sort a database’s table list by row estimates or storage size. Table properties show their partitions and indexes, and SQL Server databases also show allocated file space. Choose **Count Rows** for a cancellable exact count of the rows visible to the connection.
- In table properties, open **Maintenance** to review and run **Analyze Table** or **Optimize Table** on MySQL. SQL Server offers **Update Statistics**, **Reorganize Index**, and **Rebuild Index**. For an index action, choose the index before reviewing the SQL.
- Right-click a table in Object Explorer or in the **Tables** tab of database properties and choose **Analyze Table…** on MySQL or **Update Statistics…** on SQL Server to open its SQL preview.
- Expand **Stored Procedures** or **Functions** under a MySQL database or SQL Server schema. Double-click a routine or choose **View Definition** to read its saved SQL. Choose **Script Changes** to open an editable draft for that server and database. SQL Server drafts use `ALTER`. MySQL drafts script a replacement and leave `DROP` commented out so you can review it first.
- Choose **View Dependencies** to see what the routine references and what references it. SQL Server shows recorded dependencies and limits incoming references to the current database. MySQL identifies possible references from visible SQL, checks incoming routine calls in the current database, and includes views that the server records as using the function. [SQL Server dependency metadata](https://learn.microsoft.com/en-us/sql/relational-databases/system-catalog-views/sys-sql-expression-dependencies-transact-sql) · [MySQL view-to-function metadata](https://dev.mysql.com/doc/refman/8.4/en/information-schema-view-routine-usage-table.html)
- Double-click a database to make it active. Double-click the active database to expand or collapse it. You can also use **Set Active Database** or the toolbar picker to change the database for the current query.
- Right-click a database and choose **New Query** to open a blank tab for that database.
- Insert a qualified preview query into an editor, or choose **Select Top 100 Rows** from a table’s context menu to run it in a new tab.
- Open **Design** from a table’s context menu. Choose a column type from the engine's dropdown and set its size or values, nullability, and attributes separately. Edit secondary indexes, review the generated SQL, and stage it in a query tab for execution.
- Choose **Create Table** from a database or its **Tables** folder. Define the table name, columns, primary key, and indexes, then review and open the generated `CREATE TABLE` in a query tab.
- Right-click a table, view, routine, or index and choose **Script as CREATE** to open its definition in an editable query tab. Table and index rows in Properties offer the same menus as Object Explorer. On MySQL, MariaDB, or SQL Server, right-click a database, or a SQL Server schema, and choose **Export Schema…** to select objects and save their definitions to one SQL file. Export uses the same formatter as **Format SQL**. Exports script visible tables, views, and SQL routines, with separate foreign-key statements after object creation. They exclude data, triggers, and permissions. Review references and choose the destination database before running the file. Use a client that supports `DELIMITER` to run a MySQL or MariaDB export that includes stored routines.
- SQL Server scripting supports ordinary tables, their supported indexes and constraints, and T-SQL views and routines. Export stops if a selected definition is unavailable or uses unsupported features such as temporal tables, indexed views, or partitioned indexes. MariaDB routine definitions are available in the export picker.
- Right-click a table, view, column, or index to **Rename** it. Use **Drop** on databases, tables, views, columns, indexes, keys, constraints, or triggers. Both commands preview the generated SQL and ask for confirmation before sending it to the server.
- Open **Server Features → Process List** to see sessions and their current statements. Refresh on demand or use the countdown and adjustable Auto Refresh interval. The default interval is five seconds. Idle connections start hidden and can be included.
- Open **Server Features → Query Profiler** to inspect completed statements or find SQL patterns ranked by total server time. Refresh on demand or select an Auto Refresh interval and follow the countdown. Double-click a statement to open its SQL in a new query tab. MySQL uses Performance Schema. SQL Server uses Extended Events and Query Store. [MySQL statement event tables](https://dev.mysql.com/doc/refman/8.4/en/performance-schema-statement-tables.html) · [SQL Server setup](docs/sql-server.md)
- Open **Server Features → Server Diagnostics** for health counters and a sampled activity trend, cumulative and recent waits, blocking sessions, and retained deadlocks. Select a blocking relationship to inspect the available statements. On MySQL, SQL Workbay reads InnoDB and table metadata locks and keeps the deadlocks observed while the tab is open. SQL Server reads retained deadlocks from `system_health`. [MySQL lock diagnostics](https://dev.mysql.com/doc/refman/8.4/en/innodb-information-schema-transactions.html) · [SQL Server diagnostics setup](docs/sql-server.md)
- Use **Workload History** to inspect MySQL statement digests, including approximate p95 and first and last seen times. **Observed Intervals** compares matching counters across refreshes in the open tab. On SQL Server, choose a Query Store window and rank statements by total time or regression. **Intervals and Waits** opens the selected query's runtime history and wait categories. The **Extended Events** view shows active sessions and their retained events. [MySQL statement summaries](https://dev.mysql.com/doc/refman/8.4/en/performance-schema-statement-summary-tables.html) · [SQL Server Query Store](https://learn.microsoft.com/en-us/sql/relational-databases/performance/monitoring-performance-by-using-the-query-store)
- Open **Server Features → Users and Permissions** to inspect visible accounts, explicit permissions, and role memberships. On MySQL, manage accounts and roles, lock or unlock accounts, set passwords, set all assigned roles as defaults or clear them, and grant or revoke global, database, table, column, and routine privileges. MySQL lists unassigned roles with other accounts. On SQL Server, choose **Server** for logins and server roles, or choose a database for users and database roles. Grant, deny, or revoke permissions at server, database, schema, object, or column scope.
- Use **Review SQL** before applying a security change. The preview identifies the server and database and hides passwords. Changes use a separate connection under the connected account. The permission lists show explicit grants and memberships visible to that account. Inherited access can also come from roles, ownership, or Windows groups. [MySQL account management](https://dev.mysql.com/doc/refman/8.4/en/access-control.html) · [SQL Server permissions](https://learn.microsoft.com/en-us/sql/relational-databases/security/permissions-database-engine)

### Settings and query history

- Open **Tools → Settings** as a workspace tab. Changes are applied immediately and saved automatically in `settings.json` under `%LOCALAPPDATA%\SqlWorkbay`.
- **Default** is a light blue palette. In **Settings → Appearance**, you can also choose **Light gray**, **Sand**, **Sage**, **Lavender**, **Dark Blue**, **Charcoal**, **Dark Teal**, or **Dark Plum**.
- Set the default SELECT preview limit, which starts at 5,000 rows. MySQL applies its session limit unless the statement specifies `LIMIT`. SQL Server retains the first rows of eligible standalone SELECT batches for the grid and CSV. Explicit `TOP` and `OFFSET … FETCH` take precedence, and capped queries may still send every row to the app.
- Choose **Query → Run Preview** on SQL Server, PostgreSQL, or SQLite to limit an eligible standalone SELECT at the database. Use **Execute** for batches, writes, or SELECT statements with their own limit.
- Enable **SAFE UPDATES** to ask for confirmation before running an `UPDATE` or `DELETE` without a `WHERE` clause, or any `TRUNCATE` or `DROP` statement.
- Search submitted SQL in the **Query History** tab. Double-click a row or choose **Open in Query** to reopen the statement as a new draft. History is kept in `query-history.json` under `%LOCALAPPDATA%\SqlWorkbay` and can be cleared or turned off.
- A history draft attaches automatically when exactly one open connection matches the saved connection identity. Choose a connection explicitly for older entries or ambiguous matches.

[Build and test](CONTRIBUTING.md) · [SQL Server setup](docs/sql-server.md) · [Project plan](PLAN.md) · [MySQL Workbench comparison](docs/mysql-workbench-alternative.html) · [MIT License](LICENSE)
