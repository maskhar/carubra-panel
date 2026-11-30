using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace PhoneBox.Agent;

/// <summary>Windows Credential Manager only. Neither the settings JSON nor the phone receives this password.</summary>
internal interface INineRouterSecrets
{
    bool Supported { get; }
    string? Read(int port);
    void Save(int port, string password);
    void Delete(int port);
    bool KnownGood(int port);
    void MarkGood(int port);
    void ClearGood(int port);
}

internal sealed class NineRouterSecrets(string configPath) : INineRouterSecrets
{
    private const int Generic = 1, LocalMachine = 2, NotFound = 1168;
    private readonly string _target = "PhoneBox.9Router." + Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(configPath).ToUpperInvariant())));
    public bool Supported => OperatingSystem.IsWindows();

    private string Target(int port, bool verified = false) => $"{_target}.{port}" + (verified ? ".verified" : "");

    public string? Read(int port) => ReadCredential(Target(port));
    public bool KnownGood(int port) => ReadCredential(Target(port, true)) == "1";
    public void MarkGood(int port) => WriteCredential(Target(port, true), "1");
    public void ClearGood(int port) => Remove(Target(port, true));
    public void Save(int port, string password)
    {
        if (string.IsNullOrEmpty(password) || Encoding.UTF8.GetByteCount(password) > 2048)
            throw new ArgumentException("Password must contain 1–2048 UTF-8 bytes.");
        // Do not reuse a previous password's verified state if this write changes the credential.
        ClearGood(port);
        WriteCredential(Target(port), password);
    }
    public void Delete(int port)
    {
        ClearGood(port);
        Remove(Target(port));
    }

    private static string? ReadCredential(string target)
    {
        if (!OperatingSystem.IsWindows()) return null;
        if (!CredReadW(target, Generic, 0, out var ptr))
        {
            if (Marshal.GetLastWin32Error() == NotFound) return null;
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not read 9Router credential.");
        }
        try
        {
            var cred = Marshal.PtrToStructure<Credential>(ptr);
            if (cred.CredentialBlobSize is 0 or > 2048) return null;
            var bytes = new byte[cred.CredentialBlobSize];
            try { Marshal.Copy(cred.CredentialBlob, bytes, 0, bytes.Length); return Encoding.UTF8.GetString(bytes); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        finally { CredFree(ptr); }
    }

    private static void WriteCredential(string target, string value)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windows Credential Manager is required.");
        var bytes = Encoding.UTF8.GetBytes(value);
        var blob = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, blob, bytes.Length);
            var credential = new Credential
            {
                Type = Generic, TargetName = target, CredentialBlobSize = (uint)bytes.Length,
                CredentialBlob = blob, Persist = LocalMachine, UserName = Environment.UserName,
            };
            if (!CredWriteW(ref credential, 0)) throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not save 9Router credential.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            Marshal.Copy(new byte[bytes.Length], 0, blob, bytes.Length);
            Marshal.FreeHGlobal(blob);
        }
    }

    private static void Remove(string target)
    {
        if (!OperatingSystem.IsWindows()) return;
        if (!CredDeleteW(target, Generic, 0) && Marshal.GetLastWin32Error() != NotFound)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not remove 9Router credential.");
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        public uint Flags, Type;
        [MarshalAs(UnmanagedType.LPWStr)] public string? TargetName;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Comment;
        public long LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist, AttributeCount;
        public IntPtr Attributes;
        [MarshalAs(UnmanagedType.LPWStr)] public string? TargetAlias;
        [MarshalAs(UnmanagedType.LPWStr)] public string? UserName;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredReadW(string target, int type, int flags, out IntPtr credential);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredWriteW(ref Credential credential, int flags);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredDeleteW(string target, int type, int flags);
    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr credential);
}
