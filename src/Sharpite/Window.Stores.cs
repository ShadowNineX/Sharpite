using System.Text.Json;

namespace Sharpite;

public sealed partial class Window
{
    internal bool AllowsStore(string name, JsonStoreAccess access) => IsLocalDesktopPage &&
        (Options.StoreGrants.GetValueOrDefault(name) & access) == access;

    private JsonElement ExecuteStore(string method, JsonElement args, int count)
    {
        if (method == "stores.list")
        {
            var names = Options.StoreGrants.Keys.Where(name => app.FindStore(name) is not null).Order(StringComparer.Ordinal).ToArray();
            return JsonSerializer.SerializeToElement(names, BridgeJson.Default.StringArray);
        }

        string Text(int index) => DesktopInput.Text(args[index].GetString() ?? throw new ArgumentException("Expected text."));
        var name = Text(0);
        var access = method is "stores.read" or "stores.has" or "stores.entries" ? JsonStoreAccess.Read : JsonStoreAccess.Write;
        if (!AllowsStore(name, access) || app.FindStore(name) is not { } store) throw new StoreAccessException();

        switch (method)
        {
            case "stores.read": return store.Read(Text(1)) ?? JsonElement.Parse("null");
            case "stores.has": return JsonSerializer.SerializeToElement(store.Read(Text(1)).HasValue, BridgeJson.Default.Boolean);
            case "stores.entries": return JsonSerializer.SerializeToElement(store.Entries(), DesktopJson.Default.StoreEntries);
            case "stores.write": store.Write(Text(1), args[2]); break;
            case "stores.remove": return JsonSerializer.SerializeToElement(store.Remove(Text(1)), BridgeJson.Default.Boolean);
            case "stores.clear": store.Clear(); break;
            case "stores.reset": store.Reset(); break;
            case "stores.save": store.Save(); break;
            case "stores.reload": store.Reload(count > 1 && args[1].GetBoolean()); break;
            default: throw new InvalidOperationException("Unknown named store operation.");
        }
        return JsonElement.Parse("null");
    }
}
