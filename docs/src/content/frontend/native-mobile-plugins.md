# Use native mobile plugins

A Sharpite Android activity or iOS scene can call a native SDK through a .NET binding project. Your C# facade chooses the operations and callbacks available to the packaged local page. Sharpite generates the JavaScript client from that facade and delivers explicit typed events back to the page.

## Choose the boundary

1. Add the vendor SDK to a platform binding project and reference that project from the mobile app. Prefer a vendor-maintained .NET binding when one is available.
2. Wrap the SDK in a C# service with app-specific inputs and results. Register it in `ConfigureSharpite` on your `SharpiteActivity` or `SharpiteViewController`. Call `builder.Expose<T>()` for the interface you want to make available to the local page.
3. Give time-sensitive results a cancellation path and release native listeners with their owner. Expose a callback to JavaScript by defining an `IEvent` payload, registering it with `[assembly: JsEvent<T>]`, and sending it through the owner's `EmitAsync`. [Binding services](bindings.md#choose-between-jsfunction-and-expose) · [Limit calls into C#](../getting-started/security.md#limit-calls-into-c).

## Bind a Java or Kotlin SDK on Android

Create a .NET Android Java binding library for a vendor JAR or AAR, and reference the binding project from your Android app.

```sh
dotnet new android-bindinglib -n Vendor.Android.Binding
```

In the binding project, reference the vendor archive. If the file is already inside the project directory and picked up by the SDK, use `Update` to change its metadata.

```xml
<ItemGroup>
  <AndroidLibrary Include="../vendor/VendorSdk.aar" />
</ItemGroup>
```

The Android SDK generates managed wrappers for the Java-visible public API. If a Kotlin library uses types or signatures that are awkward to bind, add a small wrapper that exposes ordinary Java-callable methods and listener interfaces. Resolve the archive's dependencies from its POM or vendor build configuration, including a matching Kotlin runtime when required. An `AndroidLibrary` item with `Bind="false"` packages a dependency whose API your C# code does not call directly. [Bind a Java library](https://learn.microsoft.com/en-us/dotnet/android/binding-libs/binding-java-libs/binding-java-library) · [Android build items](https://learn.microsoft.com/en-us/dotnet/android/building-apps/build-items#androidlibrary).

If you own the native source, the binding project can build a Gradle library module and bind its resulting AAR in the same build. [Build a Gradle library from .NET](https://learn.microsoft.com/en-us/dotnet/android/binding-libs/advanced-concepts/native-library-interop).

```xml
<ItemGroup>
  <AndroidGradleProject Include="../native/build.gradle.kts" ModuleName="vendorwrapper" />
</ItemGroup>
```

### Try the Android sample

The Android sample builds and packages a Java JAR or a Kotlin AAR. Its binding project takes one archive at a time through the `NativePluginArchive` property. The page calls `nativePlugin.calculate(21)` to get a result from native code. It calls `nativePlugin.scheduleNotice()` and listens for `events.nativePluginNotice.on(...)` to receive a separate notice. [Android sample](../../../../samples/Sharpite.AndroidNativePluginDemo) · [Android binding project](../../../../samples/Sharpite.AndroidNativePluginDemo/binding/Sharpite.AndroidNativePluginDemo.Binding.csproj).

The facade wraps the bound `ICompletion` listener in a task. It retains each listener until the native result arrives or the activity stops the plugin and removes its queued callbacks. Canceling the caller's task only cancels the managed wait. The native peer stays alive until it can be released safely. The notice uses a typed payload that the app registers for binding generation.

```csharp
[assembly: JsEvent<NativePluginNotice>]

public sealed record NativePluginNotice(string Message) : IEvent;
```

From the repository root, build the Java fixture on a machine with the .NET Android workload, a JDK selected by `JAVA_HOME` and an Android SDK selected by `ANDROID_HOME`.

```powershell
pwsh ./eng/test-android-native-plugin.ps1 -AndroidSdk $env:ANDROID_HOME -Plugin Java
```

The runner prints the APK path. Add `-Serial emulator-5554 -ExpectedAvd MyTestAvd` with the console serial and name of a running disposable emulator to install the APK and check the page for the expected calculation and event. Use `-AdbSdk` if ADB is installed in a separate SDK and `-AdbServerPort` if its server listens on a different port. Set `-Runtime android-arm64` for an ARM64 emulator. Repeat with `-Configuration Release` to exercise the packaged release build. [Android fixture runner](../../../../eng/test-android-native-plugin.ps1).

For the Kotlin AAR, set `$compilerClasspath` to the complete Kotlin compiler classpath string for your host and `$stdlibJar` to the matching standard-library JAR. Use `-Plugin Kotlin` for the Kotlin fixture or `-Plugin Both` to build both APKs.

```powershell
pwsh ./eng/test-android-native-plugin.ps1 -AndroidSdk $env:ANDROID_HOME -Plugin Both `
  -KotlinClasspath $compilerClasspath -KotlinStdlib $stdlibJar
```

An emulator run reports `PASS: java callback and native event` or `PASS: kotlin callback and native event` after the frontend receives both the calculation and the separate notice. Both release APKs passed on an isolated Android 17 API 37 x64 emulator with System WebView 145.0.7632.218. The Java JAR returned `java:42` and emitted `java:plugin-signal`. The Kotlin 2.4.0 AAR returned `kotlin:42` and emitted `kotlin:plugin-signal`.

## Bind a Swift or Objective-C SDK on iOS

An iOS binding project describes the SDK's Objective-C-visible methods, types and delegate protocols in an API definition. Bind an Objective-C SDK directly when its public API fits your app. For a Swift SDK, bind its Objective-C-compatible surface or provide a Swift wrapper that exposes the methods and delegate you need. Use the vendor headers or generated Objective-C interface to keep the C# binding's selectors and types in sync.

For an XCFramework whose slices are frameworks, the binding project can reference the framework archive directly.

```xml
<PropertyGroup>
  <TargetFramework>net11.0-ios</TargetFramework>
  <IsBindingProject>true</IsBindingProject>
</PropertyGroup>
<ItemGroup>
  <ObjcBindingApiDefinition Include="ApiDefinition.cs" />
  <NativeReference Include="../vendor/VendorSdk.xcframework" Kind="Framework" />
</ItemGroup>
```

Use the binding reference from your iOS app. Match the XCFramework slices to the device and simulator architectures you build. Include any frameworks, resources or linker settings required by the vendor SDK. If you own the native source, `XcodeProject` can build the framework as part of the binding build. [Native library interop](https://learn.microsoft.com/en-us/dotnet/communitytoolkit/maui/native-library-interop/) · [.NET for iOS build items](https://learn.microsoft.com/en-us/dotnet/ios/building-apps/build-items).

### Try the iOS sample

The iOS sample builds an XCFramework from a Swift project in Xcode and binds its Objective-C-compatible `SPGreetingPlugin` class and `SPGreetingPluginDelegate` protocol. The app sets `LinkWithSwiftSystemLibraries` to `true` so the native linker can find Swift's system libraries. The generated `nativeGreeting.greet` method calls Swift and returns its result to JavaScript. The Swift delegate callback reaches the scene's C# service and is forwarded to `events.nativeGreetingReceived.on(...)`. The facade retains the weak delegate's managed peer and clears the native delegate slot before releasing the plugin. [iOS sample](../../../../samples/Sharpite.iOSNativePluginDemo) · [iOS binding project](../../../../samples/Sharpite.iOSNativePluginDemo/Binding/Sharpite.iOSNativePluginDemo.Binding.csproj) · [Swift linker settings](https://learn.microsoft.com/en-us/dotnet/ios/building-apps/build-properties#linkwithswiftsystemlibraries).

Run the simulator fixture on macOS with the .NET iOS workload, a compatible Xcode and a booted iOS simulator. Install the repository's frontend dependencies first.

```sh
bun install --cwd web --frozen-lockfile
xcrun simctl list devices booted
sh eng/test-ios-native-plugin.sh <booted-ios-simulator-udid>
```

The runner builds and installs the release app, checks that the framework is inside the app bundle, and looks for `PASS: iOS Swift plugin returned and emitted a delegate event` in the simulator console. [iOS fixture runner](../../../../eng/test-ios-native-plugin.sh).

A managed check compiled the sample's C# facade and Sharpite host against the Microsoft.iOS 27.2 reference assembly with a stub for the expected native binding. It verified generation of `nativeGreeting` and `nativeGreetingReceived`. The Swift source, shared Xcode scheme and simulator runner passed structural or syntax checks. Building the XCFramework with Xcode and exercising the native calls on iOS still need verification.

## Keep native callbacks tied to their owner

Keep the Java listener or Objective-C delegate reachable for as long as native code can call it. A weak native delegate becomes unavailable when its managed peer is collected. Register the listener before invoking the SDK and handle the command result and native events independently.

Use the platform's required thread when invoking SDK methods or updating native UI. On Android, release listeners and cancel activity-owned work when the activity is destroyed. If a library requires foreground use, start and stop its work when the activity resumes and pauses. On iOS, clear the delegate and stop scene-owned SDK work when the scene disconnects, then await the view controller's `StopAsync()`. Guard callbacks that can arrive during shutdown so a retired owner cannot forward events. Subscribe to generated JavaScript events before starting work and remove the subscription when the page component is disposed. [Respond to activity lifecycle events](https://developer.android.com/guide/components/activities/activity-lifecycle) · [Manage your app's life cycle](https://developer.apple.com/documentation/uikit/managing-your-app-s-life-cycle) · [Manage subscriptions](bindings.md#manage-subscriptions).

## Build and test in CI

Use the same mobile .NET SDK, vendor archive version and platform toolchain for development and CI. The Android worker needs a JDK, an Android SDK and the .NET Android workload. A macOS worker needs Xcode, the .NET iOS workload and a simulator runtime for the native smoke test. Keep the fixture libraries and vendor binaries as build inputs and test the packaged app, including release builds with trimming enabled. [iOS qualification workflow](../../../../.github/workflows/qualify-ios.yml).

Exercise both directions with independent assertions. Check that the generated frontend method returns a value computed by the native library and that the native listener or delegate delivers a typed callback through the generated event. Tear down the activity or scene, open a fresh one, and verify that the callback is delivered only by the active owner. A compile against platform reference assemblies checks method signatures and generated bindings. The emulator, simulator or device test is what checks native linking, packaging and event delivery.
