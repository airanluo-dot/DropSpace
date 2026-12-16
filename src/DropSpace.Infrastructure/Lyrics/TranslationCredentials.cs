using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using DropSpace.Core.Lyrics;

namespace DropSpace.Infrastructure.Lyrics;

// Generic credentials are scoped to the current Windows user's local machine.
// No DropSpace file (including the encrypted profile) contains the secret.
// The account field binds the profile to its exact protocol, authority and path.
internal static class TranslationCredentials
{
    private const int Generic = 1;
    private const int LocalMachine = 2;
    private const int NotFound = 1168;
    internal const int MaximumBytes = 2560;

    private static string Target(Guid id) => $"DropSpace/Translation/{id:N}";

    private static string Scope(TranslationConnection profile)
    {
        var scope = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{profile.Source}\n{profile.Preset}\n{profile.BaseUrl}")));
        return scope;
    }

    internal static string Read(TranslationConnection profile)
    {
        if (!OperatingSystem.IsWindows()) throw Storage();
        if (!CredReadW(Target(profile.Id), Generic, 0, out var entry))
        {
            if (Marshal.GetLastWin32Error() == NotFound) return string.Empty;
            throw Storage();
        }
        try
        {
            var value = Marshal.PtrToStructure<Credential>(entry);
            if (value.Type != Generic || value.Size is <= 0 or > MaximumBytes || value.Blob == 0 ||
                Marshal.PtrToStringUni(value.UserName) != Scope(profile)) throw Storage();
            var bytes = new byte[value.Size];
            try
            {
                Marshal.Copy(value.Blob, bytes, 0, bytes.Length);
                return Encoding.UTF8.GetString(bytes);
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        finally { CredFree(entry); }
    }

    internal static void Save(TranslationAccess access)
    {
        if (!OperatingSystem.IsWindows()) throw Storage();
        var bytes = Encoding.UTF8.GetBytes(access.RevealKey(access.Connection));
        var value = new Credential { Type = Generic, Persist = LocalMachine, Size = bytes.Length };
        try
        {
            if (bytes.Length is <= 0 or > MaximumBytes) throw Storage();
            value.TargetName = Marshal.StringToCoTaskMemUni(Target(access.Connection.Id));
            value.UserName = Marshal.StringToCoTaskMemUni(Scope(access.Connection));
            var pin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
            try
            {
                value.Blob = pin.AddrOfPinnedObject();
                if (!CredWriteW(ref value, 0)) throw Storage();
            }
            finally { pin.Free(); }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            Marshal.FreeCoTaskMem(value.TargetName);
            Marshal.FreeCoTaskMem(value.UserName);
        }
    }

    internal static void Delete(Guid profile)
    {
        if (!OperatingSystem.IsWindows() ||
            !CredDeleteW(Target(profile), Generic, 0) && Marshal.GetLastWin32Error() != NotFound)
            throw Storage();
    }

    private static TranslationServiceException Storage() => new(TranslationFailure.Storage);

    [StructLayout(LayoutKind.Sequential)]
    private struct Credential
    {
        public int Flags, Type;
        public nint TargetName, Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public int Size;
        public nint Blob;
        public int Persist, AttributeCount;
        public nint Attributes, TargetAlias, UserName;
    }

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredReadW(string name, int type, int flags, out nint credential);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredWriteW(ref Credential credential, int flags);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredDeleteW(string name, int type, int flags);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern void CredFree(nint buffer);
}
