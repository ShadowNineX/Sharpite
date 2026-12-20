using AudioToolbox;
using CoreHaptics;
using Foundation;
using ObjCRuntime;
using UIKit;

namespace Sharpite.iOS;

internal sealed class IosHaptics(Func<Func<UIView?, bool>, Task<bool>> runWithView, HapticAccess access) : IHaptics
{
    private const int MaximumContinuousDurationMs = 30_000;
    private CHHapticEngine? engine;
    private ICHHapticPatternPlayer? player;
    private UIWindowScene? observedScene;
    private NSObject? backgroundObserver;
    private NSObject? disconnectObserver;

    public Task<bool> VibrateAsync(int durationMs, CancellationToken cancellationToken)
    {
        Require(HapticAccess.Vibrate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(durationMs);
        return InActiveScene((_, scene) => Vibrate(scene, durationMs, cancellationToken), cancellationToken);
    }

    public Task<bool> ImpactFeedbackAsync(HapticImpact style, CancellationToken cancellationToken)
    {
        Require(HapticAccess.Impact);
        var nativeStyle = style switch
        {
            HapticImpact.Light => UIImpactFeedbackStyle.Light,
            HapticImpact.Medium => UIImpactFeedbackStyle.Medium,
            HapticImpact.Heavy => UIImpactFeedbackStyle.Heavy,
            HapticImpact.Soft => UIImpactFeedbackStyle.Soft,
            HapticImpact.Rigid => UIImpactFeedbackStyle.Rigid,
            _ => throw new ArgumentOutOfRangeException(nameof(style))
        };
        return InActiveScene((view, _) =>
        {
            using var generator = OperatingSystem.IsIOSVersionAtLeast(17, 5) || OperatingSystem.IsMacCatalystVersionAtLeast(17, 5)
                ? UIImpactFeedbackGenerator.GetFeedbackGenerator(nativeStyle, view) : new UIImpactFeedbackGenerator(nativeStyle);
            generator.ImpactOccurred();
            return true;
        }, cancellationToken);
    }

    public Task<bool> NotificationFeedbackAsync(HapticNotification outcome, CancellationToken cancellationToken)
    {
        Require(HapticAccess.Notification);
        var nativeOutcome = outcome switch
        {
            HapticNotification.Success => UINotificationFeedbackType.Success,
            HapticNotification.Warning => UINotificationFeedbackType.Warning,
            HapticNotification.Error => UINotificationFeedbackType.Error,
            _ => throw new ArgumentOutOfRangeException(nameof(outcome))
        };
        return InActiveScene((view, _) =>
        {
            using var generator = OperatingSystem.IsIOSVersionAtLeast(17, 5) || OperatingSystem.IsMacCatalystVersionAtLeast(17, 5)
                ? UINotificationFeedbackGenerator.GetFeedbackGenerator(view) : new UINotificationFeedbackGenerator();
            generator.NotificationOccurred(nativeOutcome);
            return true;
        }, cancellationToken);
    }

    public Task<bool> SelectionFeedbackAsync(CancellationToken cancellationToken)
    {
        Require(HapticAccess.Selection);
        return InActiveScene((view, _) =>
        {
            using var generator = OperatingSystem.IsIOSVersionAtLeast(17, 5) || OperatingSystem.IsMacCatalystVersionAtLeast(17, 5)
                ? UISelectionFeedbackGenerator.GetFeedbackGenerator(view) : new UISelectionFeedbackGenerator();
            generator.SelectionChanged();
            return true;
        }, cancellationToken);
    }

    internal void Stop()
    {
        observedScene = null;
        RemoveObserver(ref backgroundObserver);
        RemoveObserver(ref disconnectObserver);
        StopPlayer();
        if (engine is { } current)
        {
            engine = null;
            current.Stop(_ => current.Dispose());
        }
    }

    private Task<bool> InActiveScene(Func<UIView, UIWindowScene, bool> work, CancellationToken cancellationToken) => runWithView(view =>
    {
        cancellationToken.ThrowIfCancellationRequested();
        return view?.Window?.WindowScene is { ActivationState: UISceneActivationState.ForegroundActive } scene && work(view, scene);
    });

    private bool Vibrate(UIWindowScene scene, int durationMs, CancellationToken cancellationToken)
    {
        if (observedScene?.Handle != scene.Handle) Stop();
        try
        {
            if (durationMs <= MaximumContinuousDurationMs && CHHapticEngine.GetHardwareCapabilities().SupportsHaptics &&
                TryPlayContinuous(scene, durationMs, cancellationToken)) return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Stop();
            throw;
        }
        catch (Exception error) when (error is ObjCException || error.GetType() == typeof(Exception))
        {
            // A failable Objective-C initializer can surface a nil result as a plain managed exception.
        }

        Stop();
        cancellationToken.ThrowIfCancellationRequested();
        if (Runtime.Arch == Arch.SIMULATOR || UIDevice.CurrentDevice.UserInterfaceIdiom != UIUserInterfaceIdiom.Phone)
            return false;
        SystemSound.Vibrate.PlayAlertSound();
        return true;
    }

    private bool TryPlayContinuous(UIWindowScene scene, int durationMs, CancellationToken cancellationToken)
    {
        StopPlayer();
        if (engine is null)
        {
            var candidate = new CHHapticEngine(out var error);
            if (error is not null)
            {
                candidate.Dispose();
                return false;
            }
            engine = candidate;
            engine.PlaysHapticsOnly = true;
            engine.AutoShutdownEnabled = true;
            observedScene = scene;
            backgroundObserver = NSNotificationCenter.DefaultCenter.AddObserver(UIScene.DidEnterBackgroundNotification, _ => Stop(), scene);
            disconnectObserver = NSNotificationCenter.DefaultCenter.AddObserver(UIScene.DidDisconnectNotification, _ => Stop(), scene);
        }

        // Starting again also covers the engine's automatic idle shutdown or a system reset.
        if (!engine.Start(out _)) return false;
        using var intensity = new CHHapticEventParameter(CHHapticEventParameterId.HapticIntensity, 1);
        using var sharpness = new CHHapticEventParameter(CHHapticEventParameterId.HapticSharpness, 1);
        using var vibration = new CHHapticEvent(CHHapticEventType.HapticContinuous, [intensity, sharpness], 0, durationMs / 1000d);
        using var pattern = new CHHapticPattern([vibration], Array.Empty<CHHapticDynamicParameter>(), out var patternError);
        if (patternError is not null) return false;
        cancellationToken.ThrowIfCancellationRequested();
        player = engine.CreatePlayer(pattern, out var playerError);
        cancellationToken.ThrowIfCancellationRequested();
        return playerError is null && player?.Start(0, out _) == true;
    }

    private void StopPlayer()
    {
        if (player is not { } current) return;
        player = null;
        current.Stop(0, out _);
        current.Dispose();
    }

    private static void RemoveObserver(ref NSObject? observer)
    {
        if (observer is not { } current) return;
        observer = null;
        NSNotificationCenter.DefaultCenter.RemoveObserver(current);
        current.Dispose();
    }

    private void Require(HapticAccess operation)
    {
        if ((access & operation) == 0) throw new HapticsDeniedException();
    }
}
