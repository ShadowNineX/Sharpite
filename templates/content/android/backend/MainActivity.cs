using Android.App;
using Sharpite;
using Sharpite.Android;

[Activity(MainLauncher = true, Exported = true, Theme = "@android:style/Theme.Material.Light.NoActionBar")]
// Template uses a global activity type; its Android manifest binding remains unchanged.
public sealed class MainActivity : SharpiteActivity // sonda-ignore: cs/type-outside-namespace
{
    protected override void ConfigureSharpite(SharpiteBuilder builder) =>
        builder.Expose<IGreeter, Greeter>();
}
