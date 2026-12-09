using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SqlWorkbay.App;

internal static class WindowsCredentials
{
    internal const int MaxSecretLength = 2560 / sizeof(char);
    private const int Generic = 1;
    private const int LocalMachine = 2;
    private const int NotFound = 1168;

    internal static string? Read(Guid Id) => Read(Target(Id)) ?? Read(PreviousTarget(Id));

    internal static string? Read(ConnectionPreferences Preferences, bool AllowLegacy = true) =>
        Preferences is { RememberPassword: true, ProfileId: { } Id }
            ? Read(ScopedTarget(Id, Preferences)) ?? (!Preferences.ScopedCredential && AllowLegacy ? Read(Id) : null)
            : null;

    internal static bool SameTarget(ConnectionPreferences First, ConnectionPreferences Second) =>
        Identity(First) == Identity(Second);

    internal static void SaveScoped(ConnectionPreferences Preferences, string Secret)
    {
        Guid Id = Preferences.ProfileId ?? throw new InvalidOperationException("The saved connection needs a profile.");
        Save(ScopedTarget(Id, Preferences), Preferences.User, Secret);
    }

    internal static void RemoveScoped(ConnectionPreferences Preferences)
    {
        if (Preferences.ProfileId is { } Id)
        {
            Delete(ScopedTarget(Id, Preferences));
        }
    }

    private static CredentialIdentity Identity(ConnectionPreferences Preferences) => new(Preferences.Engine,
        (Preferences.Host ?? "").Trim().ToUpperInvariant(), Preferences.Port, Preferences.User ?? "", Preferences.IntegratedSecurity,
        Preferences.DriverConnectionId, Preferences.TlsMode, Preferences.DisableTls, Preferences.CaCertificateFile ?? "",
        Preferences.CertificateHostName, Preferences.RdsData,
        Preferences.RdsData is null ? null : Preferences.Database);

    internal static string TargetFingerprint(ConnectionPreferences Preferences) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(Identity(Preferences))));

    private static string ScopedTarget(Guid Id, ConnectionPreferences Preferences) =>
        $"{Target(Id)}/{TargetFingerprint(Preferences)}";

    private sealed record CredentialIdentity(SqlWorkbay.Core.DatabaseEngine Engine, string Host, ushort Port, string User,
        bool Integrated, Guid? DriverId, ConnectionTlsMode Tls, bool DisableTls, string Ca, string? CertificateHost,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RdsDataSettings? RdsData,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RdsDatabase);

    private static string? Read(string Target)
    {
        if (!CredRead(Target, Generic, 0, out nint Pointer))
        {
            return null;
        }
        try
        {
            var CredentialValue = Marshal.PtrToStructure<Credential>(Pointer);
            return CredentialValue.Size == 0 ? "" : Marshal.PtrToStringUni(CredentialValue.Blob, CredentialValue.Size / sizeof(char));
        }
        finally
        {
            CredFree(Pointer);
        }
    }

    internal static void Save(Guid Id, string User, string? Password)
    {
        if (Password is null)
        {
            Delete(PreviousTarget(Id));
            Delete(Target(Id));
            return;
        }
        Save(Target(Id), User, Password);
    }

    private static void Save(string CredentialTarget, string User, string Password)
    {
        nint Buffer = Marshal.StringToHGlobalUni(Password);
        try
        {
            var CredentialValue = new Credential
            {
                Type = Generic,
                Target = CredentialTarget,
                UserName = User,
                Blob = Buffer,
                Size = checked(Password.Length * sizeof(char)),
                Persist = LocalMachine
            };
            if (!CredWrite(ref CredentialValue, 0))
            {
                throw new Win32Exception();
            }
        }
        finally
        {
            Marshal.ZeroFreeGlobalAllocUnicode(Buffer);
        }
    }

    private static void Delete(string Target)
    {
        if (!CredDelete(Target, Generic, 0) && Marshal.GetLastWin32Error() != NotFound)
        {
            throw new Win32Exception();
        }
    }

    private static string Target(Guid Id) => $"{UserDataDirectory.FolderName}/{Id:N}";

    private static string PreviousTarget(Guid Id) => $"{UserDataDirectory.PreviousFolderName}/{Id:N}";

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        internal int Flags, Type;
        internal string? Target, Comment;
        internal long LastWritten;
        internal int Size;
        internal nint Blob;
        internal int Persist, AttributeCount;
        internal nint Attributes;
        internal string? Alias, UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredRead(string Target, int Type, int Flags, out nint Credential);

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredWrite(ref Credential CredentialArgument, int Flags);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredDelete(string Target, int Type, int Flags);

    [DllImport("advapi32.dll")]
    private static extern void CredFree(nint Credential);
}
