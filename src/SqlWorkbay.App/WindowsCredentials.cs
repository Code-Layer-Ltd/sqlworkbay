using System.ComponentModel;
using System.Runtime.InteropServices;

namespace SqlWorkbay.App;

internal static class WindowsCredentials
{
    internal const int MaxSecretLength = 2560 / sizeof(char);
    private const int Generic = 1;
    private const int LocalMachine = 2;
    private const int NotFound = 1168;

    internal static string? Read(Guid id) => Read(Target(id)) ?? Read(PreviousTarget(id));

    private static string? Read(string target)
    {
        if (!CredRead(target, Generic, 0, out nint pointer))
        {
            return null;
        }
        try
        {
            var credential = Marshal.PtrToStructure<Credential>(pointer);
            return credential.Size == 0 ? "" : Marshal.PtrToStringUni(credential.Blob, credential.Size / sizeof(char));
        }
        finally
        {
            CredFree(pointer);
        }
    }

    internal static void Save(Guid id, string user, string? password)
    {
        if (password is null)
        {
            Delete(PreviousTarget(id));
            Delete(Target(id));
            return;
        }
        nint buffer = Marshal.StringToHGlobalUni(password);
        try
        {
            var credential = new Credential
            {
                Type = Generic,
                Target = Target(id),
                UserName = user,
                Blob = buffer,
                Size = checked(password.Length * sizeof(char)),
                Persist = LocalMachine
            };
            if (!CredWrite(ref credential, 0))
            {
                throw new Win32Exception();
            }
        }
        finally
        {
            Marshal.ZeroFreeGlobalAllocUnicode(buffer);
        }
    }

    private static void Delete(string target)
    {
        if (!CredDelete(target, Generic, 0) && Marshal.GetLastWin32Error() != NotFound)
        {
            throw new Win32Exception();
        }
    }

    private static string Target(Guid id) => $"{UserDataDirectory.FolderName}/{id:N}";

    private static string PreviousTarget(Guid id) => $"{UserDataDirectory.PreviousFolderName}/{id:N}";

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
    private static extern bool CredRead(string target, int type, int flags, out nint credential);

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredWrite(ref Credential credential, int flags);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredDelete(string target, int type, int flags);

    [DllImport("advapi32.dll")]
    private static extern void CredFree(nint credential);
}
