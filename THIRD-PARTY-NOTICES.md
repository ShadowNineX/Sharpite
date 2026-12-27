# Third-party notices

The MIT license in this repository covers Sharpite's own code. Dependencies and bundled assets retain their respective licenses.

- Rust runtime dependencies are listed in [RUST-NOTICES.txt](RUST-NOTICES.txt).
- The bridge contains [TypeBox](https://github.com/sinclairzx81/typebox) under MIT. Its notice is in the script and under `notices/typebox/` in the framework package.
- The Windows adapter links the [Microsoft WebView2 SDK](https://www.nuget.org/packages/Microsoft.Web.WebView2/1.0.3719.77). See `notices/webview2/` in packages that include the Windows adapter.
- Windows desktop bindings are generated with [Microsoft CsWin32](https://github.com/microsoft/CsWin32). Windows 11 tray menus use the [Windows App SDK](https://github.com/microsoft/WindowsAppSDK) with an installed Windows App Runtime.
- The Razor host embeds the [ASP.NET Core WebView](https://www.nuget.org/packages/Microsoft.AspNetCore.Components.WebView/11.0.1) client from the .NET Foundation and contributors under MIT. Its additional notices ship in `notices/blazor/`.
- The command-line tool and build runner contain [System.CommandLine](https://github.com/dotnet/command-line-api) under MIT. Copyright (c) .NET Foundation and Contributors. The [MIT license terms](LICENSE) apply to this library.
- The command-line tool renders SVG with [Svg.Skia](https://github.com/wieslawsoltes/Svg.Skia) and its related packages under MIT. Svg.Custom is derived from [SVG.NET](https://github.com/svg-net/SVG) under the Microsoft Public License. The CLI and framework packages include the licenses and notices for these dependencies, [ExCSS](https://github.com/TylerBrinks/ExCSS), [SkiaSharp](https://github.com/mono/SkiaSharp) and HarfBuzzSharp under `notices/`.
- The optional Chromium runtime is distributed separately. Keep the matching CEF `LICENSE.txt` and Chromium `CREDITS.html` in the runtime directory.

Third-party packages installed by Bun or NuGet have their own license files. Check the dependencies and assets included by your app before redistributing it.
