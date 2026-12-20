using System.Runtime.Versioning;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Hardware.Biometrics;
using Android.Hardware.Fingerprints;
using Android.OS;
using Java.Lang;

namespace Sharpite.Android;

internal sealed class AndroidBiometrics(SharpiteActivity activity, BiometricAccess access) : MobileBiometrics(access)
{
    private Attempt? pending;

    protected override Task<BiometricStatus> CheckStatusCoreAsync(bool allowDeviceCredential, CancellationToken cancellationToken) =>
        activity.OnUiThread(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(CheckStatus(allowDeviceCredential));
        });

    protected override async Task AuthenticateCoreAsync(string reason, BiometricOptions options, CancellationToken cancellationToken)
    {
        var attempt = await activity.OnUiThread(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!activity.CanPromptBiometrics || !OperatingSystem.IsAndroidVersionAtLeast(28) || !HasPermission() ||
                (options.AllowDeviceCredential && !OperatingSystem.IsAndroidVersionAtLeast(29)))
                throw new BiometricUnavailableException();
            if (OperatingSystem.IsAndroidVersionAtLeast(29) && !CheckStatus(options.AllowDeviceCredential).IsAvailable)
                throw new BiometricUnavailableException();
            try { return Task.FromResult(Start(reason, options)); }
            catch (SecurityException) { throw new BiometricUnavailableException(); }
        }).ConfigureAwait(false);

        try { await attempt.Result.Task.WaitAsync(cancellationToken).ConfigureAwait(false); }
        finally
        {
            await activity.OnUiThread(() =>
            {
                if (pending == attempt) pending = null;
                attempt.Release(cancellationToken);
                return Task.FromResult(true);
            }).ConfigureAwait(false);
        }
    }

    internal void OnActivityPaused()
    {
        // Android 10 can pause the client while its separate credential activity is visible.
        // The system owns cancellation during that handoff. WebView disposal still stops the request.
        if (pending is { UsesAndroid10CredentialActivity: false }) StopPrompt();
    }

    internal void StopPrompt() => pending?.Cancel();

    [SupportedOSPlatform("android28.0")]
    private bool HasPermission() => activity.CheckSelfPermission(global::Android.Manifest.Permission.UseBiometric) == Permission.Granted;

    private BiometricStatus CheckStatus(bool allowDeviceCredential)
    {
        var kind = DetectKind();
        var code = BiometricStatusCode.Unavailable;
        if (!OperatingSystem.IsAndroidVersionAtLeast(28) || !HasPermission()) return new(false, kind, code);

        try
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(29))
                code = CheckManager(allowDeviceCredential);
            else if (!allowDeviceCredential)
                code = CheckLegacyFingerprint();
        }
        catch (SecurityException) { return new(false, kind, BiometricStatusCode.Unavailable); }
        if (code == BiometricStatusCode.Ready && kind == BiometricKind.None && !allowDeviceCredential)
            kind = BiometricKind.Unknown;
        return new(code == BiometricStatusCode.Ready, kind, code);
    }

    [SupportedOSPlatform("android29.0")]
    private BiometricStatusCode CheckManager(bool allowDeviceCredential)
    {
        var manager = activity.GetSystemService(Context.BiometricService) as BiometricManager;
        if (manager is null) return BiometricStatusCode.Unavailable;

        var status = (BiometricCode)(OperatingSystem.IsAndroidVersionAtLeast(30)
            ? manager.CanAuthenticate(Authenticators(allowDeviceCredential))
            : manager.CanAuthenticate());
        if (status == BiometricCode.Success) return BiometricStatusCode.Ready;

        if (allowDeviceCredential)
        {
            var keyguard = activity.GetSystemService(Context.KeyguardService) as KeyguardManager;
            if (keyguard?.IsDeviceSecure == false) return BiometricStatusCode.PasscodeNotSet;
            if (!OperatingSystem.IsAndroidVersionAtLeast(30) && keyguard?.IsDeviceSecure == true)
                return BiometricStatusCode.Ready;
        }
        return status == BiometricCode.ErrorNoneEnrolled ? BiometricStatusCode.NotEnrolled : BiometricStatusCode.Unavailable;
    }

    [SupportedOSPlatform("android28.0"), UnsupportedOSPlatform("android29.0")]
    private BiometricStatusCode CheckLegacyFingerprint()
    {
#pragma warning disable CA1422 // Android 9 has BiometricPrompt without BiometricManager's readiness query.
        if (activity.CheckSelfPermission(global::Android.Manifest.Permission.UseFingerprint) != Permission.Granted)
            return BiometricStatusCode.Unavailable;
        var manager = activity.GetSystemService(Context.FingerprintService) as FingerprintManager;
        if (manager?.IsHardwareDetected != true) return BiometricStatusCode.Unavailable;
        return manager.HasEnrolledFingerprints ? BiometricStatusCode.Ready : BiometricStatusCode.NotEnrolled;
#pragma warning restore CA1422
    }

    private BiometricKind DetectKind()
    {
        var manager = activity.PackageManager;
        if (manager is null) return BiometricKind.Unknown;
        var fingerprint = manager.HasSystemFeature(PackageManager.FeatureFingerprint);
        var face = OperatingSystem.IsAndroidVersionAtLeast(29) && manager.HasSystemFeature(PackageManager.FeatureFace);
        var iris = OperatingSystem.IsAndroidVersionAtLeast(29) && manager.HasSystemFeature(PackageManager.FeatureIris);
        return (fingerprint, face, iris) switch
        {
            (false, false, false) => BiometricKind.None,
            (true, false, false) => BiometricKind.Fingerprint,
            (false, true, false) => BiometricKind.Face,
            (false, false, true) => BiometricKind.Iris,
            _ => BiometricKind.Multiple
        };
    }

    [SupportedOSPlatform("android28.0")]
    private Attempt Start(string reason, BiometricOptions options)
    {
        var executor = activity.MainExecutor ?? throw new BiometricUnavailableException();
        var attempt = new Attempt(options.AllowDeviceCredential && !OperatingSystem.IsAndroidVersionAtLeast(30));
        try
        {
            using var builder = new BiometricPrompt.Builder(activity);
            builder.SetTitle(options.Title ?? reason);
            if (options.Title is not null) builder.SetDescription(reason);
            if (options.Subtitle is { } subtitle) builder.SetSubtitle(subtitle);
            if (OperatingSystem.IsAndroidVersionAtLeast(29)) builder.SetConfirmationRequired(options.ConfirmationRequired ?? true);
            if (OperatingSystem.IsAndroidVersionAtLeast(30)) builder.SetAllowedAuthenticators(Authenticators(options.AllowDeviceCredential));
            else if (options.AllowDeviceCredential && OperatingSystem.IsAndroidVersionAtLeast(29)) builder.SetDeviceCredentialAllowed(true);
            if (!options.AllowDeviceCredential)
                builder.SetNegativeButton(options.CancelTitle ?? activity.GetString(global::Android.Resource.String.Cancel), executor, attempt);

            attempt.NativePrompt = builder.Build() ?? throw new BiometricUnavailableException();
            pending = attempt;
            attempt.NativePrompt.Authenticate(attempt.Signal, executor, attempt);
            return attempt;
        }
        catch
        {
            pending = null;
            attempt.Release(default);
            throw;
        }
    }

    [SupportedOSPlatform("android30.0")]
    private static int Authenticators(bool allowDeviceCredential) => (int)(BiometricManagerAuthenticators.BiometricWeak |
        (allowDeviceCredential ? BiometricManagerAuthenticators.DeviceCredential : 0));

    private sealed class Attempt : BiometricPrompt.AuthenticationCallback, IDialogInterfaceOnClickListener
    {
        [SupportedOSPlatform("android28.0")]
        internal Attempt(bool usesAndroid10CredentialActivity) => UsesAndroid10CredentialActivity = usesAndroid10CredentialActivity;

        internal bool UsesAndroid10CredentialActivity { get; }
        internal CancellationSignal Signal { get; } = new();
        internal BiometricPrompt? NativePrompt { get; set; }
        internal TaskCompletionSource Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override void OnAuthenticationSucceeded(BiometricPrompt.AuthenticationResult? result)
        {
            if (result is null) Result.TrySetException(new BiometricFailedException());
            else Result.TrySetResult();
        }

        [SupportedOSPlatform("android28.0")]
        public override void OnAuthenticationError(BiometricErrorCode errorCode, ICharSequence? errString) =>
            Result.TrySetException(errorCode switch
            {
                BiometricErrorCode.Canceled or BiometricErrorCode.UserCanceled => new BiometricCanceledException(),
                BiometricErrorCode.HwNotPresent or BiometricErrorCode.HwUnavailable or BiometricErrorCode.NoBiometrics or
                    BiometricErrorCode.Lockout or BiometricErrorCode.LockoutPermanent => new BiometricUnavailableException(),
                _ when OperatingSystem.IsAndroidVersionAtLeast(29) && errorCode == BiometricErrorCode.NoDeviceCredential => new BiometricUnavailableException(),
                _ when OperatingSystem.IsAndroidVersionAtLeast(30) && errorCode == BiometricErrorCode.SecurityUpdateRequired => new BiometricUnavailableException(),
                _ when OperatingSystem.IsAndroidVersionAtLeast(36) && errorCode == BiometricErrorCode.NotEnabledForApps => new BiometricUnavailableException(),
                _ => new BiometricFailedException()
            });

        public void OnClick(IDialogInterface? dialog, int which) => Cancel();

        internal void Cancel()
        {
            if (Result.TrySetException(new BiometricCanceledException())) Signal.Cancel();
        }

        internal void Release(CancellationToken cancellationToken)
        {
            if (Result.TrySetCanceled(cancellationToken)) Signal.Cancel();
            NativePrompt?.Dispose();
            Signal.Dispose();
        }
    }
}
