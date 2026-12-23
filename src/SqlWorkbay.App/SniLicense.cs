using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace SqlWorkbay.App;

internal sealed class SniLicense
{
    private readonly string AcceptancePath;

    private SniLicense(string Terms, string AcceptancePath)
    {
        this.Terms = Terms;
        this.AcceptancePath = AcceptancePath;
    }

    internal string Terms { get; }
    internal bool IsAccepted => File.Exists(AcceptancePath);

    internal static SniLicense Load(string AppDirectory, string UserDirectory)
    {
        string Terms = File.ReadAllText(Path.Combine(AppDirectory, "licenses", "Microsoft.Data.SqlClient.SNI.runtime.txt"));
        if (string.IsNullOrWhiteSpace(Terms))
        {
            throw new IOException("The bundled Microsoft SQL Client SNI license is empty.");
        }

        string TermsHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Terms)));
        return new SniLicense(Terms, Path.Combine(UserDirectory, "SniLicenseAcceptance", $"{TermsHash}.accepted"));
    }

    internal void Accept()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(AcceptancePath)!);
        // The marker is empty, so concurrent launches can record the same acceptance without a partial write.
        using var Marker = File.Open(AcceptancePath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite);
    }
}
