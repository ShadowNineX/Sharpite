using System.Security.Cryptography;
using System.Text.Json;

namespace Sharpite;

internal static class BridgeScript
{
    private static readonly Lazy<string> Template = new(() =>
    {
        using var js = new StreamReader(typeof(BridgeScript).Assembly.GetManifestResourceStream("Sharpite.Bridge")!);
        return js.ReadToEnd();
    });

    internal static string CreateSecret() => Convert.ToHexString(RandomNumberGenerator.GetBytes(24));

    internal static string Build(string[] origins, string secret, bool borderless = false,
        bool trace = false, bool rawUpload = false, bool razor = false, bool messagePort = false,
        bool windowControls = false, bool server = false, bool browserFileDrops = false)
    {
        var allowed = string.Join(" || ", origins.Select(origin =>
            "location.protocol + '//' + location.host === " + JsonSerializer.Serialize(origin, BridgeJson.Default.String)));
        return Template.Value.Replace("SHARPITE_ALLOWED", allowed.Length > 0 ? $"({allowed})" : "false")
            .Replace("SHARPITE_BORDERLESS", borderless ? "true" : "false")
            .Replace("SHARPITE_WINDOW_CONTROLS", windowControls ? "true" : "false")
            .Replace("SHARPITE_BROWSER_FILE_DROPS", browserFileDrops ? "true" : "false")
            .Replace("SHARPITE_TRACE", trace ? "true" : "false")
            .Replace("SHARPITE_RAW_UPLOAD", rawUpload ? "true" : "false")
            .Replace("SHARPITE_RAZOR", razor ? "true" : "false")
            .Replace("SHARPITE_MESSAGE_PORT", messagePort ? "true" : "false")
            .Replace("SHARPITE_SERVER", server ? "true" : "false")
            .Replace("%%secret%%", secret);
    }

    internal static Envelope? ReadMessage(string text, string secret)
    {
        if (text.Length > 2_000_000) return null;
        try
        {
            var message = JsonSerializer.Deserialize(text, BridgeJson.Default.Envelope);
            return message?.Secret == secret && message.DocumentId is { Length: > 0 and < 96 } && message.Name is not null
                ? message : null;
        }
        catch (JsonException) { return null; }
    }

    internal static bool IsBrowserFileDrop(string header, string secret, string documentId) =>
        ReadMessage(header, secret) is { Kind: "file-drop", Name: "", Id: 0, Data: null } message &&
        StringComparer.Ordinal.Equals(documentId, message.DocumentId);
}
