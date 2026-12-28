using Foundation;
using SafariServices;
using UIKit;

namespace Sharpite.iOS;

internal sealed class IosMobileOpener(SharpiteViewController controller, MobileOpenerOptions options) : MobileOpener(options)
{
    private SFSafariViewController? browser;

    protected override async Task OpenCoreAsync(Uri uri, MobileUrlPresentation presentation, CancellationToken cancellationToken)
    {
        var opened = await controller.RunOpenerAsync(async scene =>
        {
            using var target = new NSUrl(uri.AbsoluteUri);
            cancellationToken.ThrowIfCancellationRequested();
            return presentation == MobileUrlPresentation.InAppBrowser
                ? PresentSafari(target) : await scene.OpenUrlAsync(target, null).ConfigureAwait(false);
        }, cancellationToken).WaitAsync(cancellationToken).ConfigureAwait(false);
        if (!opened) throw new MobileOpenerUnavailableException();
    }

    private bool PresentSafari(NSUrl target)
    {
        if (controller.PresentedViewController is not null) return false;
        Stop(); // Release the previous controller after the user dismissed it.
        var next = browser = new SFSafariViewController(target);
        try
        {
            controller.PresentViewController(next, animated: true, null);
            if (next.PresentingViewController is not null) return true;
            Stop();
            return false;
        }
        catch
        {
            Stop();
            throw;
        }
    }

    internal void Stop()
    {
        if (browser is not { } current) return;
        browser = null;
        if (current.PresentingViewController is not null)
            current.DismissViewController(animated: false, current.Dispose);
        else current.Dispose();
    }
}
