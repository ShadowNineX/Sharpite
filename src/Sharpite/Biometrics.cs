using System.Text.Json.Serialization;

namespace Sharpite;

/// <summary>Local authentication operations available to an opted-in host.</summary>
[Flags]
public enum BiometricAccess
{
    /// <summary>No authentication operations.</summary>
    None = 0,
    /// <summary>Check whether an authentication policy is available.</summary>
    Check = 1,
    /// <summary>Ask the operating system to authenticate the user.</summary>
    Authenticate = 2,
    /// <summary>Allow status checks and prompts to include the system PIN, pattern or password policy.</summary>
    DeviceCredential = 4,
    /// <summary>All authentication operations, including device credentials when requested.</summary>
    All = Check | Authenticate | DeviceCredential
}

/// <summary>The kind of biometric hardware reported by the operating system.</summary>
public enum BiometricKind
{
    /// <summary>No biometric hardware was reported.</summary>
    [JsonStringEnumMemberName("none")] None,
    /// <summary>Fingerprint or Touch ID.</summary>
    [JsonStringEnumMemberName("fingerprint")] Fingerprint,
    /// <summary>Face recognition or Face ID.</summary>
    [JsonStringEnumMemberName("face")] Face,
    /// <summary>Iris recognition.</summary>
    [JsonStringEnumMemberName("iris")] Iris,
    /// <summary>The system reports more than one kind of biometric hardware.</summary>
    [JsonStringEnumMemberName("multiple")] Multiple,
    /// <summary>The system did not identify a biometric modality.</summary>
    [JsonStringEnumMemberName("unknown")] Unknown
}

/// <summary>The reported readiness of the requested local authentication policy.</summary>
public enum BiometricStatusCode
{
    /// <summary>The operating system reports that it can present the requested authentication.</summary>
    [JsonStringEnumMemberName("ready")] Ready,
    /// <summary>The platform, host or authentication hardware is unavailable.</summary>
    [JsonStringEnumMemberName("unavailable")] Unavailable,
    /// <summary>The system has no enrollment for the requested biometric policy.</summary>
    [JsonStringEnumMemberName("notEnrolled")] NotEnrolled,
    /// <summary>The system has locked biometric authentication.</summary>
    [JsonStringEnumMemberName("lockedOut")] LockedOut,
    /// <summary>The requested system device credential has not been configured.</summary>
    [JsonStringEnumMemberName("passcodeNotSet")] PasscodeNotSet
}

/// <summary>Reports whether the operating system can present the requested authentication policy.</summary>
/// <param name="IsAvailable">Whether the requested policy is currently available.</param>
/// <param name="Kind">The kind of biometric hardware the platform reports.</param>
/// <param name="Code">The reason for the reported readiness.</param>
public sealed record BiometricStatus(bool IsAvailable, BiometricKind Kind, BiometricStatusCode Code);

/// <summary>Options for a system-owned local authentication prompt.</summary>
public sealed record BiometricOptions
{
    /// <summary>Includes the device credential policy when the host has granted it. Defaults to biometric authentication.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AllowDeviceCredential { get; init; }

    /// <summary>Optional localized cancel label where the operating system permits one.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CancelTitle { get; init; }

    /// <summary>Optional Android prompt title. The reason remains visible in the prompt.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Title { get; init; }

    /// <summary>Optional Android prompt subtitle.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Subtitle { get; init; }

    /// <summary>Asks Android to explicitly confirm passive recognition. Defaults to true.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool? ConfirmationRequired { get; init; }
}

/// <summary>The host has not granted the requested authentication operation or policy.</summary>
public sealed class BiometricDeniedException() : JsException("biometrics_denied", "This local authentication operation is not enabled.");

/// <summary>The authentication policy cannot run on the current system or host.</summary>
public sealed class BiometricUnavailableException() : JsException("biometrics_unavailable", "Local authentication is unavailable.");

/// <summary>The system or user canceled the local authentication prompt.</summary>
public sealed class BiometricCanceledException() : JsException("biometrics_canceled", "Local authentication was canceled.");

/// <summary>The system could not verify the user through the requested policy.</summary>
public sealed class BiometricFailedException() : JsException("biometrics_failed", "Local authentication failed.");

/// <summary>The host already has an outstanding local authentication prompt.</summary>
public sealed class BiometricBusyException() : JsException("biometrics_busy", "Local authentication is already in progress.");

/// <summary>Checks and requests system-owned authentication for a supported foreground host.</summary>
/// <remarks>The app tells the user why it needs confirmation. The operating system handles the credentials.</remarks>
public interface IBiometrics
{
    /// <summary>Checks local authentication availability without opening a prompt.</summary>
    /// <param name="allowDeviceCredential">Whether to include the system device credential policy in the check.</param>
    /// <param name="cancellationToken">Cancels the status check.</param>
    [JsThrows<BiometricDeniedException>]
    Task<BiometricStatus> CheckStatusAsync(bool allowDeviceCredential = false, CancellationToken cancellationToken = default);

    /// <summary>Completes when the system has verified the user under the requested local policy.</summary>
    /// <param name="reason">A localized explanation to display in the system prompt.</param>
    /// <param name="options">System prompt options, including the requested authentication policy.</param>
    /// <param name="cancellationToken">Cancels authentication and dismisses the platform prompt.</param>
    [JsThrows<BiometricDeniedException>, JsThrows<BiometricUnavailableException>, JsThrows<BiometricCanceledException>,
     JsThrows<BiometricFailedException>, JsThrows<BiometricBusyException>]
    Task AuthenticateAsync(string reason, BiometricOptions? options = null, CancellationToken cancellationToken = default);
}

internal abstract class MobileBiometrics : IBiometrics
{
    private readonly BiometricAccess access;
    private int authenticating;

    protected MobileBiometrics(BiometricAccess access)
    {
        if ((access & ~BiometricAccess.All) != 0) throw new ArgumentOutOfRangeException(nameof(access));
        this.access = access;
    }

    public Task<BiometricStatus> CheckStatusAsync(bool allowDeviceCredential, CancellationToken cancellationToken)
    {
        Require(BiometricAccess.Check, allowDeviceCredential, cancellationToken);
        return CheckStatusCoreAsync(allowDeviceCredential, cancellationToken);
    }

    public async Task AuthenticateAsync(string reason, BiometricOptions? options, CancellationToken cancellationToken)
    {
        options ??= new();
        Require(BiometricAccess.Authenticate, options.AllowDeviceCredential, cancellationToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        ValidateLabel(reason, nameof(reason));
        ValidateLabel(options.Title, nameof(options.Title));
        ValidateLabel(options.Subtitle, nameof(options.Subtitle));
        ValidateLabel(options.CancelTitle, nameof(options.CancelTitle));
        if (Interlocked.CompareExchange(ref authenticating, 1, 0) != 0) throw new BiometricBusyException();
        try
        {
            await AuthenticateCoreAsync(reason, options, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
        }
        finally { Volatile.Write(ref authenticating, 0); }
    }

    protected abstract Task<BiometricStatus> CheckStatusCoreAsync(bool allowDeviceCredential, CancellationToken cancellationToken);
    protected abstract Task AuthenticateCoreAsync(string reason, BiometricOptions options, CancellationToken cancellationToken);

    private void Require(BiometricAccess operation, bool deviceCredential, CancellationToken cancellationToken)
    {
        if (deviceCredential) operation |= BiometricAccess.DeviceCredential;
        if ((access & operation) != operation) throw new BiometricDeniedException();
        cancellationToken.ThrowIfCancellationRequested();
    }

    private static void ValidateLabel(string? text, string name)
    {
        if (text is not null && (string.IsNullOrWhiteSpace(text) || text.Length > 240))
            throw new ArgumentException("Prompt text must contain between 1 and 240 characters.", name);
    }
}
