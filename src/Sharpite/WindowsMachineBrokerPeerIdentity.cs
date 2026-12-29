using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Sharpite;

[SupportedOSPlatform("windows")]
internal sealed partial record WindowsMachineBrokerPeerIdentity(int ProcessId, long CreatedFileTime, string ImagePath,
    WindowsMachineMsiUpdate.FileIdentity ImageFile, WindowsMachineBrokerTokenIdentity Token)
{
    private const uint TokenQuery = 8;
    private const int TokenUser = 1;
    private const int TokenStatistics = 10;
    private const int TokenSessionId = 12;
    private const int TokenElevationType = 18;
    private const int TokenElevation = 20;
    private const int TokenIntegrityLevel = 25;
    private const int TokenUiAccess = 26;
    private const int TokenLogonSid = 28;
    private const int TokenIsAppContainer = 29;
    private const int InsufficientBuffer = 122;
    private const int NotFound = 1168;
    private const int MaximumTokenBuffer = 65536;
    private const uint WaitTimeout = 258;
    private const uint MediumIntegrity = 0x2000;
    private const uint HighIntegrity = 0x3000;

    internal static WindowsMachineBrokerPeerIdentity ReadCurrentProcess()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10)) throw new PlatformNotSupportedException();
        using var process = new SafeProcessHandle((nint)(-1), ownsHandle: false);
        return ReadRetainedProcess(process);
    }

    // The caller owns the live PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE handle and any expected image lease.
    // A pseudo-handle for this process is valid. The primary token's ACL must separately allow TOKEN_QUERY.
    internal static WindowsMachineBrokerPeerIdentity ReadRetainedProcess(SafeProcessHandle process)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10)) throw new PlatformNotSupportedException();
        if (!IsRetainedProcessAlive(process)) throw InvalidIdentity();
        var pid = GetProcessId(process);
        if (pid is 0 or > int.MaxValue || !GetProcessTimes(process, out var created, out _, out _, out _) || created <= 0)
            throw InvalidIdentity();
        // The current image path is a snapshot. A transport must separately hold the expected protected image lease.
        using var file = File.OpenHandle(ReadProcessImage(process), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (!OpenProcessToken(process, TokenQuery, out var token))
        {
            token?.Dispose();
            throw InvalidIdentity();
        }
        using (token)
        {
            var snapshot = new WindowsMachineBrokerPeerIdentity((int)pid, created,
                WindowsProtectedBrokerLease.ReadFinalPath(file), WindowsMachineMsiUpdate.FileIdentity.Read(file), ReadToken(token));
            if (!IsRetainedProcessAlive(process)) throw InvalidIdentity();
            return snapshot;
        }
    }

    internal static bool IsRetainedProcessAlive(SafeProcessHandle process) =>
        !process.IsClosed && WaitForSingleObject(process, 0) == WaitTimeout;

    private static unsafe string ReadProcessImage(SafeProcessHandle process) // sonda-ignore: cs/unsafe-code -- Win32 writes synchronously to a pinned, bounded path buffer.
    {
        Span<char> path = stackalloc char[512];
        while (true)
        {
            var length = (uint)path.Length;
            bool read;
            fixed (char* output = path)
                read = QueryFullProcessImageName(process, 0, output, ref length);
            if (read)
            {
                if (length == 0 || length >= path.Length) throw InvalidIdentity();
                return new string(path[..(int)length]);
            }
            var capacity = NextProcessImageCapacity(path.Length, Marshal.GetLastPInvokeError());
            if (capacity == 0) throw InvalidIdentity();
            path = new char[capacity];
        }
    }

    internal static int NextProcessImageCapacity(int capacity, int status) =>
        status == InsufficientBuffer && capacity is > 0 and < WindowsProtectedBrokerLease.MaximumWin32PathBuffer
            ? Math.Min(capacity * 2, WindowsProtectedBrokerLease.MaximumWin32PathBuffer)
            : 0;

    // Hold the protected image and ancestor leases before launch through peer authentication. Bind the lease's
    // ResolvedPath and ImageFile to a snapshot from the retained live process and the kernel endpoint PID and session.
    internal static void RequireEndpoint(WindowsMachineBrokerPeerIdentity expected, WindowsMachineBrokerPeerIdentity actual,
        int endpointPid, uint endpointSession)
    {
        if (endpointPid <= 0 || endpointSession == 0 || expected.ProcessId != endpointPid || actual.ProcessId != endpointPid ||
            expected.CreatedFileTime <= 0 || expected.CreatedFileTime != actual.CreatedFileTime ||
            expected.Token.SessionId != endpointSession || actual.Token.SessionId != endpointSession ||
            !WindowsProtectedBrokerLease.IsCanonicalVolumePath(expected.ImagePath) ||
            !string.Equals(expected.ImagePath, actual.ImagePath, StringComparison.OrdinalIgnoreCase) ||
            expected.ImageFile == default || expected.ImageFile != actual.ImageFile || !IsPrimary(expected.Token) ||
            expected.Token.TokenId == 0 || expected.Token != actual.Token)
            throw InvalidIdentity();
    }

    // Read each reciprocal link from TokenLinkedToken on the other endpoint's verified primary token.
    // Identification links establish logon identity only. They are never endpoints or impersonation credentials.
    internal static void RequireConsentPair(WindowsMachineBrokerPeerIdentity application, WindowsMachineBrokerPeerIdentity broker,
        WindowsMachineBrokerLinkedLogon linkedApplication, WindowsMachineBrokerLinkedLogon linkedBroker)
    {
        var app = application.Token;
        var elevated = broker.Token;
        if (application.ProcessId <= 0 || broker.ProcessId <= 0 || application.ProcessId == broker.ProcessId ||
            !app.User.Equals(elevated.User) || app.User.IsWellKnown(WellKnownSidType.LocalSystemSid) ||
            app.SessionId == 0 || app.SessionId != elevated.SessionId ||
            !IsExpectedToken(app, elevated: false) || !IsExpectedToken(elevated, elevated: true) ||
            !IsLinkedLogon(linkedApplication) || !IsLinkedLogon(linkedBroker) ||
            !SameLogon(app, linkedApplication) || !SameLogon(elevated, linkedBroker))
            throw InvalidIdentity();
    }

    private static bool IsExpectedToken(WindowsMachineBrokerTokenIdentity token, bool elevated) =>
        IsPrimary(token) && !token.IsAppContainer && !token.UiAccess && token.IsElevated == elevated &&
        token.Elevation == (elevated ? WindowsMachineTokenElevation.Full : WindowsMachineTokenElevation.Limited) &&
        token.Integrity == (elevated ? HighIntegrity : MediumIntegrity) && token.LogonSid is not null &&
        token.AuthenticationId != 0;

    private static bool IsPrimary(WindowsMachineBrokerTokenIdentity token) =>
        token.Type == WindowsMachineTokenType.Primary && token.ImpersonationLevel is null;

    private static bool IsLinkedLogon(WindowsMachineBrokerLinkedLogon linked) => linked switch
    {
        { Type: WindowsMachineTokenType.Primary, ImpersonationLevel: null } => true,
        { Type: WindowsMachineTokenType.Impersonation, ImpersonationLevel: WindowsMachineImpersonationLevel.Identification } => true,
        _ => false
    };

    // A duplicated or linked token can have another TokenId while representing the same logon.
    private static bool SameLogon(WindowsMachineBrokerTokenIdentity expected, WindowsMachineBrokerLinkedLogon linked) =>
        expected.User.Equals(linked.User) && Equals(expected.LogonSid, linked.LogonSid) &&
        expected.SessionId == linked.SessionId && expected.AuthenticationId == linked.AuthenticationId;

    private static WindowsMachineBrokerTokenIdentity ReadToken(SafeAccessTokenHandle token)
    {
        var statistics = ReadStatistics(token);
        if (statistics.TokenType != (int)WindowsMachineTokenType.Primary) throw InvalidIdentity();
        var user = ReadSid(token, TokenUser, logonGroup: false) ?? throw InvalidIdentity();
        var logon = ReadSid(token, TokenLogonSid, logonGroup: true);
        var integrity = ReadSid(token, TokenIntegrityLevel, logonGroup: false) ?? throw InvalidIdentity();
        var binary = new byte[integrity.BinaryLength];
        integrity.GetBinaryForm(binary, 0);
        ReadOnlySpan<byte> integrityAuthority = [0, 0, 0, 0, 0, 16];
        if (binary.Length != 12 || !binary.AsSpan(2, 6).SequenceEqual(integrityAuthority)) throw InvalidIdentity();
        var identity = new WindowsMachineBrokerTokenIdentity(user, logon, ReadDword(token, TokenSessionId), statistics.AuthenticationId, statistics.TokenId,
            statistics.ModifiedId, (WindowsMachineTokenElevation)ReadDword(token, TokenElevationType),
            ReadDword(token, TokenElevation) != 0, BinaryPrimitives.ReadUInt32LittleEndian(binary.AsSpan(8)),
            WindowsMachineTokenType.Primary, null, ReadDword(token, TokenIsAppContainer) != 0, ReadDword(token, TokenUiAccess) != 0);
        var latest = ReadStatistics(token);
        if (latest.TokenId != statistics.TokenId || latest.ModifiedId != statistics.ModifiedId) throw InvalidIdentity();
        return identity;
    }

    private static NativeTokenStatistics ReadStatistics(SafeAccessTokenHandle token)
    {
        var size = (uint)Marshal.SizeOf<NativeTokenStatistics>();
        if (!GetTokenStatistics(token, TokenStatistics, out var statistics, size, out var filled) || filled != size)
            throw InvalidIdentity();
        return statistics;
    }

    private static uint ReadDword(SafeAccessTokenHandle token, int information)
    {
        if (!GetTokenDword(token, information, out var value, sizeof(uint), out var length) || length != sizeof(uint))
            throw InvalidIdentity();
        return value;
    }

    private static SecurityIdentifier? ReadSid(SafeAccessTokenHandle token, int information, bool logonGroup)
    {
        if (GetTokenBuffer(token, information, 0, 0, out var required)) throw InvalidIdentity();
        var status = Marshal.GetLastPInvokeError();
        if (logonGroup && status == NotFound) return null;
        var pointerOffset = logonGroup ? IntPtr.Size : 0;
        var minimum = logonGroup ? sizeof(uint) : IntPtr.Size;
        if (status != InsufficientBuffer || required < minimum || required > MaximumTokenBuffer)
            throw InvalidIdentity();
        var buffer = Marshal.AllocHGlobal((int)required);
        try
        {
            if (!GetTokenBuffer(token, information, buffer, required, out var size) ||
                size < minimum || size > required)
                throw InvalidIdentity();
            if (logonGroup)
            {
                var groupCount = Marshal.ReadInt32(buffer);
                if (groupCount == 0) return null;
                if (groupCount != 1) throw InvalidIdentity();
            }
            if (size < pointerOffset + IntPtr.Size) throw InvalidIdentity();

            var sid = Marshal.ReadIntPtr(buffer, pointerOffset);
            var address = (nuint)sid;
            var start = (nuint)buffer;
            if (address < start || address - start > size || size - (address - start) < 8) throw InvalidIdentity();
            const int sidHeaderSize = 8;
            const int subAuthoritySize = 4;
            var length = sidHeaderSize + subAuthoritySize * Marshal.ReadByte(sid, 1);
            if ((nuint)length > size - (address - start)) throw InvalidIdentity();
            var bytes = new byte[length];
            Marshal.Copy(sid, bytes, 0, length);
            return new SecurityIdentifier(bytes, 0);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static InvalidDataException InvalidIdentity() => new("Could not bind the Windows machine broker peer identity.");

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeTokenStatistics
    {
        internal ulong TokenId;
        internal ulong AuthenticationId;
        internal long ExpirationTime;
        internal int TokenType;
        internal int ImpersonationLevel;
        internal uint DynamicCharged;
        internal uint DynamicAvailable;
        internal uint GroupCount;
        internal uint PrivilegeCount;
        internal ulong ModifiedId;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32.dll")]
    private static partial uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32.dll")]
    private static partial uint GetProcessId(SafeProcessHandle process);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit, out long kernel, out long user);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, char* path, ref uint capacity); // sonda-ignore: cs/unsafe-code -- The native path API requires an output pointer and character capacity.

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("advapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("advapi32.dll", EntryPoint = "GetTokenInformation")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetTokenStatistics(SafeAccessTokenHandle token, int information, out NativeTokenStatistics data,
        uint capacity, out uint size);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("advapi32.dll", EntryPoint = "GetTokenInformation")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetTokenDword(SafeAccessTokenHandle token, int information, out uint value, uint capacity, out uint size);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("advapi32.dll", EntryPoint = "GetTokenInformation", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetTokenBuffer(SafeAccessTokenHandle token, int information, nint buffer, uint capacity, out uint size);
}

internal enum WindowsMachineTokenElevation : uint { Default = 1, Full = 2, Limited = 3 }
internal enum WindowsMachineTokenType { Primary = 1, Impersonation = 2 }
internal enum WindowsMachineImpersonationLevel { Anonymous, Identification, Impersonation, Delegation }

[SupportedOSPlatform("windows")]
internal sealed record WindowsMachineBrokerTokenIdentity(SecurityIdentifier User, SecurityIdentifier? LogonSid,
    uint SessionId, ulong AuthenticationId, ulong TokenId, ulong ModifiedId, WindowsMachineTokenElevation Elevation,
    bool IsElevated, uint Integrity, WindowsMachineTokenType Type, WindowsMachineImpersonationLevel? ImpersonationLevel,
    bool IsAppContainer, bool UiAccess);

[SupportedOSPlatform("windows")]
internal sealed record WindowsMachineBrokerLinkedLogon(SecurityIdentifier User, SecurityIdentifier? LogonSid,
    uint SessionId, ulong AuthenticationId, WindowsMachineTokenType Type, WindowsMachineImpersonationLevel? ImpersonationLevel);
