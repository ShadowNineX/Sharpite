using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Win32.SafeHandles;

namespace Sharpite;

public sealed partial class SharpiteBuilder
{
    /// <summary>Registers macOS local authentication as a backend service with the specified grants.</summary>
    /// <param name="access">Allowed status, prompt and optional device credential operations.</param>
    /// <returns>This builder.</returns>
    /// <remarks>Other desktops report unavailable. Use Expose&lt;IBiometrics&gt; separately for a trusted frontend.</remarks>
    public SharpiteBuilder UseMacBiometrics(BiometricAccess access)
    {
        if ((access & ~BiometricAccess.All) != 0) throw new ArgumentOutOfRangeException(nameof(access));
        Services.AddSingleton<IBiometrics>(services => new MacBiometrics(services.GetRequiredService<SharpiteApp>(), access));
        return this;
    }
}

internal sealed class MacBiometrics(SharpiteApp app, BiometricAccess access) : MobileBiometrics(access)
{
    protected override Task<BiometricStatus> CheckStatusCoreAsync(bool allowDeviceCredential, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsMacOS())
            return Task.FromResult(new BiometricStatus(false, BiometricKind.None, BiometricStatusCode.Unavailable));
        return app.OnUiAsync(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            int status = Native.sp_mac_auth_status(allowDeviceCredential ? 1 : 0, out var touchId);
            return new BiometricStatus(status == 0, touchId != 0 ? BiometricKind.Fingerprint : BiometricKind.None,
                status switch
                {
                    0 => BiometricStatusCode.Ready,
                    2 => BiometricStatusCode.NotEnrolled,
                    3 => BiometricStatusCode.LockedOut,
                    4 => BiometricStatusCode.PasscodeNotSet,
                    _ => BiometricStatusCode.Unavailable
                });
        });
    }

    protected override async Task AuthenticateCoreAsync(string reason, BiometricOptions options, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsMacOS()) throw new BiometricUnavailableException();
        if (reason.Contains('\0') || options.CancelTitle?.Contains('\0') == true)
            throw new ArgumentException("Local authentication labels cannot contain NUL.");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, app.Stopping);
        var token = lifetime.Token;
        var started = new TaskCompletionSource<MacAuthenticationHandle>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = token.Register(() => started.TrySetCanceled(token));
        async Task BeginAsync()
        {
            try
            {
                await app.DispatchAsync(() =>
                {
                    if (token.IsCancellationRequested) return;
                    var handle = Native.sp_mac_auth_start(options.AllowDeviceCredential ? 1 : 0, reason, options.CancelTitle);
                    // Cancellation can win while LocalAuthentication creates the prompt.
                    if (!started.TrySetResult(handle)) handle.Dispose();
                }).ConfigureAwait(false);
            }
            catch (Exception ex) { started.TrySetException(ex); }
        }
        _ = BeginAsync();
        using var prompt = await started.Task.ConfigureAwait(false);
        if (prompt.IsInvalid) throw new BiometricUnavailableException();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            switch (Native.sp_mac_auth_result(prompt))
            {
                case 0: await Task.Delay(50, token).ConfigureAwait(false); break;
                case 1: return;
                case 2: throw new BiometricCanceledException();
                case 3: throw new BiometricFailedException();
                default: throw new BiometricUnavailableException();
            }
        }
    }
}

internal sealed class MacAuthenticationHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public MacAuthenticationHandle() : base(true) { }
    protected override bool ReleaseHandle()
    {
        Native.sp_mac_auth_release(handle);
        return true;
    }
}

internal static partial class Native
{
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)]
    internal static partial int sp_mac_auth_status(int credentials, out int touchId);

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial MacAuthenticationHandle sp_mac_auth_start(int credentials, string reason, string? cancelTitle);

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)]
    internal static partial int sp_mac_auth_result(MacAuthenticationHandle request);

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)]
    internal static partial void sp_mac_auth_release(nint request);
}
