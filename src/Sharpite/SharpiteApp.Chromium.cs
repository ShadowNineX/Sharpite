using System.Text;

namespace Sharpite;

public sealed partial class SharpiteApp
{
    internal ChromiumHost? Chromium { get; private set; }

    internal void HandleBrowserPacket(BrowserPacket packet)
    {
        var (command, id, number, text, data) = packet;
        if (Diagnostics.Enabled && command != BrowserCommand.Message)
            Console.WriteLine($"Sharpite Chromium {id} {command} {number}");
        switch (command)
        {
            case BrowserCommand.Open:
                if (text != "sharpite-browser/3")
                    throw new InvalidDataException("Incompatible Chromium helper. Use the same version of Sharpite and its Chromium runtime package.");
                Chromium!.Attached(id);
                break;
            case BrowserCommand.Close:
                Chromium!.Detached(id);
                break;
            case BrowserCommand.Asset:
                var asset = Asset.Missing;
                if (windows.TryGetValue(id, out var window) && Uri.TryCreate(text, UriKind.Absolute, out var uri))
                {
                    try { asset = window.Serve(Assets, uri); }
                    catch (Exception ex) { Report(new("asset", ex.Message, window.Name, ex)); }
                }
                if (asset.Bytes.Length > BrowserPacket.MaxAsset)
                {
                    Report(new("chromium", "A bundled resource exceeds the 64 MiB request limit.", window?.Name));
                    asset = Asset.Missing;
                }
                Chromium!.Send(BrowserCommand.Asset, id, number, asset.Status == 200 ? asset.Mime : "", asset.Bytes);
                break;
            case BrowserCommand.History:
                if (windows.TryGetValue(id, out var target)) target.SetBrowserHistory(number);
                break;
            case BrowserCommand.Paint or BrowserCommand.Cursor when Chromium is { Wayland: true }:
                if (windows.ContainsKey(id)) WaylandSurface.Receive(packet);
                break;
            case BrowserCommand.Ready or BrowserCommand.Message or BrowserCommand.Committed or
                BrowserCommand.Failed or BrowserCommand.Provisional or BrowserCommand.Lost:
                if (command == BrowserCommand.Failed) Chromium!.Attached(id, success: false);
                // Match the native OnEvent boundary. App callbacks can throw
                // without invalidating the browser transport or other windows.
                try { HandleEvent(id, (int)command, text, Encoding.UTF8.GetString(data)); }
                catch (Exception error)
                {
                    Report(new($"callback {(int)command}", error.Message, windows.GetValueOrDefault(id)?.Name, error));
                }
                break;
            default:
                throw new InvalidDataException(command == BrowserCommand.Fatal ? text : "Unexpected Chromium command.");
        }
    }
}
