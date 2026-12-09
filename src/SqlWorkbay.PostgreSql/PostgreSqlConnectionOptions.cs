using Npgsql;

namespace SqlWorkbay.PostgreSql;

public enum PostgreSqlTlsMode
{
    VerifyFull,
    Require,
    Disable
}

public sealed class PostgreSqlConnectionOptions(string HostArgument, ushort PortArgument, string UserArgument, string PasswordArgument)
{
    public string Host { get; } = HostArgument;
    public ushort Port { get; } = PortArgument;
    public string User { get; } = UserArgument;
    public string Password { get; } = PasswordArgument;
    public string Database { get; init; } = "";
    public string RootCertificate { get; init; } = "";
    public PostgreSqlTlsMode TlsMode { get; init; } = PostgreSqlTlsMode.VerifyFull;
    internal bool ReadOnly { get; init; }

    internal NpgsqlConnection CreateConnection(string? TargetDatabase = null)
    {
        var Builder = new NpgsqlConnectionStringBuilder
        {
            Host = Host,
            Port = Port,
            Username = User,
            Password = Password,
            Database = string.IsNullOrEmpty(TargetDatabase) ? Database : TargetDatabase,
            SslMode = ToSslMode(TlsMode),
            GssEncryptionMode = GssEncryptionMode.Disable,
            ApplicationName = "SQL Workbay",
            Pooling = false
        };
        if (ReadOnly)
        {
            Builder.Options = "-c default_transaction_read_only=on";
        }
        if (TlsMode == PostgreSqlTlsMode.VerifyFull && RootCertificate.Length > 0)
        {
            Builder.RootCertificate = RootCertificate;
        }
        return new NpgsqlConnection(Builder.ConnectionString);
    }

    private static SslMode ToSslMode(PostgreSqlTlsMode TlsMode) => TlsMode switch
    {
        PostgreSqlTlsMode.VerifyFull => SslMode.VerifyFull,
        PostgreSqlTlsMode.Require => SslMode.Require,
        PostgreSqlTlsMode.Disable => SslMode.Disable,
        _ => throw new ArgumentOutOfRangeException(nameof(TlsMode))
    };
}
