# Package for the macOS App Store

Sharpite's App Store helper creates a signed installer package from an already signed, sandboxed `.app`. It uses the installed installer identity through Apple's signing tools.

Build and sign the app on macOS using an Apple Distribution application identity and the provisioning profile for the app's bundle identifier. Include the App Sandbox, application identifier and team identifier entitlements with values that match the profile. Test your app under the sandbox before packaging, including any network, selected-file, activation and persistence workflows it uses.

Create a package with an installed Mac Installer Distribution identity:

```sh
export SHARPITE_MAC_INSTALLER_IDENTITY='the identity already installed in your keychain'
sh eng/macos/bundle-app-store.sh '/path/to/Sharpite.app' '/path/to/output/Sharpite.pkg'
```

The helper verifies the app's App Store distribution signature and its signed sandbox entitlement. It builds the package with `productbuild` and verifies the Mac Installer Distribution signature with `pkgutil` before moving the result to the new output path.

Submit the signed `.pkg` through App Store Connect with Transporter or `xcrun altool`, then complete Apple's review and release process. Keep account materials in your credential store and keychain. Use App Store-managed updates for this distribution channel.

See Apple's [App Sandbox guidance](https://developer.apple.com/documentation/xcode/configuring-the-macos-app-sandbox), [distribution signing guidance](https://developer.apple.com/documentation/xcode/creating-distribution-signed-code-for-the-mac), and [macOS package guidance](https://developer.apple.com/documentation/xcode/packaging-mac-software-for-distribution). Tauri's corresponding [App Store workflow](https://v2.tauri.app/distribute/app-store/) also documents the required sandbox entitlements, `.pkg` packaging, and upload boundary.
