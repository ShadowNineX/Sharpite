using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Sharpite;

// Rendezvous only. No stream is exposed before the eventual transport authenticates the held peer process/token.
[SupportedOSPlatform("windows")]
internal static partial class WindowsMachineBrokerPipe
{
    private const uint Duplex = 3;
    private const uint FirstPipeInstance = 0x00080000;
    private const uint Overlapped = 0x40000000;
    private const uint RejectRemoteClients = 8;
    private const uint MessageType = 4;
    private const uint ServerEnd = 1;
    private const uint OpenExisting = 3;
    private const uint SecurityQosPresent = 0x00100000;
    private const uint SecurityIdentification = 0x00010000;
    private const uint BufferSize = 4096;
    // SYNCHRONIZE, FILE_READ_ATTRIBUTES, FILE_WRITE_DATA, FILE_READ_DATA. GENERIC_WRITE would add CREATE_PIPE_INSTANCE.
    private const uint ClientAccess = 0x00100083;

    internal readonly record struct Peer(int ProcessId, uint SessionId);

    internal static Server CreateServer(Guid operation, WindowsMachineBrokerPeerIdentity expectedClient)
    {
        var expected = GetPeer(expectedClient);
        var descriptor = SecurityDescriptorFor(expectedClient);
        if (!ConvertSecurityDescriptor(descriptor, 1, out var native, out _))
            throw WindowsError("Could not build the private broker pipe security descriptor.");
        SafePipeHandle handle;
        int createError;
        try
        {
            var attributes = new SecurityAttributes { Length = (uint)Marshal.SizeOf<SecurityAttributes>(), Descriptor = native };
            // PIPE_TYPE_BYTE, PIPE_READMODE_BYTE and PIPE_WAIT are all zero. The server is never reopened.
            handle = CreateNamedPipe(Name(operation), Duplex | FirstPipeInstance | Overlapped, RejectRemoteClients, 1,
                BufferSize, BufferSize, 0, in attributes);
            createError = Marshal.GetLastPInvokeError();
        }
        finally { LocalFree(native); }
        try
        {
            if (handle.IsInvalid) throw new IOException("Could not create the one-instance local broker pipe.", new Win32Exception(createError));
            RequireServerBytePipe(handle);
            return new(new(PipeDirection.InOut, isAsync: true, isConnected: false, handle), expected);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    internal static Client Connect(Guid operation, WindowsMachineBrokerPeerIdentity expectedServer)
    {
        var expected = GetPeer(expectedServer);
        var handle = OpenPipe(Name(operation), ClientAccess, 0, 0, OpenExisting,
            Overlapped | SecurityQosPresent | SecurityIdentification, 0);
        try
        {
            if (handle.IsInvalid) throw WindowsError("Could not open the one-instance local broker pipe.");
            // The server already verifies mode and instance count. Client mode queries can require GENERIC_WRITE.
            if (!GetNamedPipeServerProcessId(handle, out var pid) || !GetNamedPipeServerSessionId(handle, out var session))
                throw WindowsError("Could not read the broker pipe server identity.");
            return new(handle, MatchPeer(expected, pid, session));
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    internal static string SecurityDescriptorFor(WindowsMachineBrokerPeerIdentity client)
    {
        // Only a token's exact logon SID gets client access. An owner's implicit WRITE_DAC must not let
        // the same non-elevated account reopen the pipe with instance-creation or ACL rights.
        if (client.Token.Type != WindowsMachineTokenType.Primary || client.Token.ImpersonationLevel is not null ||
            client.Token.LogonSid is not { } logon || !logon.IsWellKnown(WellKnownSidType.LogonIdsSid))
            throw new InvalidDataException("The broker pipe needs the exact logon SID from the approved client primary token.");
        return $"D:P(A;;RC;;;OW)(A;;0x{ClientAccess:x};;;{logon.Value})";
    }

    private static string Name(Guid operation) => operation != Guid.Empty
        ? $@"\\.\pipe\Sharpite.Update.{operation:N}"
        : throw new InvalidDataException("The broker pipe needs a unique operation identifier.");

    private static Peer GetPeer(WindowsMachineBrokerPeerIdentity identity) =>
        identity.ProcessId > 0 && identity.Token.SessionId != 0 && identity.Token.Type == WindowsMachineTokenType.Primary &&
            identity.Token.ImpersonationLevel is null
                ? new(identity.ProcessId, identity.Token.SessionId)
                : throw new InvalidDataException("The broker pipe needs an expected interactive primary process.");

    private static Peer MatchPeer(Peer expected, uint pid, uint session) =>
        pid == (uint)expected.ProcessId && session == expected.SessionId
            ? new((int)pid, session)
            : throw new InvalidDataException("The broker pipe peer does not match the expected process and session.");

    private static void RequireServerBytePipe(SafePipeHandle pipe)
    {
        if (!GetNamedPipeInfo(pipe, out var flags, out _, out _, out var instances))
            throw WindowsError("Could not read the broker pipe properties.");
        if (instances != 1 || (flags & (MessageType | ServerEnd)) != ServerEnd)
            throw new InvalidDataException("Expected a single-instance, byte-mode broker pipe.");
    }

    private static IOException WindowsError(string message) => new(message, new Win32Exception(Marshal.GetLastPInvokeError()));

    internal sealed class Server(NamedPipeServerStream pipe, Peer expected) : IDisposable
    {
        private int started;

        internal async Task<Peer> WaitForPeerAsync(CancellationToken token)
        {
            if (Interlocked.Exchange(ref started, 1) != 0) throw new InvalidOperationException("The broker pipe serves one peer.");
            try
            {
                await pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                var handle = pipe.SafePipeHandle;
                if (!GetNamedPipeClientProcessId(handle, out var pid) || !GetNamedPipeClientSessionId(handle, out var session))
                    throw WindowsError("Could not read the broker pipe client identity.");
                return MatchPeer(expected, pid, session);
            }
            catch
            {
                pipe.Dispose();
                throw;
            }
        }

        public void Dispose() => pipe.Dispose();
    }

    internal sealed class Client(SafePipeHandle pipe, Peer server) : IDisposable
    {
        internal Peer Server { get; } = server;

        public void Dispose() => pipe.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        internal uint Length;
        internal nint Descriptor;
        internal int InheritHandle;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("advapi32.dll", EntryPoint = "ConvertStringSecurityDescriptorToSecurityDescriptorW", StringMarshalling = StringMarshalling.Utf16,
        SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ConvertSecurityDescriptor(string descriptor, uint revision, out nint native, out uint size);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32.dll", EntryPoint = "CreateNamedPipeW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial SafePipeHandle CreateNamedPipe(string path, uint access, uint mode, uint instances, uint outputBuffer,
        uint inputBuffer, uint defaultTimeout, in SecurityAttributes security);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial SafePipeHandle OpenPipe(string path, uint access, uint share, nint security, uint creationMode, uint flags, nint template);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeInfo(SafePipeHandle pipe, out uint flags, out uint outputBuffer, out uint inputBuffer, out uint instances);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint processId);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeClientSessionId(SafePipeHandle pipe, out uint sessionId);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeServerSessionId(SafePipeHandle pipe, out uint sessionId);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32.dll")]
    private static partial nint LocalFree(nint allocation);
}
