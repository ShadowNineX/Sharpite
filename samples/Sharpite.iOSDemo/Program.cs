using Foundation;
using Sharpite.iOS;
using Sharpite.MobileDemo;
using UIKit;

Sharpite.iOSDemo.SimulatorSmoke.Enabled = args.Contains("--sharpite-smoke", StringComparer.Ordinal);
UIApplication.Main(args, null, typeof(Sharpite.iOSDemo.AppDelegate));

namespace Sharpite.iOSDemo
{
    /// <summary>Configures the UIKit scene that hosts the sample.</summary>
    [Register(nameof(AppDelegate))]
    public sealed class AppDelegate : UIApplicationDelegate
    {
        /// <inheritdoc />
        public override UISceneConfiguration GetConfiguration(UIApplication application, UISceneSession connectingSceneSession,
            UISceneConnectionOptions options) => new("Sharpite", connectingSceneSession.Role)
            {
                DelegateType = typeof(SceneDelegate)
            };
    }

    /// <summary>Owns the window and its Sharpite controller while the scene is connected.</summary>
    [Register(nameof(SceneDelegate))]
    public sealed class SceneDelegate : UIWindowSceneDelegate
    {
        private DemoController? controller;

        /// <inheritdoc />
        public override UIWindow? Window { get; set; }

        /// <inheritdoc />
        public override void WillConnect(UIScene scene, UISceneSession session, UISceneConnectionOptions connectionOptions)
        {
            if (scene is not UIWindowScene windowScene) return;
            controller = new DemoController();
            Window = new UIWindow(windowScene) { RootViewController = controller };
            Window.MakeKeyAndVisible();
        }

        /// <inheritdoc />
        public override async void DidDisconnect(UIScene scene)
        {
            var previous = controller;
            var window = Window;
            controller = null;
            Window = null;
            if (window is not null)
            {
                window.Hidden = true;
                window.RootViewController = null;
                window.Dispose();
            }
            if (previous is null) return;
            try { await previous.StopAsync(); }
            catch (Exception error) { Console.Error.WriteLine(error); }
            finally { previous.Dispose(); }
        }
    }

    internal sealed class DemoController : SharpiteViewController
    {
        protected override void ConfigureSharpite(SharpiteBuilder builder)
        {
            builder.Expose<IGreeter, Greeter>();
            AddHaptics(builder, HapticAccess.All);
            builder.Expose<IHaptics>();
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

    /// <summary>Reports the simulator smoke result through the sample's generated bindings.</summary>
    public static class SimulatorSmoke
    {
        internal static bool Enabled { private get; set; }

        /// <summary>Returns whether the app was launched for the simulator smoke test.</summary>
        [JsFunction]
        public static bool IsSimulatorSmokeEnabled() => Enabled;

        /// <summary>Reports the greeting that reached the WebView after the C# round trip.</summary>
        [JsFunction]
        public static void ReportSimulatorGreeting(string greeting)
        {
            if (Enabled)
                Console.WriteLine(greeting == "Hello, Simulator!" ? "PASS: iOS WebView reached C#" : "FAIL: Unexpected iOS greeting");
        }
    }
}
