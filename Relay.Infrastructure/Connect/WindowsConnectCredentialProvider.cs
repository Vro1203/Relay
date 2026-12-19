using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Relay.Core.Interfaces;
using Relay.Core.Models;

namespace Relay.Infrastructure.Connect;

public sealed class WindowsConnectCredentialProvider : IConnectCredentialProvider
{
    private const int CredentialNotFound = 1168;
    private const uint GenericCredential = 1;
    private const int MaximumCredentialBytes = 16 * 1024;

    public ValueTask<IConnectCredentialLease?> AcquireAsync(
        ConnectPlatform platform,
        ConnectCredentialKind kind = ConnectCredentialKind.ApiKey,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows())
            return ValueTask.FromResult<IConnectCredentialLease?>(null);

        var target = TargetName(platform, kind);
        if (target is null)
            return ValueTask.FromResult<IConnectCredentialLease?>(null);
        if (!CredRead(target, GenericCredential, 0, out var credentialPointer))
        {
            var error = Marshal.GetLastWin32Error();
            if (error == CredentialNotFound)
                return ValueTask.FromResult<IConnectCredentialLease?>(null);
            throw new Win32Exception(error, "Nie można odczytać poświadczenia CONNECT z Windows Credential Manager.");
        }

        try
        {
            var credential = Marshal.PtrToStructure<NativeCredential>(credentialPointer);
            if (credential.CredentialBlob == IntPtr.Zero
                || credential.CredentialBlobSize == 0
                || credential.CredentialBlobSize > MaximumCredentialBytes
                || credential.CredentialBlobSize % sizeof(char) != 0)
            {
                throw new InvalidDataException("Poświadczenie CONNECT ma nieprawidłowy format lub rozmiar.");
            }

            var bytes = new byte[credential.CredentialBlobSize];
            try
            {
                Marshal.Copy(credential.CredentialBlob, bytes, 0, bytes.Length);
                var secret = Encoding.Unicode.GetChars(bytes);
                return ValueTask.FromResult<IConnectCredentialLease?>(
                    new WindowsCredentialLease(kind, secret));
            }
            finally
            {
                Array.Clear(bytes);
            }
        }
        finally
        {
            CredFree(credentialPointer);
        }
    }

    private static string? TargetName(ConnectPlatform platform, ConnectCredentialKind kind) =>
        (platform, kind) switch
        {
            (ConnectPlatform.NexusMods, ConnectCredentialKind.ApiKey) => "Relay.Connect.NexusMods",
            (ConnectPlatform.ModIo, ConnectCredentialKind.ApiKey) => "Relay.Connect.ModIo.ApiKey",
            (ConnectPlatform.ModIo, ConnectCredentialKind.BearerToken) => "Relay.Connect.ModIo.BearerToken",
            _ => null
        };

    private sealed class WindowsCredentialLease(
        ConnectCredentialKind kind,
        char[] secret) : IConnectCredentialLease
    {
        private char[]? _secret = secret;

        public ConnectCredentialKind Kind { get; } = kind;

        public ReadOnlyMemory<char> Secret =>
            _secret is { } value
                ? value
                : throw new ObjectDisposedException(nameof(WindowsCredentialLease));

        public void Dispose()
        {
            if (_secret is not { } value)
                return;
            Array.Clear(value);
            _secret = null;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeCredential
    {
        public uint Flags;
        public uint Type;
        public IntPtr TargetName;
        public IntPtr Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public IntPtr TargetAlias;
        public IntPtr UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredRead(
        string target,
        uint type,
        uint flags,
        out IntPtr credential);

    [DllImport("advapi32.dll", EntryPoint = "CredFree", SetLastError = false)]
    private static extern void CredFree(IntPtr credential);
}
