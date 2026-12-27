# Sign and notarize a macOS app

This opt-in workflow signs a copy of a completed Sharpite `.app`. It does not configure identities, create credentials, submit software or publish anything. Use it on macOS with Xcode command line tools and an existing Developer ID Application identity. Apple's [notarization guide](https://developer.apple.com/documentation/security/notarizing-macos-software-before-distribution/) describes the distribution requirements.

Publish with `-p:PublishSingleFile=true -p:DebugType=None -p:DebugSymbols=false -p:SharpiteAssetMode=Embedded` or use Native AOT with embedded assets. Keep loose resources in the bundle manifest's `resources` list. Apple treats [files in Contents/MacOS as nested code](https://developer.apple.com/library/archive/technotes/tn2206/_index.html). Loose managed DLLs, external frontend files and debug symbols in that directory prevent strict signature verification.

Stage the publish before bundling. This leaves generated XML documentation, PDB files and dSYM directories in the original location. Staging rejects symlinks and unexpected loose files so you can explicitly package the resources your application needs.

```sh
sh eng/macos/stage-code.sh ./publish ./app-code
sharpite bundle app --input ./app-code --manifest app.json --output ./Unsigned.app
```

The signing script signs standalone Mach-O files before signing the app with hardened runtime and a secure timestamp. Nested app, framework, extension and bundle directories and symlinks require a separate signing plan. The input stays untouched and the output must be new. An interrupted operation can leave an incomplete output, so use a fresh destination for a retry.

Choose your own entitlements for the app. A self-contained .NET JIT app may require `com.apple.security.cs.allow-jit` and `com.apple.security.cs.allow-unsigned-executable-memory`. Review the runtime and native dependencies for your actual app and test the signed result. The script applies the supplied entitlements to the main app, not to helper executables. It does not grant entitlements automatically or disable library validation. See Apple's [hardened runtime documentation](https://developer.apple.com/documentation/security/hardened-runtime).

```sh
export SHARPITE_SIGN_IDENTITY='Developer ID Application: YOUR NAME (TEAMID)'
export SHARPITE_SIGN_ENTITLEMENTS=/path/to/your-entitlements.plist
sh eng/macos/sign.sh app /path/to/Unsigned.app /path/to/Signed.app
```

The identity selects a certificate. Credentials stay in the owner's keychain. Omit `SHARPITE_SIGN_ENTITLEMENTS` when none are needed. The script verifies the finished copy with `codesign --verify --deep --strict`; test the app on a clean target machine as well.

Create a DMG from the signed app using `sharpite bundle dmg`, then sign a separate copy of the DMG with the same Developer ID identity:

```sh
sharpite bundle dmg --input /path/to/Signed.app --output /path/to/Unsigned.dmg
sh eng/macos/sign.sh dmg /path/to/Unsigned.dmg /path/to/Signed.dmg
```

To notarize, the app owner must explicitly submit the signed DMG using a previously configured `notarytool` keychain profile. The profile name is not a credential. Do not put an Apple ID, password or API key in commands or files. After submission, verify that the returned status is **Accepted** before stapling and validating the ticket:

```sh
xcrun notarytool submit /path/to/Signed.dmg --keychain-profile YOUR_PROFILE --wait
xcrun stapler staple /path/to/Signed.dmg
xcrun stapler validate /path/to/Signed.dmg
```

Review the notary log for warnings and test the final download using Gatekeeper. Submission, stapling and publication are separate owner actions. See Apple's [custom notarization workflow](https://developer.apple.com/documentation/security/customizing-the-notarization-workflow) for logs and nested distribution containers.

## Verify an already notarized DMG

Run the verifier on macOS against an existing signed, stapled artifact. It uses no Apple account or signing identity.

```sh
sh eng/macos/test-notarized-dmg.sh /path/to/Signed.dmg
```

The verifier checks the DMG signature and stapled ticket and asks Gatekeeper to assess the DMG's primary signature. It mounts the image read-only and checks the app's signature and Gatekeeper assessment. Both assessments must report `source=Notarized Developer ID`. The app uses the ticket on the distribution image. Test launching a downloaded copy on a clean Mac as a separate step. [Apple distribution testing and stapling](https://developer.apple.com/documentation/xcode/packaging-mac-software-for-distribution).

For an isolated ad-hoc check, `sh eng/macos/test-sign.sh /path/to/Sharpite\ Demo.app` signs a new copy with test JIT entitlements, verifies nested signatures and runs the demo smoke test. Ad-hoc signing does not establish Developer ID, notarization or Gatekeeper acceptance. Run the test on each target architecture with a graphical session.
