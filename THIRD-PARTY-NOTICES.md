# Third-party notices

The project source is released under the [MIT License](LICENSE). The following NuGet packages and their dependencies carry their own terms.

| Package | Version | Purpose and terms |
| --- | --- | --- |
| MySqlConnector | 3.0.0 | Asynchronous MySQL connectivity. [MIT license](https://github.com/mysql-net/MySqlConnector/blob/master/LICENSE) |
| Microsoft.Data.SqlClient | 8.0.0 | SQL Server connectivity, Windows authentication, cancellation, and typed results. [MIT license](https://github.com/dotnet/SqlClient/blob/main/LICENSE) |
| Microsoft.SqlServer.TransactSql.ScriptDom | 180.154.0 | T-SQL parsing, statement analysis, and generated SQL validation. [MIT license](https://github.com/microsoft/SqlScriptDOM/blob/main/LICENSE) |
| Microsoft.Data.SqlClient.SNI.runtime | 8.0.0 | Native Windows networking for SqlClient. The package supplies Microsoft Software License Terms for this component. The Windows publish includes that file in `licenses`. [Package metadata](https://www.nuget.org/packages/Microsoft.Data.SqlClient.SNI.runtime/8.0.0) |
| System.Data.Odbc | 11.0.0 | ADO.NET access through Windows ODBC drivers. [MIT license](https://github.com/dotnet/runtime/blob/v11.0.0/LICENSE.TXT) |
| System.Data.OleDb | 11.0.0 | ADO.NET access through Windows OLE DB providers. Its .NET dependencies include ConfigurationManager, EventLog, PerformanceCounter, and ProtectedData. [MIT license](https://github.com/dotnet/runtime/blob/v11.0.0/LICENSE.TXT) |
| Npgsql | 11.0.0 | PostgreSQL connectivity and typed results. [PostgreSQL license](https://www.nuget.org/packages/Npgsql/11.0.0/License) |
| MongoDB.Driver and MongoDB.Bson | 3.14.1 | MongoDB connectivity, BSON, and Extended JSON. The Windows publish includes the driver and dependency terms in [licenses/MongoDB.txt](licenses/MongoDB.txt). |
| AWS SDK for .NET (RDS Data Service, STS, SSO, SSO OIDC, Core, and Extensions.Numerics) | See [RDS Data API lockfile](src/SqlWorkbay.RdsData/packages.lock.json) | Aurora Data API connectivity and AWS credential resolution. The Windows publish includes the [Apache-2.0 license](licenses/AWSSDK.License.txt) and [AWS notice](licenses/AWSSDK.Notice.txt). |
| Microsoft.Data.Sqlite | 11.0.0 | Managed SQLite connectivity. [MIT license](https://www.nuget.org/packages/Microsoft.Data.Sqlite/11.0.0/License) |
| SQLitePCLRaw | 3.0.5 | Managed bindings for the SQLite library. [Apache-2.0 license](https://www.nuget.org/packages/SQLitePCLRaw.core/3.0.5/License) |
| SQLite | 3.53.4 | Bundled native SQLite runtime. [Public domain dedication](https://www.sqlite.org/copyright.html) |

Review the resolved dependencies and their versions in the [App lockfile](src/SqlWorkbay.App/packages.lock.json), the [SQL Server lockfile](src/SqlWorkbay.SqlServer/packages.lock.json), and the [ODBC and OLE DB lockfile](src/SqlWorkbay.Drivers/packages.lock.json). Include the applicable dependency and bundled .NET notices when preparing a public binary release.
