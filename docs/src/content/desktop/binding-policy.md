# Restrict application bindings by window

Use `WindowOptions.UseBindingPolicy` to restrict generated application bindings in a window. The trusted predicate runs synchronously in the host after existing origin grants and binding registration checks. Keep it fast and nonblocking. Returning false or throwing denies the operation. The host keeps exception details and arguments out of its denial response.

```csharp
builder.MainWindow(window => window.UseBindingPolicy(context =>
{
    if (context.WindowName != "main" || context.Platform != "windows") return false;
    if (context.Operation == "invoke" && context.Command == "files.read")
        return context.Omitted is null && context.Arguments is { } args &&
            args.GetArrayLength() > 0 && args[0].GetString() == "public-report";
    return context.Operation is "subscribe" or "event" && context.Command == "updates.changed";
}));
```

The immutable context contains the configured window name, committed source origin, platform (`windows`, `macos`, `linux`, or `other`), generated binding name, operation, and a cloned JSON argument snapshot. For invoke and stream, `Omitted` is the wire omission mask: `1` marks an omitted argument and `0` a supplied argument. Check it when distinguishing omission from explicit `null`. Event and request operations receive their serialized payload. Subscribe has no payload.

The predicate is checked for invoke, stream and subscribe, again for each subscribed application event, and before each host-to-page request. A predicate may consult trusted mutable application state to change later decisions. It does not cancel calls already admitted. Cancellation, stream pulls and unsubscription remain available so existing work can be cleaned up. Desktop APIs retain their separate permissions and are not granted by this policy.

The arguments describe the bridge message. A binary upload may still be a placeholder when authorization runs. Check its contents separately. The policy runs inside the host process. It provides no process isolation or encryption. Continue validating arguments inside services and granting only the names each origin needs.

## Reuse a plugin's permissions

A library can ship named permissions for its generated commands. The app chooses where to use each permission. Load only trusted, application-owned JSON at startup. The `sharpite-plugin` starter includes `Plugin.Permissions` for its sample greeting. Here is the full version 1 format for a reader.

```csharp
const string permissions = """
    {"version":1,"permissions":[
      {"id":"notes.read","effect":"allow","operation":"invoke","commands":["notes.list","notes.detail"]},
      {"id":"notes.summary","effect":"deny","operation":"invoke","commands":["notes.detail"]}
    ]}
    """;
var policy = BindingCapabilities.FromJson("""
    {"version":1,"capabilities":[{
      "id":"summary-panel","windows":["main"],
      "origins":["https://sharpite.localhost","sharpite://localhost"],
      "platforms":["windows","macos","linux"],"permissions":["notes.read","notes.summary"]
    }]}
    """, permissions);
builder.MainWindow(window => window.UseBindingPolicy(policy.Allows));
```

In this window only `notes.list` passes. A matching deny wins across all capabilities. No match denies the command. Each capability needs exact window names, platform names and canonical origins without trailing slashes. The example uses Sharpite's two packaged origins. A Vite development origin, a custom scheme or an HTTP loopback origin needs a separate exact entry. Avoid shipping development origins in production.

Pass more permission documents after the first one to combine trusted plugins. Names must be unique across documents. Every field is required and case sensitive. Unknown fields, duplicate keys, wildcards, invalid operations, missing permission references and unsupported versions fail at load time. Use separate permissions for `subscribe` and `event` to deliver an event. The host still requires explicit contract exposure and origin grants. Use `context => policy.Allows(context) && CheckArguments(context)` to combine permissions with your own scope checks. Loading a policy never grants desktop APIs.
