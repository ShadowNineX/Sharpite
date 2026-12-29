using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace Sharpite;

// The launcher and broker each read protected machine policy from their own installed identities.
// The broker accepts request bytes after loading policy. Its caller verifies and leases the installed binary before launch.
[SupportedOSPlatform("windows")]
internal sealed partial class WindowsMachineUpdatePolicy
{
    internal const string BrokerExecutable = "sharpite-update-broker.exe";
    private const int MaximumPolicyBytes = 16 * 1024;
    private const int RegistryRead = 0x20019;
    private const int OpenRegistryLink = 8;
    // GENERIC_ALL, GENERIC_WRITE, DELETE, WRITE_DAC, WRITE_OWNER, KEY_SET_VALUE, KEY_CREATE_SUB_KEY, KEY_CREATE_LINK.
    private const int RegistryWriteRights = 0x500d0026;
    private const int FileNotFound = 2;
    private const int InsufficientBuffer = 122;
    private readonly byte[] publisherKey;
    private readonly byte[]? brokerSha256;
    private readonly UpdateVersion installedVersion;

    private WindowsMachineUpdatePolicy(WindowsMachinePolicyRegistration registration, string directory,
        string target, WindowsInstallerKind kind, UpdateVersion version)
    {
        AppId = registration.AppId;
        AppExecutable = Path.Combine(directory, registration.AppExecutable);
        PackageFamily = registration.PackageFamily;
        PackageKind = kind;
        Target = target;
        publisherKey = registration.PublisherKey;
        brokerSha256 = registration.BrokerSha256;
        installedVersion = version;
    }

    internal string AppId { get; }
    internal string AppExecutable { get; }
    internal string PackageFamily { get; }
    internal WindowsInstallerKind PackageKind { get; }
    internal string Target { get; }

    internal static WindowsMachineUpdatePolicy LoadForCurrentBroker()
    {
        var architecture = RuntimeInformation.ProcessArchitecture;
        var directory = GetInstallDirectory(Environment.ProcessPath, GetProgramFiles(architecture));
        return ReadProtectedRegistration(directory, architecture);
    }

    internal static WindowsProtectedBrokerLease PrepareForCurrentApplication()
    {
        var architecture = RuntimeInformation.ProcessArchitecture;
        var executable = Environment.ProcessPath ?? throw InvalidPolicy();
        var directory = GetApplicationDirectory(executable, GetProgramFiles(architecture));
        var policy = ReadProtectedRegistration(directory, architecture);
        return WindowsProtectedBrokerLease.OpenForInstalledBroker(policy.AppId, policy.RequireBrokerPin(executable));
    }

    internal ReadOnlySpan<byte> RequireBrokerPin(string applicationPath)
    {
        if (!string.Equals(AppExecutable, applicationPath, StringComparison.OrdinalIgnoreCase) ||
            brokerSha256 is not { Length: 32 })
            throw InvalidPolicy();
        return brokerSha256;
    }

    private static string GetProgramFiles(Architecture architecture) =>
        Environment.GetFolderPath(architecture == Architecture.X86 && Environment.Is64BitOperatingSystem
            ? Environment.SpecialFolder.ProgramFilesX86
            : Environment.SpecialFolder.ProgramFiles);

    private static WindowsMachineUpdatePolicy ReadProtectedRegistration(string directory, Architecture architecture)
    {
        var appId = Path.GetFileName(directory);
        var view = architecture switch
        {
            Architecture.X86 => RegistryView.Registry32,
            Architecture.X64 or Architecture.Arm64 => RegistryView.Registry64,
            _ => throw InvalidPolicy()
        };

        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
        using var software = machine.OpenSubKey("SOFTWARE") ?? throw InvalidPolicy();
        using var sharpite = OpenProtectedKey(software, "Sharpite", view);
        using var updater = OpenProtectedKey(sharpite, "MachineUpdates", view);
        using var app = OpenProtectedKey(updater, appId, view);
        if (app.GetValueKind("Policy") != RegistryValueKind.Binary ||
            app.GetValue("Policy", null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not byte[] data)
            throw InvalidPolicy();
        return ParseRegistration(data, directory, architecture);
    }

    internal static string GetInstallDirectory(string? executable, string programFiles)
    {
        if (!string.Equals(Path.GetFileName(executable), BrokerExecutable, StringComparison.OrdinalIgnoreCase))
            throw InvalidPolicy();
        return GetProgramFilesChildDirectory(executable, programFiles);
    }

    internal static string GetApplicationDirectory(string executable, string programFiles)
    {
        if (!ValidAppExecutable(Path.GetFileName(executable))) throw InvalidPolicy();
        return GetProgramFilesChildDirectory(executable, programFiles);
    }

    private static string GetProgramFilesChildDirectory(string? executable, string programFiles)
    {
        if (executable is null || !Path.IsPathFullyQualified(executable) || !Path.IsPathFullyQualified(programFiles) ||
            !string.Equals(executable, Path.GetFullPath(executable), StringComparison.OrdinalIgnoreCase))
            throw InvalidPolicy();
        var directory = Path.GetDirectoryName(executable)!;
        if (!ValidAppId(Path.GetFileName(directory)) || !string.Equals(Path.GetDirectoryName(directory),
                Path.TrimEndingDirectorySeparator(programFiles), StringComparison.OrdinalIgnoreCase))
            throw InvalidPolicy();
        return directory;
    }

    internal static WindowsMachineUpdatePolicy ParseRegistration(ReadOnlySpan<byte> data, string directory,
        Architecture architecture)
    {
        if (data.Length is 0 or > MaximumPolicyBytes) throw InvalidPolicy();
        WindowsMachinePolicyRegistration? registration;
        try { registration = JsonSerializer.Deserialize(data, WindowsMachinePolicyJson.Default.WindowsMachinePolicyRegistration); }
        catch (JsonException ex) { throw new InvalidDataException("Invalid machine update registration.", ex); }
        var arch = architecture switch
        {
            Architecture.X86 => "x86",
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            _ => throw InvalidPolicy()
        };
        if (registration is not { Format: 1, Scope: "perMachine" } || !ValidAppId(registration.AppId) ||
            !string.Equals(Path.GetFileName(directory), registration.AppId, StringComparison.OrdinalIgnoreCase) ||
            registration.Architecture != arch || !ValidAppExecutable(registration.AppExecutable) ||
            !UpdateManifest.ValidId(registration.PackageFamily) || registration.PublisherKey is not { Length: > 0 and <= 128 })
            throw InvalidPolicy();
        var kind = registration.PackageKind switch
        {
            "msi" => WindowsInstallerKind.Msi,
            "exe" => WindowsInstallerKind.Exe,
            _ => throw InvalidPolicy()
        };
        using var key = ImportKey(registration.PublisherKey);
        return new(registration, directory, $"win-{arch}-machine-{registration.PackageKind}", kind,
            UpdateVersion.Parse(registration.InstalledVersion));
    }

    internal UpdateManifest VerifyRelease(ReadOnlySpan<byte> signedEnvelope)
    {
        if (signedEnvelope.Length is 0 or > UpdateManifest.MaximumEnvelopeBytes)
            throw new InvalidDataException("Invalid machine update envelope size.");
        using var key = ImportKey(publisherKey);
        var manifest = UpdateManifest.Verify(signedEnvelope, key);
        var (version, _, _) = manifest.Validate();
        if (manifest.AppId != AppId || manifest.Target != Target || version.CompareTo(installedVersion) <= 0)
            throw new InvalidDataException("Expected a newer signed release for this machine installation.");
        return manifest;
    }

    private static ECDsa ImportKey(byte[] spki)
    {
        var key = ECDsa.Create();
        try
        {
            key.ImportSubjectPublicKeyInfo(spki, out var read);
            if (read != spki.Length) throw InvalidPolicy();
            UpdateManifest.RequireP256(key);
            return key;
        }
        catch
        {
            key.Dispose();
            throw;
        }
    }

    private static bool ValidAppId(string appId) => UpdateManifest.ValidId(appId) &&
        appId[^1] != '.' && !IsDeviceName(appId);

    private static bool ValidAppExecutable(string name) => name is { Length: > 4 and <= 255 } &&
        name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
        !name.Equals(BrokerExecutable, StringComparison.OrdinalIgnoreCase) && !IsDeviceName(name);

    private static bool IsDeviceName(string name)
    {
        var dot = name.IndexOf('.');
        var stem = name.AsSpan(0, dot >= 0 ? dot : name.Length).TrimEnd();
        return stem.Equals("CON", StringComparison.OrdinalIgnoreCase) || stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) || stem.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
            (stem.Length == 4 && (stem[..3].Equals("COM", StringComparison.OrdinalIgnoreCase) ||
                                  stem[..3].Equals("LPT", StringComparison.OrdinalIgnoreCase)) &&
                (char.IsAsciiDigit(stem[3]) || stem[3] is '¹' or '²' or '³'));
    }

    private static RegistryKey OpenProtectedKey(RegistryKey parent, string name, RegistryView view)
    {
        if (RegOpenKeyEx(parent.Handle, name, OpenRegistryLink, RegistryRead | (int)view, out var handle) != 0)
        {
            handle?.Dispose();
            throw InvalidPolicy();
        }
        try
        {
            if (RegQueryValueEx(handle, "SymbolicLinkValue", 0, out _, 0, out _) != FileNotFound)
                throw InvalidPolicy();
            RequireProtectedDescriptor(ReadDescriptor(handle));
            return RegistryKey.FromHandle(handle, view);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static unsafe RawSecurityDescriptor ReadDescriptor(SafeRegistryHandle key) // sonda-ignore: cs/unsafe-code -- Win32 writes synchronously to a pinned, size-checked descriptor buffer.
    {
        const uint ownerAndDacl = 5;
        uint length = 0;
        if (RegGetKeySecurity(key, ownerAndDacl, null, ref length) != InsufficientBuffer || length is 0 or > 65536)
            throw InvalidPolicy();
        var bytes = new byte[length];
        fixed (byte* descriptor = bytes)
            if (RegGetKeySecurity(key, ownerAndDacl, descriptor, ref length) != 0)
                throw InvalidPolicy();
        return new RawSecurityDescriptor(bytes, 0);
    }

    internal static void RequireProtectedDescriptor(RawSecurityDescriptor descriptor)
    {
        if (descriptor.Owner is not { } owner || !Privileged(owner) || descriptor.DiscretionaryAcl is not { } acl)
            throw InvalidPolicy();
        foreach (GenericAce ace in acl)
        {
            if (ace.AceFlags.HasFlag(AceFlags.InheritOnly)) continue;
            if (ace is not QualifiedAce qualified ||
                (qualified.AceQualifier != AceQualifier.AccessDenied &&
                    (qualified.AccessMask & RegistryWriteRights) != 0 && !Privileged(qualified.SecurityIdentifier)))
                throw InvalidPolicy();
        }
    }

    private static bool Privileged(SecurityIdentifier sid) =>
        sid.IsWellKnown(WellKnownSidType.LocalSystemSid) || sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid);

    private static InvalidDataException InvalidPolicy() => new("Invalid or unprotected machine update registration.");

    [LibraryImport("advapi32.dll", EntryPoint = "RegOpenKeyExW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegOpenKeyEx(SafeRegistryHandle key, string name, int options, int access, out SafeRegistryHandle result);

    [LibraryImport("advapi32.dll", EntryPoint = "RegQueryValueExW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegQueryValueEx(SafeRegistryHandle key, string name, nint reserved, out uint kind, nint data, out uint size);

    [LibraryImport("advapi32.dll")]
    private static unsafe partial int RegGetKeySecurity(SafeRegistryHandle key, uint requested, byte* descriptor, ref uint length); // sonda-ignore: cs/unsafe-code -- The native API requires a nullable output pointer for its size query.
}

internal sealed record WindowsMachinePolicyRegistration(int Format, string AppId, string Architecture, string Scope,
    string AppExecutable, string PackageKind, string PackageFamily, string InstalledVersion, byte[] PublisherKey,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] byte[]? BrokerSha256 = null);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    AllowDuplicateProperties = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true)]
[JsonSerializable(typeof(WindowsMachinePolicyRegistration))]
internal sealed partial class WindowsMachinePolicyJson : JsonSerializerContext;
