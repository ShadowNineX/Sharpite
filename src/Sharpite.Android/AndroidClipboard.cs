using Android.Content;
using Android.OS;

namespace Sharpite.Android;

internal sealed class AndroidClipboard(SharpiteActivity activity, MobileClipboardAccess access) : MobileClipboard(access)
{
    // Leave room for the ClipData parcel and other work in Android's shared Binder buffer.
    private const int MaximumTextLength = 256 * 1024;
    private const string SensitiveExtra = "android.content.extra.IS_SENSITIVE";

    protected override Task<T> InvokeAsync<T>(Func<T> work) => activity.RunClipboardAsync(work);

    protected override string? ReadText()
    {
        using var clip = Clipboard.PrimaryClip;
        if (clip is null || clip.ItemCount == 0) return null;
        using var item = clip.GetItemAt(0);
        return item?.Text;
    }

    protected override void WriteText(string text, bool sensitive)
    {
        if (text.Length > MaximumTextLength)
            throw new ArgumentException("Android clipboard text is limited to 262144 UTF-16 code units.", nameof(text));
        using var clip = ClipData.NewPlainText("Text", text) ?? throw new MobileClipboardUnavailableException();
        if (sensitive)
        {
            using var description = clip.Description ?? throw new MobileClipboardUnavailableException();
            using var extras = new PersistableBundle();
            extras.PutBoolean(SensitiveExtra, true);
            description.Extras = extras;
        }
        Clipboard.PrimaryClip = clip;
    }

    protected override void Clear()
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(28)) Clipboard.ClearPrimaryClip();
        else WriteText(string.Empty, sensitive: false);
    }

    private ClipboardManager Clipboard => activity.GetSystemService(Context.ClipboardService) as ClipboardManager
        ?? throw new MobileClipboardUnavailableException();
}
