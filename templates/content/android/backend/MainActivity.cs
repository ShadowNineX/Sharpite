using Android.App;
using Sharpite;
using Sharpite.Android;

[Activity(MainLauncher = true, Exported = true, Theme = "@android:style/Theme.Material.Light.NoActionBar")]
public sealed class MainActivity : SharpiteActivity
{
    protected override void ConfigureSharpite(SharpiteBuilder builder) =>
        builder.Expose<IGreeter, Greeter>();
}
