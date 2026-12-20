using Android.App;
using Microsoft.Extensions.DependencyInjection;
using Sharpite;
using Sharpite.Android;
using Sharpite.AndroidNativePluginDemo;

[assembly: JsEvent<NativePluginNotice>]

namespace Sharpite.AndroidNativePluginDemo;

/// <summary>Hosts a Sharpite page with an explicitly exported native plugin.</summary>
[Activity(MainLauncher = true, Exported = true, Theme = "@android:style/Theme.Material.Light.NoActionBar")]
public sealed class MainActivity : SharpiteActivity
{
    private NativePlugin? plugin;

    /// <inheritdoc />
    protected override void ConfigureSharpite(SharpiteBuilder builder)
    {
        plugin = new NativePlugin(EmitAsync);
        builder.Services.AddSingleton<INativePlugin>(plugin);
        builder.Expose<INativePlugin>();
    }

    /// <inheritdoc />
    protected override void OnDestroy()
    {
        try { plugin?.Dispose(); }
        finally { base.OnDestroy(); }
    }
}
