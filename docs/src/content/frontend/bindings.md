# Call between C# and JavaScript

Sharpite generates a JavaScript client and TypeScript declarations from your C# exports. Use a method for an operation, a request when C# needs an answer from a page, and an event to notify subscribers.

## Choose between JsFunction and Expose

Start with **`[JsFunction]`** for a standalone operation. Choose **`.Expose<IGreeter, Greeter>()`** when several methods belong together or the implementation needs constructor dependencies. Both generate [typed results](#return-typed-values) and support [declared errors](#handle-a-declared-error).

| What you have | What to use in C# | Call from JavaScript or TypeScript |
| --- | --- | --- |
| A public static helper | Put `[JsFunction]` on `Greet`. No registration is needed. | `await greet(name)` |
| A new service | Use `.Expose<IGreeter, Greeter>()` to register and expose it. | `await greeter.greet(name)` |
| A service already registered with dependency injection (DI) | Use `.Expose<IGreeter>()` to keep your [factory and lifetime](../getting-started/development.md#choose-the-service-lifetime). | `await greeter.greet(name)` |

**Use one approach per operation.** Exposing `IGreeter` groups its public instance methods under `greeter`. Adding `[JsFunction]` to `IGreeter.Greet` also exports a top-level `greet`. If you use `[JsFunction]` on an instance method, register the method's declaring type with DI so Sharpite can resolve it.

Keep internal helpers off the interface. Use `[JsIgnore]` on an interface method to omit it, `[JsName("welcome")]` on a method to rename it, or `[JsName("greetings")]` on the interface to rename the group. Registering a service in `builder.Services` alone keeps it [private to C#](../getting-started/security.md#limit-calls-into-c).

## Import the client

The [HTML starter](../getting-started/index.md#follow-the-call) imports `greet` from `/sharpite/bindings.js`. For Vite, React, Vue and Svelte, import the same function from the virtual module.

```ts
import { greet } from '@sharpite/bindings';

const message = await greet('Alex');
```

After you [switch the starter to a service](../getting-started/development.md#register-a-service), import the group and call its method instead.

```ts
import { greeter } from '@sharpite/bindings';

const message = await greeter.greet('Alex');
```

For a client you can import by relative path, [export the bindings to a directory](../reference/tooling.md#export-bindings-to-a-directory).

## Android haptic feedback

In a `SharpiteActivity` derived class, register the Android haptic service and expose its contract to the packaged local page. Combine the operations that the activity needs.

```csharp
protected override void ConfigureSharpite(SharpiteBuilder builder)
{
    AddHaptics(builder, HapticAccess.Impact | HapticAccess.Selection);
    builder.Expose<IHaptics>();
}
```

```ts
import { haptics } from '/sharpite/bindings.js';

await haptics.impactFeedback('light');
await haptics.selectionFeedback();
```

`impactFeedback()` accepts `light`, `medium`, `heavy`, `soft`, or `rigid` and defaults to `medium`. `notificationFeedback()` accepts `success`, `warning`, or `error` and defaults to `success`. `vibrate(durationMs)` accepts a positive integer duration in milliseconds. Use `HapticAccess.Notification` and `HapticAccess.Vibrate` to grant those operations.

Android requires `android.permission.VIBRATE` in the app manifest for impact, notification and timed vibration. Those calls return `false` if the device has no vibrator or the manifest permission is missing. Selection feedback uses Android's view feedback API and returns its submission result. All four calls return `false` while the activity is paused. An ungranted operation throws the declared `HapticsDeniedException` with code `haptics_denied`. Device hardware and system settings determine what the user feels. [Android haptics APIs](https://developer.android.com/develop/ui/views/haptics/haptics-apis).

## iOS haptic feedback

In a `SharpiteViewController` derived class, use the same `AddHaptics` and `Expose<IHaptics>()` registration as on Android. Grant the effects your page uses. iOS requires no haptics entry in `Info.plist`.

```csharp
protected override void ConfigureSharpite(SharpiteBuilder builder)
{
    AddHaptics(builder, HapticAccess.Impact | HapticAccess.Notification
        | HapticAccess.Selection | HapticAccess.Vibrate);
    builder.Expose<IHaptics>();
}
```

The generated `haptics` service uses UIKit for the five impact styles, three notification outcomes and selection feedback. Calls require an active foreground scene. `true` from a UIKit call means the event was submitted to iOS. The device and system settings determine whether an effect plays. [Apple feedback generators](https://developer.apple.com/documentation/uikit/uifeedbackgenerator) · [Playing haptic feedback](https://developer.apple.com/documentation/applepencil/playing-haptic-feedback-in-your-app).

`vibrate(durationMs)` uses Core Haptics for requests up to 30,000 milliseconds. If timed playback is unavailable or the request is longer than 30,000 milliseconds, a physical iPhone can submit one system alert vibration with a system-controlled duration. The call returns `false` when neither path can run. Starting another timed vibration replaces the previous one. Backgrounding or detaching the scene stops an active Core Haptics vibration. Missing grants reject with `haptics_denied`. [Core Haptics continuous events](https://developer.apple.com/documentation/corehaptics/chhapticevent/eventtype/hapticcontinuous).

## Mobile operating system information

In an Android `SharpiteActivity` or iOS `SharpiteViewController`, register the local OS information service and grant the fields your packaged page needs. This example allows general system details.

```csharp
protected override void ConfigureSharpite(SharpiteBuilder builder)
{
    AddOsInfo(builder, MobileOsInfoAccess.Info);
    builder.Expose<IMobileOsInfo>();
}
```

```ts
import { mobileOsInfo } from '/sharpite/bindings.js';

const { platform, version, architecture } = await mobileOsInfo.getInfo();
console.log(`${platform} ${version} (${architecture})`);
```

`getInfo()` returns the same fields as desktop OS information. `platform` is `android` or `ios`, `family` is `unix` and `architecture` uses .NET labels such as `x64` and `arm64`. `version` reports the OS release, such as Android `17`, and uses `unknown` when the release is unavailable. `locale` is the current .NET culture's language tag or `null` for the invariant culture. `newLine` is `\n` and `executableExtension` is an empty string on both mobile platforms. [Desktop API reference](../desktop/desktop-api.md#api-reference).

Grant `MobileOsInfoAccess.HostName` independently when the page needs `getHostName()`. That call returns the local name the OS provides, which can be generic or `null`. Both methods reject with `mobile_os_info_denied` when their grant is absent.

## Mobile clipboard

In an Android `SharpiteActivity` or iOS `SharpiteViewController`, grant the operations the app needs with `AddClipboard`. Call `Expose<IMobileClipboard>()` to make the service available to the packaged local page. This example gives the page copy and paste access for plain text.

```csharp
protected override void ConfigureSharpite(SharpiteBuilder builder)
{
    AddClipboard(builder, MobileClipboardAccess.WriteText | MobileClipboardAccess.ReadText);
    builder.Expose<IMobileClipboard>();
}
```

```js
import { mobileClipboard } from '/sharpite/bindings.js';

async function copyText() {
  await mobileClipboard.writeText('Copied from Sharpite');
}

function pasteText() {
  return mobileClipboard.readText();
}
```

| Grant | JavaScript call | Behavior |
| --- | --- | --- |
| `ReadText` | `readText()` | Reads the first item's plain text, or returns `null` when plain text is unavailable. |
| `WriteText` | `writeText(text)` | Replaces the clipboard with plain text. |
| `WriteSensitiveText` | `writeSensitiveText(text)` | Marks the Android preview as sensitive or keeps the iOS item on the current device. |
| `Clear` | `clear()` | Removes the current clipboard contents. On Android API 24 to 27, clearing writes an empty string. |

Call `readText()` from an explicit paste or read action. Android may show a clipboard access notice, and iOS may prompt the user for paste permission. Calls require a resumed, focused Android activity or a foreground-active iOS scene. The promise rejects with `clipboard_denied` when the grant is missing and `clipboard_unavailable` when the host is inactive or its clipboard service is unavailable. [Android copy and paste](https://developer.android.com/develop/ui/views/touch-and-input/copy-paste) · [iOS paste permission](https://developer.apple.com/documentation/uikit/uipastecontrol).

Other apps can still paste sensitive text under the platform's clipboard rules. Sharpite caps Android writes at 262,144 UTF-16 code units to leave space in the system Binder buffer. [Android sensitive clipboard marker](https://developer.android.com/privacy-and-security/risks/secure-clipboard-handling) · [iOS pasteboard options](https://developer.apple.com/documentation/uikit/uipasteboard).

## Mobile geolocation

Use the system location service from a foreground Android activity or iOS scene. In `ConfigureSharpite`, register the grants your page needs and expose the service to the packaged local frontend.

```csharp
protected override void ConfigureSharpite(SharpiteBuilder builder)
{
    AddGeolocation(builder, GeolocationAccess.CheckPermission
        | GeolocationAccess.RequestPermission | GeolocationAccess.Read);
    builder.Expose<IMobileGeolocation>();
}
```

| Grant | JavaScript call | Behavior |
| --- | --- | --- |
| `CheckPermission` | `checkPermissions()` | Reports the current foreground permission status. |
| `RequestPermission` | `requestPermissions(precise?)` | Asks the OS for foreground location access from an active host. |
| `Read` | `getCurrentPosition(options?)` | Reads one location fix under the existing permission. |
| `Watch` | `watchPosition(options?)` | Streams location fixes under the existing permission. |

The permission calls report `notGranted`, `approximate`, `precise`, or `unavailable`. Call `requestPermissions()` when the user asks for a location-dependent feature. Reads and watches use the current OS permission and leave prompting to the explicit request. The grant for one-shot reads is separate from the grant for watches. A missing Sharpite grant or an OS denial on a location read fails with `geolocation_denied`. An inactive host or unavailable location provider can fail with `geolocation_unavailable`. If an acceptable fix misses the deadline, the read or watch fails with `geolocation_timeout`.

```js
import { mobileGeolocation } from '/sharpite/bindings.js';

async function locate() {
  const permission = await mobileGeolocation.requestPermissions();
  if (permission === 'approximate' || permission === 'precise') {
    return await mobileGeolocation.getCurrentPosition();
  }
  return null;
}
```

### Configure the platform permission

On Android, declare `android.permission.ACCESS_COARSE_LOCATION` for approximate access. Include `android.permission.ACCESS_FINE_LOCATION` alongside it if the app requests precise location. The default `requestPermissions()` asks for approximate access. Pass `true` to request both permissions from the focused, resumed activity. On API 31 and later, the user can choose approximate access when asked for precise location. Turning off location services leaves the Android permission grant in place and makes position reads and watches unavailable. [Request Android location access](https://developer.android.com/develop/sensors-and-location/location/permissions/runtime).

```xml
<uses-permission android:name="android.permission.ACCESS_COARSE_LOCATION" />
<uses-permission android:name="android.permission.ACCESS_FINE_LOCATION" />
```

On iOS, set `NSLocationWhenInUseUsageDescription` in the app's `Info.plist`. Both values of the request's `precise` argument use the platform's When In Use authorization. The user's Precise Location choice determines whether the app receives approximate or precise access. Use system settings to change existing authorization. [Request permission in Core Location](https://developer.apple.com/documentation/corelocation/cllocationmanager/requestwheninuseauthorization%28%29) · [Core Location accuracy authorization](https://developer.apple.com/documentation/corelocation/claccuracyauthorization).

```xml
<key>NSLocationWhenInUseUsageDescription</key>
<string>Show your current location on the map when you ask.</string>
```

### Read and watch positions

Pass `enableHighAccuracy` to prefer the high-accuracy provider when the OS has granted precise access. `timeoutMilliseconds` sets the wait for each fix and accepts integers from 1 to 29,000. It defaults to 10,000. `maximumAgeMilliseconds` sets how old a cached fix may be at startup. Its default of zero requires a fresh fix.

A position has `latitude` and `longitude` in decimal degrees, horizontal `accuracy` in meters, and a numeric `timestamp` in Unix milliseconds. When available, `altitude` and `altitudeAccuracy` are in meters, `heading` is in degrees clockwise from north, and `speed` is in meters per second.

Grant `Watch` for features that need continuous updates in the foreground. Consume the async iterator with `for await`. Break out of the loop or call `await positions.return?.()` on the iterator when its UI closes. Backgrounding or retiring the page ends the watch. Start a new watch when the active page needs updates again. The bridge's 30-second stream inactivity limit still applies. [Stream lifetime](#stream-results).

## Mobile biometrics

Use the system authentication prompt from an Android `SharpiteActivity` or iOS `SharpiteViewController`. In `ConfigureSharpite`, register the grants your app needs and expose the service to its packaged local page. This example lets the page check availability and ask for biometric confirmation.

```csharp
protected override void ConfigureSharpite(SharpiteBuilder builder)
{
    AddBiometrics(builder, BiometricAccess.Check | BiometricAccess.Authenticate);
    builder.Expose<IBiometrics>();
}
```

| Grant | JavaScript call | Behavior |
| --- | --- | --- |
| `Check` | `checkStatus(allowDeviceCredential?)` | Checks whether the requested authentication policy can run without opening a prompt. |
| `Authenticate` | `authenticate(reason, options?)` | Opens the system prompt and resolves when the OS accepts authentication. |
| `DeviceCredential` | `checkStatus(true)` or `authenticate(reason, { allowDeviceCredential: true })` | Allows the caller to include the OS PIN, pattern or passcode in the applicable policy. The corresponding check or authenticate grant is also required. |

`checkStatus()` returns `isAvailable`, `kind` and `code`. The kind is `none`, `fingerprint`, `face`, `iris`, `multiple`, or `unknown`. Treat it as device information when choosing UI text. The status code is `ready`, `unavailable`, `notEnrolled`, `lockedOut`, or `passcodeNotSet`.

Call `authenticate()` from a user action and supply a localized reason that describes the action. The default policy requests biometrics. Add the separate credential grant and pass `allowDeviceCredential: true` if your app accepts the device credential. A successful call confirms local authentication under the selected policy. The OS handles biometric templates and device credentials. If confirmation must protect an operation, call `IBiometrics.AuthenticateAsync` from the C# handler for that operation and act on its result there. Use your existing sign-in flow for server identity. [Android biometric authentication](https://developer.android.com/identity/sign-in/biometric-auth) · [Apple local authentication](https://developer.apple.com/documentation/LocalAuthentication/logging-a-user-into-your-app-with-face-id-or-touch-id).

```ts
import { biometrics } from '/sharpite/bindings.js';

async function confirmOpeningNotes() {
  const status = await biometrics.checkStatus();
  if (!status.isAvailable) return false;
  await biometrics.authenticate('Confirm opening the private notes.');
  return true;
}
```

The system controls which prompt labels are displayed. Use `cancelTitle` to supply a localized cancellation label on iOS or in an Android biometric-only prompt. On Android, `title` and `subtitle` set the heading and subtitle. The reason is displayed as the description when a title is supplied. On API 29 and later, `confirmationRequired` defaults to `true` and is a hint to the OS for biometric confirmation. The reason and any supplied label must contain non-whitespace text and be at most 240 UTF-16 code units. [Android prompt options](https://developer.android.com/reference/android/hardware/biometrics/BiometricPrompt.Builder) · [Apple prompt options](https://developer.apple.com/documentation/localauthentication/lacontext).

The [declared error](#handle-a-declared-error) code is `biometrics_denied` for a missing Sharpite grant, `biometrics_unavailable` when the required system policy or host is unavailable, `biometrics_canceled` when a prompt is canceled, `biometrics_failed` when the system ends authentication with a failure, or `biometrics_busy` if a prompt is already in progress. The generated call's usual 30-second deadline applies to authentication.

### Configure the system prompt

On Android, declare `USE_BIOMETRIC` in the app manifest. Android chooses the sensor and presents the authentication UI through `BiometricPrompt` on API 28 and later. Status checks use `BiometricManager` on API 29 and later. To check fingerprint status on API 28, also declare `USE_FINGERPRINT` with `android:maxSdkVersion="28"`. On that version the platform prompt can be available even when a status check reports `unavailable`. Device credentials require API 29 or later. [Android biometric permission and prompt](https://developer.android.com/reference/android/hardware/biometrics/BiometricPrompt) · [Android biometric status](https://developer.android.com/reference/android/hardware/biometrics/BiometricManager).

```xml
<uses-permission android:name="android.permission.USE_BIOMETRIC" />
<!-- Optional for fingerprint status on API 28 -->
<uses-permission android:name="android.permission.USE_FINGERPRINT" android:maxSdkVersion="28" />
```

On iOS, supply `NSFaceIDUsageDescription` in the app's `Info.plist` if the device reports Face ID. The description is required even with credential fallback, since iOS can try Face ID first. The default LocalAuthentication policy hides credential fallback. Set `allowDeviceCredential: true` to let the OS offer its passcode. [Face ID usage description](https://developer.apple.com/documentation/bundleresources/information-property-list/nsfaceidusagedescription) · [LocalAuthentication policies](https://developer.apple.com/documentation/localauthentication/lapolicy).

```xml
<key>NSFaceIDUsageDescription</key>
<string>Use Face ID to confirm opening your private notes.</string>
```

## Android deep links

Declare an Android intent filter for each custom scheme or web origin your activity accepts. The Sharpite URL policy checks each incoming `ACTION_VIEW` intent, including explicit launches. A single-activity app can use `LaunchMode.SingleTop` so Android delivers later links to the existing activity when it is on top of its task. [Android deep-link delivery](https://developer.android.com/guide/navigation/design/deep-link#handle-deep-links).

```csharp
using Android.App;
using Android.Content;
using Android.Content.PM;
using Sharpite;
using Sharpite.Android;

[assembly: JsEvent<MobileDeepLinkOpened>]

[Activity(MainLauncher = true, Exported = true, LaunchMode = LaunchMode.SingleTop)]
[IntentFilter([Intent.ActionView],
    Categories = [Intent.CategoryDefault, Intent.CategoryBrowsable],
    DataScheme = "my-app")]
public sealed class MainActivity : SharpiteActivity
{
    protected override void ConfigureSharpite(SharpiteBuilder builder)
    {
        AddDeepLinks(builder, options => options.AllowScheme("my-app"));
        builder.Expose<IMobileDeepLinks>();
    }
}
```

Subscribe before reading the current URL. The sequence lets the page discard a snapshot it has already seen as an event. The latest accepted URL is restored with the activity's saved state. Incoming URLs are delivered as data for your app's routing code.

```ts
import { deepLinks, events } from '/sharpite/bindings.js';

let lastSequence = 0;
function showLink(link: { url: string; sequence: number } | null) {
  if (!link || link.sequence <= lastSequence) return;
  lastSequence = link.sequence;
  const output = document.querySelector('#current-link');
  if (output) output.textContent = link.url;
}

events.mobileDeepLinkOpened.on(showLink);
showLink(await deepLinks.getCurrent());
```

For Android App Links, use a separate web intent filter with `AutoVerify = true`, the registered host, and the HTTP and HTTPS scheme declarations. Call `options.AllowWebLink("https://links.example.com/open", includeDescendants: true)` to allow that exact origin and the `/open` route and its descendants. Publish `assetlinks.json` on your domain with your app ID and the fingerprint of its distribution certificate so Android can verify the association. [Configure Android App Links](https://developer.android.com/training/app-links/add-applinks) · [Verify Android App Links](https://developer.android.com/training/app-links/verify-applinks).

From C#, resolve `IMobileDeepLinks` to read `GetCurrent()` and subscribe to `Opened` for later activations. The `JsEvent` assembly attribute exposes events from referenced libraries through the generated client. Omit the attribute and `Expose<IMobileDeepLinks>()` for a native-only registration.

## Open URLs on mobile

In an Android `SharpiteActivity` or iOS `SharpiteViewController`, call `AddOpener` and expose `IMobileOpener` to your packaged local page. The host starts with an empty destination policy. Register each URL or scheme the app needs.

```csharp
protected override void ConfigureSharpite(SharpiteBuilder builder)
{
    AddOpener(builder, options =>
    {
        options.AllowWebLink("https://example.com/help", includeDescendants: true);
        options.DenyWebLink("https://example.com/help/account", includeDescendants: true);
        options.AllowWebLink("https://example.com/help", presentation: MobileUrlPresentation.InAppBrowser);
        options.AllowUri("example-support://tickets/new");
    });
    builder.Expose<IMobileOpener>();
}
```

```ts
import { mobileOpener } from '/sharpite/bindings.js';

await mobileOpener.openUrl('https://example.com/help/getting-started');
await mobileOpener.openUrl('https://example.com/help', 'inAppBrowser');
```

`external` is the default presentation. The operating system chooses the handler. `inAppBrowser` uses the platform's browser presentation for an allowed HTTP or HTTPS destination. Web grants check the scheme, host, port and normalized case-sensitive path. Set `includeDescendants: true` to cover child paths. A matching deny wins within that presentation. Leave query strings and fragments out of web rules. An `openUrl()` call can include them. The policy authorizes the initial handoff. The browser manages later navigation.

Use `AllowUri` for an exact non-web handoff, including any query string or fragment. Use `AllowScheme` for an explicitly trusted scheme. These rules apply to external presentation. Use absolute URLs without embedded credentials. File, content and script URLs are blocked. Call from an active foreground host. The promise resolves when the native handoff is accepted. The receiving app controls page loading. In C#, cancel the pending handoff through `IMobileOpener.OpenUrlAsync` before submission. A missing grant produces `mobile_opener_denied`. If the host or requested handler is unavailable, the call can reject with `mobile_opener_unavailable`.

### Set up the mobile browser presentation

Android uses `ACTION_VIEW` for external handoff and a browser's Custom Tabs service for the in-app presentation. To discover Custom Tabs providers on Android 11 and later, add this query under `<manifest>` when the app offers in-app browsing. The app needs an eligible browser for that presentation. [Android package visibility and Custom Tabs](https://developer.android.com/training/package-visibility/use-cases#open-urls-in-custom-tabs).

```xml
<queries>
  <intent>
    <action android:name="android.support.customtabs.action.CustomTabsService" />
  </intent>
</queries>
```

iOS hands external URLs to the system. The in-app presentation opens a modal Safari browser from an active scene with no other modal already presented. Both platforms present remote browser content without the Sharpite bridge. [iOS external URL handoff](https://developer.apple.com/documentation/uikit/uiscene/open%28_%3Aoptions%3Acompletionhandler%3A%29) · [Safari browser presentation](https://developer.apple.com/documentation/safariservices/sfsafariviewcontroller).

## Optional arguments

Give a C# parameter a default value to let callers omit it. A nullable parameter such as `string? accountId` still requires an argument until you supply a default.

```csharp
[JsFunction]
public static string Launch(string id, string? accountId = null) =>
    accountId is null ? id : $"{id}/{accountId}";
```

The generated signature is `launch(id: string, accountId?: string | null): Promise<string>`. These calls also work on methods registered through `.Expose<T>()`.

```ts
import { launch } from '@sharpite/bindings';

await launch('editor');
await launch('editor', null);
await launch('editor', 'work');
```

Omitting a parameter or passing `undefined` uses the C# default. Passing `null` supplies an explicit null. Use `undefined` to skip an optional argument when supplying a later one. Sharpite supplies `CancellationToken` parameters itself.

On 0.1.6 and earlier, pass every argument explicitly. Optional arguments require Sharpite 0.1.7 or later. After upgrading the app's `Sharpite` package, rebuild the project to refresh the client and dispatcher together.

## Make a round trip

| What you need | C# | Page |
| --- | --- | --- |
| Ask one window for a value | `window.RequestAsync(...)` | `requests.getTitle.handle(...)` |
| Notify one window | `window.EmitAsync(...)` | `events.titleRead.on(...)` |
| Notify all subscribed windows | `app.BroadcastAsync(...)` | `events.titleRead.on(...)` |

Start with a new HTML app. Replace `backend/Program.cs` with the following code. The service asks the main window for its title and broadcasts the reply.

```csharp
using MyApp;
using Sharpite;

using var app = SharpiteApp.CreateBuilder(args)
    .Expose<IPageTools, PageTools>()
    .Build();
app.Run();
```

Add `backend/PageTools.cs`. Replace `MyApp` in both files with your project namespace.

```csharp
using Sharpite;

namespace MyApp;

/// <summary>Reads the title of the active document.</summary>
public sealed record GetTitle : IRequest<string>;

/// <summary>Reports the title returned by the page.</summary>
/// <param name="Title">The document title.</param>
public sealed record TitleRead(string Title) : IEvent;

/// <summary>Page operations available to JavaScript.</summary>
public interface IPageTools
{
    /// <summary>Read the current title and notify subscribed windows.</summary>
    Task ReadAsync();
}

internal sealed class PageTools(SharpiteApp app) : IPageTools
{
    public async Task ReadAsync()
    {
        var title = await app.MainWindow.RequestAsync(new GetTitle());
        await app.BroadcastAsync(new TitleRead(title));
    }
}
```

Replace `frontend/index.html` with a button and an output element.

```html
<!doctype html>
<html lang="en">
  <head><meta charset="utf-8"><title>My notebook</title></head>
  <body>
    <button id="read">Read title</button>
    <output id="result"></output>
    <script type="module" src="./main.js"></script>
  </body>
</html>
```

In `frontend/main.js`, register the request handler and event listener before making the first call.

```js
import { events, pageTools, requests } from '/sharpite/bindings.js';

const result = document.querySelector('#result');
const button = document.querySelector('#read');

requests.getTitle.handle(() => document.title);
events.titleRead.on(({ title }) => {
  if (result) result.textContent = 'C# received ' + title;
});

button?.addEventListener('click', async () => {
  await pageTools.read();
});
```

Run `dotnet run` and click **Read title**. The window displays **C# received My notebook**. Change the HTML title, save and try again. The generated client exposes `ReadAsync` as `read` and the C# property `Title` as `title`.

## Return typed values

Return the value from C# directly. Sharpite handles JSON on the wire and generates the client from your method signature.

| C# return type | TypeScript call result |
| --- | --- |
| `bool` or `Task<bool>` | `Promise<boolean>` |
| `string?` | `Promise<string \| null>` |
| `List<string>` | `Promise<Array<string>>` |
| `Task<Server[]>` for `record Server(string Name, bool Online)` | `Promise<Array<{ name: string; online: boolean }>>` |
| `IAsyncEnumerable<Server>` | `AsyncIterableIterator<{ name: string; online: boolean }, void>` |
| `JsonElement` | `Promise<unknown>` |

A method that returns a serialized string gives the client a string. Prefer one method per operation when the return shape varies by command. Use `JsonElement` for genuinely dynamic data and narrow it before reading fields. Sharpite represents `long`, `ulong` and `decimal` as strings to preserve precision.

## Stream results

Return `IAsyncEnumerable<T>` from an exported method to deliver values to the calling document as they become available. Sharpite also accepts `Task<IAsyncEnumerable<T>>` and `ValueTask<IAsyncEnumerable<T>>` when the service needs asynchronous setup.

```csharp
using System.Runtime.CompilerServices;
using Sharpite;

/// <summary>Produces progress messages for the page.</summary>
public static class ProgressFeed
{
    /// <summary>Yields each step in order.</summary>
    [JsFunction]
    public static async IAsyncEnumerable<int> CountAsync(int steps,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        for (var step = 1; step <= steps; step++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken);
            yield return step;
        }
    }
}
```

```ts
import { count } from '@sharpite/bindings';

for await (const step of count(5)) {
  console.log(step);
}
```

The first `next()` starts the call. Each subsequent `next()` asks C# to produce the next item. Read sequentially or use `for await...of`. Breaking out of the loop, calling `await stream.return?.()`, navigating away or closing the window cancels the stream. Pass the supplied cancellation token into work that can block. An idle stream or a read that takes longer than 30 seconds expires. Streams use the same export rules, origin grants and declared errors as other calls.

## Return binary data

Use `BinaryResult` for a result that JavaScript should receive as an `ArrayBuffer`. For a series of chunks, return `IAsyncEnumerable<BinaryResult>` and read it with `for await...of`. Regular `byte[]` bindings continue to produce base64 strings.

```csharp
using Sharpite;

/// <summary>Provides a binary sample to the page.</summary>
public static class Samples
{
    /// <summary>Returns three bytes.</summary>
    [JsFunction]
    public static BinaryResult GetSample() => new(new byte[] { 0, 128, 255 });
}
```

```ts
import { getSample } from '@sharpite/bindings';

const bytes = new Uint8Array(await getSample());
```

Packaged local Windows and Linux windows can fetch binary results from the app's private asset origin, with a 16 MiB limit per result or chunk. Use `connect-src 'self'` if your [content security policy](../getting-started/security.md#content-security-policy) restricts app fetches. Vite development windows, authorized remote windows and the macOS System webview use inline delivery with the same JavaScript type and a 512 KiB limit per result or chunk. A result can reject with `binary_limit` if it exceeds the transport or outstanding asset limit.

## Send binary data

Declare one required `BinaryInput` on an exported method to receive an `ArrayBuffer` or `Uint8Array` from JavaScript. Other parameters still use the usual JSON bindings. A `Uint8Array` subarray sends only the bytes in that view. Methods that return a stream can also take a `BinaryInput`.

```csharp
using Sharpite;

/// <summary>Counts bytes sent by the page.</summary>
public static class Uploads
{
    /// <summary>Returns the byte count for a labeled payload.</summary>
    [JsFunction]
    public static string DescribeBytes(string label, BinaryInput data) =>
        $"{label} ({data.Bytes.Length} bytes)";
}
```

```ts
import { describeBytes } from '@sharpite/bindings';

const description = await describeBytes('sample', new Uint8Array([0, 128, 255]));
```

In packaged local windows, WebView2, Chromium and WebKitGTK 2.40 or newer send up to 16 MiB per call through a one-time request to Sharpite's private asset origin. If you restrict fetches with a content security policy, allow `connect-src 'self'`. Vite development windows, authorized remote windows, older WebKitGTK and the macOS System webview use inline delivery up to 512 KiB. The same export and origin grants apply in both modes. Oversized calls and calls that would exceed the document's 64 MiB reservation limit reject with `binary_limit`.

## Handle a declared error

Add a public, sealed exception for a failure the page can handle. Declare it on each exported method that can report it. For `Expose<IService, Service>()`, put the attribute on the interface method.

```csharp
using Sharpite;

namespace MyApp;

public sealed record FieldIssue(string Field);

public sealed class ValidationError(string field)
    : JsException<FieldIssue>("required", "Enter a name.", new FieldIssue(field));

public static class Profiles
{
    [JsFunction, JsThrows<ValidationError>]
    public static bool CanSave(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ValidationError("name");
        return true;
    }
}
```

The generated client rejects the promise with a `ValidationError` instance. Use `instanceof` to narrow the caught value. TypeScript then knows the shape of `details`.

```ts
import { canSave, ValidationError } from '@sharpite/bindings';

try {
  const allowed = await canSave('');
  console.log(allowed);
} catch (error) {
  if (!(error instanceof ValidationError)) throw error;
  console.log(error.code, error.message, error.details.field);
}
```

Derive from `JsException` without a type parameter when you only need a code and message. A method can declare several errors. Unexpected exceptions still reject with `call_failed`. Sharpite sends only the declared class name, code, message and details. Keep secrets out of those fields, including when you [grant a remote origin access](../getting-started/security.md).

## Manage subscriptions

In a component, save the functions returned by `on` and `handle`. Call them when the component unmounts. For a single notification, use `once`. Its return value cancels the subscription if the event hasn't arrived yet.

```ts
import { events } from '@sharpite/bindings';

const cancel = events.titleRead.once(({ title }) => console.log(title));
```

## Keep types current

Run `dotnet build -t:SharpiteBindings` to refresh editor types without starting the app. A duplicate export reports both C# locations. Give each method, event and request a distinct name. Use simple JSON records for data that crosses the boundary. See [development tools](../reference/tooling.md) for watch mode and diagnostics.
