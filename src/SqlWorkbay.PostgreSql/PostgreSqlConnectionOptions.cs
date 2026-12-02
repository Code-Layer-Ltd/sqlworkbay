using Npgsql;

namespace SqlWorkbay.PostgreSql;

public enum PostgreSqlTlsMode
{
    VerifyFull,
    Require,
    Disable
}

public sealed class PostgreSqlConnectionOptions(string host, ushort port, string user, string password)
{
    public string Host { get; } = host;
    public ushort Port { get; } = port;
    public string User { get; } = user;
    public string Password { get; } = password;
    public string Database { get; init; } = "";
    public string RootCertificate { get; init; } = "";
    public PostgreSqlTlsMode TlsMode { get; init; } = PostgreSqlTlsMode.VerifyFull;

    internal NpgsqlConnection CreateConnection(string? database = null)
    {
        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = Host,
            Port = Port,
            Username = User,
            Password = Password,
            Database = string.IsNullOrEmpty(database) ? Database : database,
            SslMode = TlsMode switch
            {
                PostgreSqlTlsMode.VerifyFull => SslMode.VerifyFull,
                PostgreSqlTlsMode.Require => SslMode.Require,
                PostgreSqlTlsMode.Disable => SslMode.Disable,
                _ => throw new ArgumentOutOfRangeException(nameof(TlsMode))
            },
            GssEncryptionMode = GssEncryptionMode.Disable,
            ApplicationName = "SQL Workbay",
            Pooling = false
        };
        if (TlsMode == PostgreSqlTlsMode.VerifyFull && RootCertificate.Length > 0)
        {
            builder.RootCertificate = RootCertificate;
        }
        return new NpgsqlConnection(builder.ConnectionString);
    }
}
