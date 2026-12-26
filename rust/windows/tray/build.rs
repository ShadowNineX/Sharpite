use std::{env, path::PathBuf};

fn main() {
    println!("cargo:rerun-if-env-changed=NUGET_PACKAGES");
    let cache = env::var_os("NUGET_PACKAGES")
        .map(PathBuf::from)
        .unwrap_or_else(|| {
            PathBuf::from(
                env::var_os("USERPROFILE").expect("USERPROFILE or NUGET_PACKAGES is required"),
            )
            .join(".nuget/packages")
        });
    let winui = cache.join("microsoft.windowsappsdk.winui/2.7.2/metadata");
    let interactive =
        cache.join("microsoft.windowsappsdk.interactiveexperiences/2.7.2/metadata/10.0.18362.0");
    let foundation = cache.join("microsoft.windowsappsdk.foundation/2.7.2/metadata");
    let webview =
        cache.join("microsoft.web.webview2/1.0.3719.77/lib/Microsoft.Web.WebView2.Core.winmd");
    for path in [&winui, &interactive, &foundation, &webview] {
        assert!(
            path.exists(),
            "Missing required WinUI metadata: {}",
            path.display()
        );
        println!("cargo:rerun-if-changed={}", path.display());
    }
    let out = PathBuf::from(env::var_os("OUT_DIR").unwrap()).join("winui.rs");
    let inputs = [winui, interactive, foundation, webview];
    let mut args = vec!["--in".to_owned(), "default".to_owned()];
    args.extend(inputs.iter().map(|p| p.to_string_lossy().into_owned()));
    args.extend([
        "--out".into(),
        out.to_string_lossy().into_owned(),
        "--no-allow".into(),
        "--reference".into(),
        "windows,skip-root,Windows".into(),
        "--filter".into(),
    ]);
    args.extend(
        [
            "Microsoft.UI.Dispatching.DispatcherQueueController",
            "Microsoft.UI.Xaml.Hosting.WindowsXamlManager",
            "Microsoft.UI.Xaml.Hosting.DesktopWindowXamlSource",
            "Microsoft.UI.Xaml.Controls.Grid",
            "Microsoft.UI.Xaml.Controls.MenuFlyout",
            "Microsoft.UI.Xaml.Controls.MenuFlyoutItem",
            "Microsoft.UI.Xaml.Controls.ToggleMenuFlyoutItem",
            "Microsoft.UI.Xaml.Controls.MenuFlyoutSeparator",
            "Microsoft.UI.Xaml.Controls.MenuFlyoutSubItem",
            "Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions",
            "Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode",
            "Microsoft.UI.WindowId",
            "Microsoft.UI.Xaml.FrameworkElement",
            "Microsoft.UI.Xaml.DependencyObject",
            "Microsoft.UI.Xaml.UIElement",
            "Microsoft.UI.Xaml.RoutedEventHandler",
            "Microsoft.UI.Xaml.RoutedEventArgs",
            "Microsoft.UI.Xaml.Controls.MenuFlyoutItemBase",
            "Microsoft.UI.Content.DesktopChildSiteBridge",
            "Microsoft.UI.Content.DesktopSiteBridge",
            "Microsoft.UI.Xaml.Controls.Panel",
            "Microsoft.UI.Xaml.Controls.Control",
            "Microsoft.UI.Xaml.Controls.Primitives.FlyoutBase",
        ]
        .into_iter()
        .map(str::to_owned),
    );
    let _warnings = windows_bindgen::bindgen(args);
}
