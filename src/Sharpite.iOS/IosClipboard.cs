using Foundation;
using UIKit;

namespace Sharpite.iOS;

internal sealed class IosClipboard(SharpiteViewController controller, MobileClipboardAccess access) : MobileClipboard(access)
{
    protected override Task<T> InvokeAsync<T>(Func<T> work) => controller.RunClipboardAsync(work);

    protected override string? ReadText()
    {
        var pasteboard = UIPasteboard.General;
        return pasteboard.HasStrings ? pasteboard.String : null;
    }

    protected override void WriteText(string text, bool sensitive)
    {
        var pasteboard = UIPasteboard.General;
        if (!sensitive)
        {
            pasteboard.String = text;
            return;
        }

        using var type = new NSString("public.utf8-plain-text");
        using var value = new NSString(text);
        using var item = new NSDictionary<NSString, NSObject>(type, value);
        pasteboard.SetItems([item], new UIPasteboardOptions { LocalOnly = true });
    }

    protected override void Clear() => UIPasteboard.General.SetItems([], new UIPasteboardOptions { LocalOnly = true });
}
