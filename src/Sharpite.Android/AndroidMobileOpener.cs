using Android.Content;
using Android.Content.PM;
using Android.OS;
using AndroidUri = Android.Net.Uri;

namespace Sharpite.Android;

internal sealed class AndroidMobileOpener(SharpiteActivity activity, MobileOpenerOptions options) : MobileOpener(options)
{
    private const string CustomTabsServiceAction = "android.support.customtabs.action.CustomTabsService";
    private const string CustomTabsSessionExtra = "android.support.customtabs.extra.SESSION";

    protected override Task OpenCoreAsync(Uri uri, MobileUrlPresentation presentation, CancellationToken cancellationToken) =>
        activity.OnUiThread(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!activity.CanOpenUrl) throw new MobileOpenerUnavailableException();
            using var target = AndroidUri.Parse(uri.AbsoluteUri) ?? throw new MobileOpenerUnavailableException();
            using var intent = new Intent(Intent.ActionView, target);
            try
            {
                if (presentation == MobileUrlPresentation.InAppBrowser)
                {
                    var browser = FindCustomTabsBrowser() ?? throw new MobileOpenerUnavailableException();
                    intent.SetPackage(browser);
                    intent.AddCategory(Intent.CategoryBrowsable);
                    // CustomTabsIntent uses a null session binder for an unbound Custom Tab.
                    using var extras = new Bundle();
                    extras.PutBinder(CustomTabsSessionExtra, null);
                    intent.PutExtras(extras);
                }
                cancellationToken.ThrowIfCancellationRequested();
                activity.StartActivity(intent);
            }
            catch (ActivityNotFoundException) { throw new MobileOpenerUnavailableException(); }
            catch (Java.Lang.SecurityException) { throw new MobileOpenerUnavailableException(); }
            return Task.FromResult(true);
        });

    private string? FindCustomTabsBrowser()
    {
        if (activity.PackageManager is not { } packages) return null;
        // Discover browsers using a generic HTTPS intent, independent of the requested URL's app links.
        using var genericUrl = AndroidUri.Parse("https://");
        using var browse = new Intent(Intent.ActionView, genericUrl);
        browse.AddCategory(Intent.CategoryBrowsable);
        using var service = new Intent(CustomTabsServiceAction);

        var preferred = packages.ResolveActivity(browse, PackageInfoFlags.MatchDefaultOnly)?.ActivityInfo?.PackageName;
        if (SupportsCustomTabs(preferred)) return preferred;
        foreach (var handler in packages.QueryIntentActivities(browse, PackageInfoFlags.MatchDefaultOnly) ?? [])
        {
            var candidate = handler.ActivityInfo?.PackageName;
            if (candidate != preferred && SupportsCustomTabs(candidate)) return candidate;
        }
        return null;

        bool SupportsCustomTabs(string? name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            service.SetPackage(name);
            return packages.ResolveService(service, (PackageInfoFlags)0)?.ServiceInfo is { Exported: true };
        }
    }
}
