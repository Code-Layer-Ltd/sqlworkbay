namespace SqlWorkbay.SqlServer;

public sealed record SqlServerConnectionOptions(string Host, ushort? Port, string User, string Password)
{
    public string Database { get; init; } = "";
    public bool IntegratedSecurity { get; init; }
    public bool TrustServerCertificate { get; init; }
    public string CertificateHostName { get; init; } = "";
}
