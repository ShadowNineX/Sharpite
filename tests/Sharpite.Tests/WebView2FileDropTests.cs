using System.Text.Json;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks the opt-in WebView2 file-drop bridge and its private document header.</summary>
public sealed class WebView2FileDropTests
{
    /// <summary>A renderer message can carry identity. The native file objects carry the paths.</summary>
    [Fact]
    public void HeaderMustMatchTheActiveDocumentAndContainNoPathPayload()
    {
        const string secret = "drop-fixture-secret";
        var envelope = new Envelope("file-drop", DocumentId: "current", Secret: secret);
        bool Accept(Envelope message) => BridgeScript.IsBrowserFileDrop(
            JsonSerializer.Serialize(message, BridgeJson.Default.Envelope), secret, "current");

        Assert.True(Accept(envelope));
        Assert.False(Accept(envelope with { DocumentId = "retired" }));
        Assert.False(Accept(envelope with { Secret = "untrusted" }));
        Assert.False(Accept(envelope with { Kind = "invoke" }));
        Assert.False(Accept(envelope with { Name = "files" }));
        Assert.False(Accept(envelope with { Id = 1 }));
        Assert.False(Accept(envelope with { Data = JsonSerializer.SerializeToElement("C:\\example.txt", BridgeJson.Default.String) }));
        Assert.False(BridgeScript.IsBrowserFileDrop("invalid-json", secret, "current"));
    }
}
