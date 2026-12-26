# macOS main-app login item

`MacLoginItem` is an explicit backend API for the main application's [SMAppService](https://developer.apple.com/documentation/servicemanagement/smappservice) login item on macOS 13 and later. It is separate from Sharpite's existing LaunchAgent startup API, which remains the default. Neither API migrates or removes the other's registration. Avoid enabling both for the same installation, because the app could launch twice.

Call `GetStatus()` to read the system status without changing it. In response to a user's choice, call `Register()` or `Unregister()` and inspect the result:

```csharp
var status = MacLoginItem.GetStatus();
var result = MacLoginItem.Register();
if (!result.Succeeded)
    Console.Error.WriteLine($"Login item request failed: {result.ErrorDomain} {result.ErrorCode}");
```

`Enabled` means the item is eligible to run. `RequiresApproval` means the user must allow it in System Settings or has revoked approval. `NotRegistered` and `NotFound` are separate states. `Unavailable` means the OS or running installation is unsupported. Apple documents that [registration can fail](https://developer.apple.com/documentation/servicemanagement/smappservice/register()) when already registered or denied by the user; inspect the native error instead of assuming the request succeeded.

Use a code-signed, stable installed `.app` with a valid bundle identifier and executable in `Contents/MacOS`. Service Management requires code signing; ad-hoc signing may not establish a suitable identity for registration. Confirm your signing and distribution configuration with Apple and test the actual release in a disposable user account. This API uses the main app service and does not create a helper bundle or pass startup arguments. A process launched through `dotnet`, a translocated app, an unsupported OS, or a temporary bundle reports unavailable. No additional entitlement is asserted by this API; requirements can depend on your app's distribution and other capabilities.

These are managed-only operations. Expose a narrowly scoped app service if a trusted frontend needs them. Status reads do not request registration, and registration or removal should follow an explicit user action.
