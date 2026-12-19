using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Kmila.Hardware.Secrets;

/// <summary>
/// The Windows Credential Manager (generic credentials «kmila-board:ACCOUNT»), by P/Invoke. Written to the documented
/// API but not yet run on Windows (D-HW20: no Windows machine for now); docs/PLATAFORMAS.md says so.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsCredentials : ISecretStore
{
    private const uint Generic = 1;          // CRED_TYPE_GENERIC
    private const uint PersistLocalMachine = 2;
    private const int ErrorNotFound = 1168;  // ERROR_NOT_FOUND

    public string Name => "the Windows Credential Manager";

    public byte[]? Read(string account)
    {
        if (!CredRead(Target(account), Generic, 0, out var pointer))
        {
            int error = Marshal.GetLastWin32Error();
            if (error == ErrorNotFound)
                return null;
            throw Fail($"read the key of {account}", error);
        }
        try
        {
            var credential = Marshal.PtrToStructure<Credential>(pointer);
            var blob = new byte[credential.CredentialBlobSize];
            Marshal.Copy(credential.CredentialBlob, blob, 0, blob.Length);
            return SecretStores.Decode(System.Text.Encoding.ASCII.GetString(blob), account, Name);
        }
        finally
        {
            CredFree(pointer);
        }
    }

    public void Write(string account, byte[] key)
    {
        var blob = System.Text.Encoding.ASCII.GetBytes(SecretStores.Encode(key));
        var handle = GCHandle.Alloc(blob, GCHandleType.Pinned);
        try
        {
            var credential = new Credential
            {
                Type = Generic,
                TargetName = Target(account),
                CredentialBlobSize = (uint)blob.Length,
                CredentialBlob = handle.AddrOfPinnedObject(),
                Persist = PersistLocalMachine,
                UserName = account,
            };
            if (!CredWrite(ref credential, 0))
                throw Fail($"keep the key of {account}", Marshal.GetLastWin32Error());
        }
        finally
        {
            handle.Free();
        }
    }

    public bool Delete(string account)
    {
        if (CredDelete(Target(account), Generic, 0))
            return true;
        int error = Marshal.GetLastWin32Error();
        return error == ErrorNotFound ? false : throw Fail($"forget the key of {account}", error);
    }

    private static string Target(string account) => $"{SecretStores.Service}:{account}";

    private SecretStoreException Fail(string what, int error) =>
        new($"{Name}: could not {what} ({new Win32Exception(error).Message}, error {error}).");

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        public uint Flags;
        public uint Type;
        public string TargetName;
        public string? Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias;
        public string? UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredRead(string target, uint type, uint flags, out IntPtr credential);

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredWrite(ref Credential credential, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredDelete(string target, uint type, uint flags);

    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr buffer);
}
