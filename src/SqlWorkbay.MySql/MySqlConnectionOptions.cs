namespace SqlWorkbay.MySql;

public sealed class MySqlConnectionOptions(string host, ushort port, string user, string password)
{
    public string Host { get; } = host;
    public ushort Port { get; } = port;
    public string User { get; } = user;
    public string Password { get; } = password;
    public string Database { get; init; } = "";
    public string CaCertificateFile { get; init; } = "";
    public MySqlTlsMode TlsMode { get; init; } = MySqlTlsMode.VerifyIdentity;
}

public enum MySqlTlsMode
{
    VerifyIdentity,
    RequireEncryption
}
