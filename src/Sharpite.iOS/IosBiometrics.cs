using Foundation;
using LocalAuthentication;
using UIKit;

namespace Sharpite.iOS;

internal sealed class IosBiometrics(SharpiteViewController controller, BiometricAccess access) : MobileBiometrics(access)
{
    private AuthenticationPrompt? prompt;

    protected override Task<BiometricStatus> CheckStatusCoreAsync(bool allowDeviceCredential, CancellationToken cancellationToken) =>
        controller.RunBiometricsAsync(scene =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (scene?.ActivationState != UISceneActivationState.ForegroundActive)
                return new BiometricStatus(false, BiometricKind.None, BiometricStatusCode.Unavailable);
            using var context = new LAContext();
            var status = CheckStatus(context, Policy(allowDeviceCredential));
            cancellationToken.ThrowIfCancellationRequested();
            return status;
        });

    protected override async Task AuthenticateCoreAsync(string reason, BiometricOptions options, CancellationToken cancellationToken)
    {
        var current = await controller.RunBiometricsAsync(scene =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (scene?.ActivationState != UISceneActivationState.ForegroundActive)
                throw new BiometricUnavailableException();
            return StartPrompt(scene, reason, options, cancellationToken);
        }).ConfigureAwait(false);

        LAStatus status;
        bool foreground;
        try { status = await current.Result.Task.WaitAsync(cancellationToken).ConfigureAwait(false); }
        finally
        {
            foreground = await controller.RunBiometricsAsync(scene =>
            {
                // The system prompt can temporarily make this scene inactive while leaving it in the foreground.
                var active = prompt == current && scene is
                    { ActivationState: UISceneActivationState.ForegroundActive or UISceneActivationState.ForegroundInactive } &&
                    scene.Handle == current.Scene.Handle;
                FinishPrompt(current);
                return active;
            }).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (!foreground) throw new BiometricCanceledException();
        switch (status)
        {
            case LAStatus.Success:
                return;
            case LAStatus.AppCancel or LAStatus.UserCancel or LAStatus.UserFallback or LAStatus.SystemCancel:
                throw new BiometricCanceledException();
            case LAStatus.AuthenticationFailed:
                throw new BiometricFailedException();
            default:
                throw new BiometricUnavailableException();
        }
    }

    internal void Stop()
    {
        if (prompt is { } current) FinishPrompt(current);
    }

    private AuthenticationPrompt StartPrompt(UIWindowScene scene, string reason, BiometricOptions options,
        CancellationToken cancellationToken)
    {
        var context = new LAContext();
        AuthenticationPrompt? request = null;
        try
        {
            var policy = Policy(options.AllowDeviceCredential);
            if (!CheckStatus(context, policy).IsAvailable) throw new BiometricUnavailableException();
            if (options.CancelTitle is { } cancelTitle) context.LocalizedCancelTitle = cancelTitle;
            if (!options.AllowDeviceCredential) context.LocalizedFallbackTitle = string.Empty;
            var pending = request = prompt = new(scene, context);
            pending.BackgroundObserver = NSNotificationCenter.DefaultCenter.AddObserver(
                UIScene.DidEnterBackgroundNotification, _ => FinishPrompt(pending), scene);
            pending.DisconnectObserver = NSNotificationCenter.DefaultCenter.AddObserver(
                UIScene.DidDisconnectNotification, _ => FinishPrompt(pending), scene);
            cancellationToken.ThrowIfCancellationRequested();
            context.EvaluatePolicy(policy, reason, (success, error) => pending.Result.TrySetResult(
                success ? LAStatus.Success : ErrorCode(error)));
            return pending;
        }
        catch
        {
            if (request is null) context.Dispose();
            else FinishPrompt(request);
            throw;
        }
    }

    private void FinishPrompt(AuthenticationPrompt request)
    {
        if (prompt != request) return;
        prompt = null;
        request.Result.TrySetResult(LAStatus.AppCancel);
        RemoveObserver(request.BackgroundObserver);
        RemoveObserver(request.DisconnectObserver);
        request.Context.Invalidate();
        request.Context.Dispose();
    }

    private static void RemoveObserver(NSObject? observer)
    {
        if (observer is null) return;
        NSNotificationCenter.DefaultCenter.RemoveObserver(observer);
        observer.Dispose();
    }

    private static LAPolicy Policy(bool allowDeviceCredential) => allowDeviceCredential
        ? LAPolicy.DeviceOwnerAuthentication : LAPolicy.DeviceOwnerAuthenticationWithBiometrics;

    private static BiometricStatus CheckStatus(LAContext context, LAPolicy policy)
    {
        var ready = context.CanEvaluatePolicy(policy, out var error);
        var kind = context.BiometryType switch
        {
            LABiometryType.None => BiometricKind.None,
            LABiometryType.TouchId => BiometricKind.Fingerprint,
            LABiometryType.FaceId => BiometricKind.Face,
            _ => BiometricKind.Unknown
        };
        // Even when device credential fallback is enabled, this policy can start by trying Face ID.
        if (kind == BiometricKind.Face &&
            (NSBundle.MainBundle.ObjectForInfoDictionary("NSFaceIDUsageDescription") is not NSString description ||
                string.IsNullOrWhiteSpace(description.ToString())))
            return new(false, kind, BiometricStatusCode.Unavailable);
        var code = ready ? BiometricStatusCode.Ready : ErrorCode(error) switch
        {
            LAStatus.BiometryNotEnrolled => BiometricStatusCode.NotEnrolled,
            LAStatus.BiometryLockout => BiometricStatusCode.LockedOut,
            LAStatus.PasscodeNotSet => BiometricStatusCode.PasscodeNotSet,
            _ => BiometricStatusCode.Unavailable
        };
        return new(ready, kind, code);
    }

    private static LAStatus ErrorCode(NSError? error) => error?.Code is { } code && code != 0
        ? (LAStatus)(long)code : LAStatus.AuthenticationFailed;

    private sealed class AuthenticationPrompt(UIWindowScene scene, LAContext context)
    {
        internal UIWindowScene Scene { get; } = scene;
        internal LAContext Context { get; } = context;
        internal TaskCompletionSource<LAStatus> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal NSObject? BackgroundObserver { get; set; }
        internal NSObject? DisconnectObserver { get; set; }
    }
}
