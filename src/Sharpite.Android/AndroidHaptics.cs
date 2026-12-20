using Android.Content;
using Android.Content.PM;
using Android.Media;
using Android.OS;
using Android.Views;

namespace Sharpite.Android;

internal sealed class AndroidHaptics(SharpiteActivity activity, HapticAccess access) : IHaptics
{
    public Task<bool> VibrateAsync(int durationMs, CancellationToken cancellationToken)
    {
        Require(HapticAccess.Vibrate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(durationMs);
        return activity.RunHapticsAsync(_ => Vibrate([durationMs], null), cancellationToken);
    }

    public Task<bool> ImpactFeedbackAsync(HapticImpact style, CancellationToken cancellationToken)
    {
        Require(HapticAccess.Impact);
        (long duration, int amplitude) = style switch
        {
            HapticImpact.Light => (12, 72),
            HapticImpact.Medium => (18, 140),
            HapticImpact.Heavy => (28, 230),
            HapticImpact.Soft => (24, 55),
            HapticImpact.Rigid => (9, 255),
            _ => throw new ArgumentOutOfRangeException(nameof(style))
        };
        return activity.RunHapticsAsync(_ => Vibrate([0, duration], [0, amplitude]), cancellationToken);
    }

    public Task<bool> NotificationFeedbackAsync(HapticNotification outcome, CancellationToken cancellationToken)
    {
        Require(HapticAccess.Notification);
        (long[] timings, int[] amplitudes) = outcome switch
        {
            HapticNotification.Success => (new long[] { 0, 12, 34, 18 }, new int[] { 0, 95, 0, 160 }),
            HapticNotification.Warning => (new long[] { 0, 28, 50, 20 }, new int[] { 0, 175, 0, 140 }),
            HapticNotification.Error => (new long[] { 0, 30, 40, 30, 40, 38 }, new int[] { 0, 200, 0, 200, 0, 243 }),
            _ => throw new ArgumentOutOfRangeException(nameof(outcome))
        };
        return activity.RunHapticsAsync(_ => Vibrate(timings, amplitudes), cancellationToken);
    }

    public Task<bool> SelectionFeedbackAsync(CancellationToken cancellationToken)
    {
        Require(HapticAccess.Selection);
        return activity.RunHapticsAsync(view => view.PerformHapticFeedback(FeedbackConstants.ClockTick), cancellationToken);
    }

    private void Require(HapticAccess operation)
    {
        if ((access & operation) == 0) throw new HapticsDeniedException();
    }

    private bool Vibrate(long[] timings, int[]? amplitudes)
    {
        if (activity.CheckSelfPermission(global::Android.Manifest.Permission.Vibrate) != Permission.Granted) return false;
        var vibrator = OperatingSystem.IsAndroidVersionAtLeast(31)
            ? (activity.GetSystemService(Context.VibratorManagerService) as VibratorManager)?.DefaultVibrator
            : activity.GetSystemService(Context.VibratorService) as Vibrator;
        if (vibrator?.HasVibrator != true) return false;

        if (OperatingSystem.IsAndroidVersionAtLeast(26))
        {
            using var effect = amplitudes is null ? VibrationEffect.CreateOneShot(timings[0], VibrationEffect.DefaultAmplitude)
                : VibrationEffect.CreateWaveform(timings, amplitudes, -1);
            if (effect is null) return false;
            if (OperatingSystem.IsAndroidVersionAtLeast(33))
            {
                using var attributes = VibrationAttributes.CreateForUsage((int)VibrationAttributesUsageType.Touch);
                vibrator.Vibrate(effect, attributes);
                return true;
            }
            using var audio = TouchAudioAttributes();
            vibrator.Vibrate(effect, audio);
            return true;
        }

        // API 24 and 25 can play the same timing sequences at the system's default amplitude.
        using var legacy = TouchAudioAttributes();
        if (amplitudes is null) vibrator.Vibrate(timings[0], legacy);
        else vibrator.Vibrate(timings, -1, legacy);
        return true;
    }

    private static AudioAttributes TouchAudioAttributes()
    {
        using var builder = new AudioAttributes.Builder();
        builder.SetUsage(AudioUsageKind.AssistanceSonification);
        return builder.Build() ?? throw new InvalidOperationException("Android could not create touch vibration attributes.");
    }
}
