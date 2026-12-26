# Binary transfers on macOS

Packaged local WKWebView windows can opt into larger [binary bindings](../frontend/bindings.md#send-binary-data) when their content security policy permits same-origin fetches.

```csharp
builder.MainWindow(w => w.UseMacBinaryAssets());
```

Each `BinaryInput` upload uses a one-time POST to the private asset origin. The host checks a document-specific ticket and the exact byte count before invoking the bound method. A `BinaryResult` or stream item uses a single-use, non-cacheable response. The JavaScript binding accepts an `ArrayBuffer` or `Uint8Array` and returns an `ArrayBuffer`. The limit is 16 MiB per body or item, with a 64 MiB reservation budget per document.

Allow `connect-src 'self'` in the window's content security policy. The default inline transport remains available up to 512 KiB per body or item. Leave the option off for apps that forbid fetches. Remote pages, development servers and custom resource origins use inline delivery even when this option is enabled. Binding and origin policies still apply.
