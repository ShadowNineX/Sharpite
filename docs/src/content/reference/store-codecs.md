---
title: Store codecs
---

# Store codecs

Named stores use UTF-8 JSON files by default. An application can opt a store into a custom file representation with `JsonStoreOptions.Codec`. The codec transforms the complete JSON object to file bytes on save and reverses the transformation when loading or reloading. Values exposed to permitted windows remain JSON.

```csharp
using System.Text;
using Sharpite;

var codec = new StoreCodec(
    json => Encoding.UTF8.GetBytes("example:" + Convert.ToBase64String(json.Span)),
    file =>
    {
        string text = Encoding.UTF8.GetString(file.Span);
        if (!text.StartsWith("example:", StringComparison.Ordinal))
            throw new InvalidDataException("Invalid store format.");
        return Convert.FromBase64String(text[8..]);
    });

var builder = SharpiteApp.CreateBuilder(args)
    .AddStore("settings", new JsonStoreOptions { Codec = codec })
    .MainWindow(window => window.AllowStore("settings"));
using var app = builder.Build();
app.Run();
```

Choose the codec in trusted application code before the store is first opened. The same codec must be supplied on later launches to read the file. `OpenStore` keeps the options from the first registration of a name. Codec delegates run synchronously under the store lock, so keep them fast and avoid calling back into the same store. File input, canonical JSON and codec output each have a one MiB limit; decoded JSON must be an object with valid unique keys. A codec can allocate memory before returning, so it must also enforce its own internal limits.

The host reports a generic codec failure instead of forwarding an exception's message. A failed edit leaves the current values and pending save intact; a failed reload leaves current values intact. The store still uses its existing atomic file replacement and save behavior. This example demonstrates a representation change: base64 is not encryption or integrity protection. If confidentiality or integrity is required, use an appropriate established mechanism and manage keys outside the store file.
