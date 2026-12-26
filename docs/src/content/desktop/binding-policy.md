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
