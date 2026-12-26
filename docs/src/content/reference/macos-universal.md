# Assemble a universal macOS app

This opt-in workflow merges two Native AOT app bundles into a conventional universal app. The executable stays in `Contents/MacOS`, and each matching native library is merged with `lipo`. It requires macOS and the Xcode command line tools.

Run `sh eng/macos/stage-code.sh PUBLISH_DIRECTORY NEW_CODE_DIRECTORY` on each publish before bundling. Use the resulting code directory as the input to `sharpite bundle app`. This [staging step](./macos-signing.md) keeps dSYMs and XML documentation available separately.

Publish the same app separately for `osx-arm64` and `osx-x64` using Native AOT, identical version and frontend assets. Package each publish as a normal `.app` with `sharpite bundle app` and the same bundle manifest. For the demo, publish each architecture with `-p:PublishAot=true -p:DebugType=None -p:DebugSymbols=false -p:SharpiteAssetMode=Embedded`. Include the correct Sharpite native adapter and other native dependencies in each publish. Put loose resources in `Contents/Resources` using the manifest so they pass strict signature verification.

Keep dSYM bundles outside the `.app`. Archive and manage the architecture-specific debug symbols separately. This workflow does not merge or publish dSYMs.

The assembler requires matching bundle paths, identical `Info.plist` and identical non-Mach-O files. It merges every matching Mach-O file, checks its input architecture and rejects symlinks, existing signature directories, managed assemblies and recognizable .NET apphosts. If minimum OS requirements differ, use a manifest declaring a shared minimum that satisfies both.

```sh
sh eng/macos/assemble-universal.sh \
  /path/to/arm/Notes.app /path/to/x64/Notes.app ./artifacts/Notes.app
```

The destination must not exist or be inside an input bundle. An interrupted assembly may leave incomplete output, so choose a fresh destination before retrying. The script ad-hoc signs the merged binaries and app, then verifies the bundle signature and executable slices.

Ad-hoc signing is for local qualification. Distribution requires your own Developer ID signing, entitlements, hardened-runtime and notarization workflow, followed by verification of the signed final artifact. Test updates and other integrations before shipping.

For the Sharpite demo, run `sh eng/macos/test-universal.sh ARM_APP X64_APP` on both an Apple silicon and an Intel Mac with a graphical session. The test verifies both slices of every Mach-O, rejects overwrite, validates the ad-hoc signature and launches through Launch Services with `--smoke --no-tray`. Each machine exercises its native architecture. The test does not establish Rosetta, notarization, update installation or arbitrary application compatibility.
