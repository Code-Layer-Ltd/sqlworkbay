using Amazon.Runtime;
using Amazon.RDSDataService.Model;
using SqlWorkbay.Core;
using SqlWorkbay.Providers;

namespace SqlWorkbay.RdsData;

internal static class RdsDataProvider
{
    internal static DatabaseProvider Create(DatabaseProvider Native, Func<string, string, bool> RequiresConfirmation,
        Func<string, int, string?>? BoundedPreview = null)
    {
        bool PostgreSql = Native.Engine == DatabaseEngine.PostgreSql;
        var Engine = PostgreSql ? DatabaseEngine.RdsDataPostgreSql : DatabaseEngine.RdsDataMySql;
        return new(Engine, $"AWS RDS Data API ({Native.Name})", 0, Native.Dialect, Native.Sample,
            DatabaseFeatures.Views | (PostgreSql ? DatabaseFeatures.Schemas : DatabaseFeatures.None),
            Request => new RdsDataConnection(Request.Preferences, Native.Dialect, RequiresConfirmation, BoundedPreview),
            PreviewRequiresActiveDatabase: PostgreSql, Icon: DatabaseIcon.Cylinder,
            ClassifyError: Error => Error is StatementTimeoutException ? new(Error.Message, IsTimeout: true) : null,
            IsMetadataError: Error => Error is AmazonServiceException or AmazonClientException,
            UsesRdsData: true);
    }
}
