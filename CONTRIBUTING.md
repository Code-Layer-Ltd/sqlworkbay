# Contributing

SQL Workbay is a WPF and .NET 11 Windows client. The release matrix covers MySQL 8.0 and 8.4 and targets standalone SQL Server 2022 and 2025.

## Develop and verify

Build from the repository root on Windows with the SDK pinned in `global.json`.

```powershell
dotnet restore SqlWorkbay.slnx --locked-mode
dotnet build SqlWorkbay.slnx -c Release --no-restore
dotnet run --project tests/SqlWorkbay.SmokeTests -c Release --no-build
```

Set `SQLWORKBAY_TEST_USER` and `SQLWORKBAY_TEST_PASSWORD` for a disposable MySQL test account. Set `SQLWORKBAY_TEST_HOST` and `SQLWORKBAY_TEST_PORT` when they differ from `localhost:3306`.

```powershell
dotnet run --project tests/SqlWorkbay.SmokeTests -c Release --no-build -- --mysql
```

- Set `SQLWORKBAY_TEST_CA_FILE` to an untrusted fixture CA in PEM format to exercise both rejection and certificate verification.
- Set `SQLWORKBAY_TEST_DATABASE` to a disposable schema and grant `CREATE TEMPORARY TABLES` to run the session, update, transaction, and actual-plan checks.
- Set `SQLWORKBAY_TEST_TRANSACTION_STATUS` to `1` to verify MySQL transaction detection. Enable Performance Schema transaction instrumentation and grant `SELECT` on `performance_schema.threads`, `events_transactions_current`, `setup_instruments`, and `setup_consumers`.
- Set `SQLWORKBAY_TEST_DESIGN` to `1` for the create, alter, and drop checks on a generated fixture table. This requires `CREATE`, `ALTER`, `INDEX`, `INSERT`, `DROP`, and read privileges in the disposable schema.
- Set `SQLWORKBAY_TEST_ROUTINES` to `1` to exercise routine definitions, change scripts, and dependencies in the disposable schema. Use a fixture account that can create and drop tables, views, and routines, insert and read rows, execute the routines, and read their definitions.
- Set `SQLWORKBAY_TEST_SECURITY` to `1` on a disposable MySQL instance to exercise account and role changes, password resets, and exact database privileges with partial revokes both enabled and disabled. Use a fixture administrator with access to the grant tables, permission to create and drop test databases, and permission to change the global `partial_revokes` setting. The suite restores the original setting.
- Set `SQLWORKBAY_TEST_DIAGNOSTICS` to `1` on a disposable MySQL instance with a test schema, Performance Schema instrumentation, and InnoDB deadlock detection. The suite verifies live blocking, a fixture deadlock, and sampled digest history. The fixture account needs `PROCESS`, diagnostics read access, and table creation and modification permissions in the test schema.
- Set `SQLWORKBAY_TEST_CREATE_DATABASE` to `1` to test the New Database menu on a disposable instance with permission to create and drop a generated database.
- Set `SQLWORKBAY_TEST_VERSION_PREFIX` to `8.0.` or `8.4.` when checking a specific server line.

For MariaDB, set `SQLWORKBAY_MARIADB_TEST_USER` and `SQLWORKBAY_MARIADB_TEST_PASSWORD` for a disposable fixture account that can create and drop a database. Set `SQLWORKBAY_MARIADB_TEST_HOST` and `SQLWORKBAY_MARIADB_TEST_PORT` when they differ from `127.0.0.1:3306`. The lane requires a TLS-enabled fixture and creates and drops its own database.

```powershell
dotnet run --project tests/SqlWorkbay.SmokeTests -c Release --no-build -- --mariadb
```

Run the SQL Server smoke lane on an interactive Windows runner.

```powershell
dotnet run --project tests/SqlWorkbay.SmokeTests -c Release --no-build -- --sqlserver
```

- With no settings, the lane uses Windows authentication at `localhost` and connects to `master`. Set `SQLWORKBAY_SQLSERVER_TEST_HOST`, `SQLWORKBAY_SQLSERVER_TEST_PORT`, or `SQLWORKBAY_SQLSERVER_TEST_DATABASE` to select a fixture.
- Grant the fixture account `SHOWPLAN` on the fixture databases to verify estimated and actual plan capture, ordinary result streaming, and session restoration after cancellation.
- For a SQL login, set `SQLWORKBAY_SQLSERVER_TEST_USER` and `SQLWORKBAY_SQLSERVER_TEST_PASSWORD`. Set `SQLWORKBAY_SQLSERVER_TEST_CERTIFICATE_HOST` to the expected TLS host name when it differs from the connection name. On disposable fixtures with self-signed certificates, set `SQLWORKBAY_SQLSERVER_TEST_TRUST_CERTIFICATE=1` to use the encryption-only option.
- Set `SQLWORKBAY_SQLSERVER_TEST_VERSION_PREFIX` to `16.` or `17.` for a pinned SQL Server 2022 or 2025 fixture. Set `SQLWORKBAY_SQLSERVER_TEST_DESIGN=1` on a disposable instance with database creation permission. The suite creates and removes a uniquely named database and exercises the designer, editing, routines, and Query Store inside it.
- Set `SQLWORKBAY_SQLSERVER_TEST_SECURITY=1` with the designer checks on a disposable instance. Use a fixture administrator that can create and remove test logins and roles and inspect their permissions.
- Set `SQLWORKBAY_SQLSERVER_TEST_DIAGNOSTICS=1` with the designer checks to verify SQL Server health, waits, Query Store history, live blocking, and a fixture deadlock. Use an account with instance-wide monitoring access and permission to create and remove the temporary event session.
- Use a SQL Server account without server monitoring permission to exercise limited Process List visibility. Enable `SQLWORKBAY_SQLSERVER_TEST_EXTENDED_EVENTS=1` with designer checks on a disposable instance to test a database-scoped capture. The lane creates and drops its own session when that capture name is available. [SQL Server setup](docs/sql-server.md)
- Set `SQLWORKBAY_MIXED_TEST=1` when running the MySQL lane with both fixtures configured. This checks that the two engines can run in one workspace and disconnect independently.

The initial live checks passed on MySQL 8.0.46 and 8.4.9, SQL Server 2022 build 16.00.1220 on Windows, and SQL Server 2025 build 17.00.5065 in the Developer container. The SQL Server 2025 image digest was `mcr.microsoft.com/mssql/server@sha256:05644dad1266ca3d445d1e8f6d2ebb9a6a03df9a39376e0f7b48917356dca9d9`.

To test the generic drivers, set `SQLWORKBAY_TEST_ODBC` and `SQLWORKBAY_TEST_OLEDB` to connection strings for a SQL Server fixture. Install the matching 64-bit drivers. The fixture account needs to be able to create a temporary table.

```powershell
dotnet run --project tests/SqlWorkbay.SmokeTests -c Release --no-build -- --drivers
```

## Add a database provider

1. Add a provider project that references `SqlWorkbay.Core` and `SqlWorkbay.ProviderContracts`. Implement `IDatabaseSession` and keep connectivity and query execution in the engine project.
2. Add a stable `DatabaseEngine` value. Put the `DatabaseConnection` adapter and `DatabaseProvider` definition in the engine project, including its connection fields, query language, and optional operations. Add the engine to the `InternalsVisibleTo` list in the contracts project.
3. Reference the engine project from `SqlWorkbay.Providers` and add its definition to the registry in `DatabaseProviders.cs`. Give the registry access to the engine project’s internal definition. The Windows app uses the registered capabilities to enable commands and choose controls.
4. Refresh the NuGet lockfiles and run the smoke checks.

The ODBC and OLE DB projects own their ADO.NET packages, connection factories, native metadata calls, and error code extraction. `SqlWorkbay.Drivers` shares SQL tokenization, connection and session handling, metadata filtering, and result streaming through `DbConnection`.

The PostgreSQL and SQLite providers share `DbQuerySession` for result streaming and use their own catalogs for metadata. The offline checks create and verify a temporary SQLite file. Set `SQLWORKBAY_POSTGRESQL_TEST_CONNECTION_STRING` to an Npgsql connection string for a disposable database where the account can create a schema. Choose `SSL Mode=VerifyFull`, `Require`, or `Disable` to match the fixture. Optionally set `SQLWORKBAY_POSTGRESQL_TEST_OTHER_DATABASE` to a second disposable database to exercise switching.

```powershell
dotnet run --project tests/SqlWorkbay.SmokeTests -c Release --no-build -- --postgresql
```

Set `SQLWORKBAY_MONGODB_TEST_URI` to a MongoDB fixture URI whose account can create and drop disposable databases. The live checks create two uniquely named databases and remove them when they finish.

```powershell
dotnet run --project tests/SqlWorkbay.SmokeTests -c Release --no-build -- --mongodb
```

## Build the Windows installer

Run from the repository root on Windows in PowerShell 7.4 or newer with the .NET SDK in `global.json`.

```powershell
./installer/Build-Msi.ps1
```

The script uses Windows Installer and `makecab` to create a self-contained, per-user x64 MSI and a SHA-256 checksum under `artifacts/installers`. It uses the version in `Directory.Build.props` by default. Pass `-Version` to build an installer with a specific three-part version. Use an increasing version for each pilot or release. The app installs under `%LOCALAPPDATA%\Programs\SqlWorkbay` and uses `%LOCALAPPDATA%\SqlWorkbay` for user data. For an upgrade test, install the older MSI, save settings and a profile, close the app, and install the newer MSI over it. Verify the app still has both and that Windows shows a single installed entry at the newer version. After code signing, regenerate the checksum from the signed MSI.

SQL Workbay displays the Microsoft SQL Client SNI license when the app first opens and remembers acceptance for the current Windows user until the terms change. The MSI installs the terms in `licenses/Microsoft.Data.SqlClient.SNI.runtime.txt` alongside the app's `LICENSE`. The `licenses` directory also contains license and notice files supplied by the bundled NuGet packages and .NET runtime packs. Use `msiexec /i ... /qn` for a silent install or upgrade.

Run the automated installer check in a fresh Windows account to test silent installation, migration, upgrade, and uninstall with sample data.

```powershell
./installer/Build-Msi.ps1 -Version 0.3.1
./installer/Build-Msi.ps1 -Version 0.3.2
./installer/Test-MsiUpgrade.ps1 -PreviousMsi artifacts/installers/SqlWorkbay-0.3.1-win-x64.msi `
  -UpgradeMsi artifacts/installers/SqlWorkbay-0.3.2-win-x64.msi
```

To test the rename upgrade, use the last OpenSQLManagementStudio MSI as the previous build and a SQL Workbay MSI with a higher version as the upgrade.

## Submit a change

- Keep WPF behavior in the app project and protocol or SQL generation in the respective provider project.
- Keep database reads and file I/O off the UI thread when they can block. Review cancellation and resource cleanup for new operations.
- Cover changed behavior in the smoke runner. For a database-dependent fix, include the server versions and test results.
- Keep the NuGet lockfiles current and obtain maintainer approval before adding a package. The SQL Server lockfile records the versions, dependencies, and verified hashes for Microsoft.Data.SqlClient and ScriptDom. Review driver patches and their native Windows runtime assets together. [SqlClient source and license](https://github.com/dotnet/SqlClient) · [ScriptDom source and license](https://github.com/microsoft/SqlScriptDOM)
- Keep connection files, saved query history, fixture credentials, and production data out of patches and issue reports.

The project is distributed under the [MIT License](LICENSE).
