namespace Sharpite;

/// <summary>Provides the embedded Blazor runtime independently of any document or renderer.</summary>
internal sealed class RazorAssets : IComponentAssets
{
    private static readonly byte[] Script = LoadScript();
    private static readonly byte[] Modules = "[]"u8.ToArray();

    public byte[]? Read(string key) => key switch
    {
        "_framework/blazor.webview.js" => Script,
        "_framework/blazor.modules.json" => Modules,
        _ => null
    };

    private static byte[] LoadScript()
    {
        using var stream = typeof(RazorAssets).Assembly.GetManifestResourceStream("Sharpite.Razor.Script")
            ?? throw new InvalidOperationException("The Blazor WebView script was not embedded.");
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }
}
