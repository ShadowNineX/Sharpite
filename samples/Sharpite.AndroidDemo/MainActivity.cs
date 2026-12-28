using Android.App;
using Android.Content;
using Android.Content.PM;
using Sharpite;
using Sharpite.Android;
using Sharpite.MobileDemo;

[assembly: UsesPermission(global::Android.Manifest.Permission.Vibrate)]
[assembly: UsesPermission(global::Android.Manifest.Permission.AccessCoarseLocation)]
[assembly: UsesPermission(global::Android.Manifest.Permission.AccessFineLocation)]
[assembly: UsesPermission(global::Android.Manifest.Permission.UseBiometric)]
[assembly: JsEvent<MobileDeepLinkOpened>]

namespace Sharpite.AndroidDemo;

/// <summary>Starts the Android demo and registers its generated bindings.</summary>
[Activity(MainLauncher = true, Exported = true, LaunchMode = LaunchMode.SingleTop,
    Theme = "@android:style/Theme.Material.Light.NoActionBar")]
[IntentFilter([Intent.ActionView], Categories = [Intent.CategoryDefault, Intent.CategoryBrowsable], DataScheme = "sharpite-demo")]
public sealed class MainActivity : SharpiteActivity
{
    /// <inheritdoc />
    protected override void ConfigureSharpite(SharpiteBuilder builder)
    {
        builder.Expose<IGreeter, Greeter>();
        AddHaptics(builder, HapticAccess.All);
        builder.Expose<IHaptics>();
        AddDeepLinks(builder, options => options.AllowScheme("sharpite-demo"));
        builder.Expose<IMobileDeepLinks>();
        AddClipboard(builder, MobileClipboardAccess.All);
        builder.Expose<IMobileClipboard>();
        AddGeolocation(builder, GeolocationAccess.All);
        builder.Expose<IMobileGeolocation>();
        AddBiometrics(builder, BiometricAccess.All);
        builder.Expose<IBiometrics>();
        AddOsInfo(builder, MobileOsInfoAccess.Info);
        builder.Expose<IMobileOsInfo>();
        AddOpener(builder, options => options
            .AllowWebLink("https://example.com/")
            .AllowWebLink("https://example.com/", presentation: MobileUrlPresentation.InAppBrowser));
        builder.Expose<IMobileOpener>();
    }
}
