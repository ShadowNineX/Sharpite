using Foundation;
using Microsoft.Extensions.DependencyInjection;
using Sharpite.iOS;
using UIKit;

Sharpite.iOSNativePluginDemo.PluginSmoke.Enabled = args.Contains("--sharpite-smoke", StringComparer.Ordinal);
UIApplication.Main(args, null, typeof(Sharpite.iOSNativePluginDemo.AppDelegate));

namespace Sharpite.iOSNativePluginDemo
{
    /// <summary>Configures the UIKit scene that hosts the Swift plugin sample.</summary>
    [Register(nameof(AppDelegate))]
    public sealed class AppDelegate : UIApplicationDelegate
    {
        /// <inheritdoc />
        public override UISceneConfiguration GetConfiguration(UIApplication application, UISceneSession session,
            UISceneConnectionOptions options) => new("Sharpite Native Plugin", session.Role)
            {
                DelegateType = typeof(SceneDelegate)
            };
    }

    /// <summary>Owns the window and plugin host for the lifetime of a scene.</summary>
    [Register(nameof(SceneDelegate))]
    public sealed class SceneDelegate : UIWindowSceneDelegate
    {
        private DemoController? controller;

        /// <inheritdoc />
        public override UIWindow? Window { get; set; }

        /// <inheritdoc />
        public override void WillConnect(UIScene scene, UISceneSession session, UISceneConnectionOptions options)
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
            try { await previous.DisconnectAsync(); }
            catch (Exception error) { Console.Error.WriteLine(error); }
            finally { previous.Dispose(); }
        }
    }

    internal sealed class DemoController : SharpiteViewController
    {
        private NativeGreetingService? greeting;

        protected override void ConfigureSharpite(SharpiteBuilder builder)
        {
            greeting = new NativeGreetingService(BeginInvokeOnMainThread, EmitAsync);
            builder.Services.AddSingleton<INativeGreeting>(greeting);
            builder.Expose<INativeGreeting>();
        }

        internal async Task DisconnectAsync()
        {
            try { greeting?.Dispose(); }
            finally { await StopAsync(); }
        }
    }

    /// <summary>Reports the simulator result after the frontend receives both native responses.</summary>
    public static class PluginSmoke
    {
        internal static bool Enabled { private get; set; }

        /// <summary>Returns whether the app was launched for the simulator smoke test.</summary>
        [JsFunction]
        public static bool IsPluginSmokeEnabled() => Enabled;

        /// <summary>Reports the return value and the separately delivered native delegate event.</summary>
        [JsFunction]
        public static void ReportPluginSmoke(string? greeting, string? callback)
        {
            if (Enabled)
                Console.WriteLine(greeting == "Swift says hello, Simulator!" && callback == "Swift delegate: Simulator"
                    ? "PASS: iOS Swift plugin returned and emitted a delegate event"
                    : "FAIL: iOS Swift plugin did not return and emit the expected values");
        }
    }
}
