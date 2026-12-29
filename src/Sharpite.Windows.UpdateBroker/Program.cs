using System.Security;
using System.Security.Cryptography;
using Sharpite;

const int UnsupportedCommand = 50;
const int InvalidPolicy = 13;

if (!OperatingSystem.IsWindowsVersionAtLeast(10) || args is not ["--verify-policy"])
    return UnsupportedCommand;

try
{
    // Apply commands need an authenticated handoff. This command checks installed provisioning only.
    var policy = WindowsMachineUpdatePolicy.LoadForCurrentBroker();
    using var lease = WindowsProtectedBrokerLease.OpenForInstalledBroker(policy.AppId,
        policy.RequireBrokerPin(policy.AppExecutable));
    return 0;
}
catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException or
    CryptographicException or ArgumentException or SecurityException or PlatformNotSupportedException)
{
    return InvalidPolicy;
}
