using System.Text.Json;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks strict parsing and precedence of declarative binding capabilities.</summary>
public sealed class BindingCapabilitiesTests
{
    private const string Permissions = """
        {"version":1,"permissions":[
          {"id":"notes.read","effect":"allow","operation":"invoke","commands":["title","body"]},
          {"id":"hide-body","effect":"deny","operation":"invoke","commands":["body"]}
        ]}
        """;
    private const string App = """
        {"version":1,"capabilities":[
          {"id":"safe","windows":["main"],"origins":["sharpite://localhost"],"platforms":["macos"],"permissions":["hide-body"]},
          {"id":"list","windows":["main","detail"],"origins":["sharpite://localhost"],"platforms":["macos","linux"],"permissions":["notes.read"]}
        ]}
        """;

    /// <summary>Grants are scoped to all selectors and denials take priority across grants.</summary>
    [Fact]
    public void IntersectsSelectorsAndRejectsOtherOperations()
    {
        var policy = BindingCapabilities.FromJson(App, Permissions);
        var call = new BindingPolicyContext("main", "sharpite://localhost", "macos", "title", "invoke", null, null);
        Assert.True(policy.Allows(call));
        Assert.False(policy.Allows(call with { Command = "body" }));
        Assert.True(policy.Allows(call with { Command = "body", WindowName = "detail" }));
        Assert.True(policy.Allows(call with { Command = "body", Platform = "linux" }));
        Assert.False(policy.Allows(call with { Command = "missing" }));
        Assert.False(policy.Allows(call with { SourceOrigin = "sharpite://localhost.example" }));
        Assert.False(policy.Allows(call with { WindowName = "Main" }));
        Assert.False(policy.Allows(call with { Platform = "windows" }));
        Assert.False(policy.Allows(call with { Operation = "stream" }));
        Assert.False(BindingCapabilities.FromJson("""{"version":1,"capabilities":[]}""").Allows(call));
    }

    /// <summary>Ambiguous, malformed and unsupported manifests cannot silently enable bindings.</summary>
    [Theory]
    [InlineData("notes.read", "typo")]
    [InlineData("\"version\":1", "\"version\":2")]
    [InlineData("\"version\":1", "\"version\":1,\"version\":1")]
    [InlineData("origins", "origin")]
    [InlineData("sharpite://localhost", "https://example.com/path")]
    [InlineData("sharpite://localhost", "https://name@example.com")]
    [InlineData("macos", "unknown")]
    [InlineData("\"main\"", "null")]
    [InlineData("main", "*")]
    [InlineData("safe", "list")]
    public void RejectsInvalidCapabilities(string before, string after) =>
        Assert.Throws<JsonException>(() => BindingCapabilities.FromJson(App.Replace(before, after), Permissions));

    /// <summary>Every permission ID must be unique, even across separately bundled plugins.</summary>
    [Fact]
    public void RejectsAmbiguousOrUnrecognizedPluginRules()
    {
        Assert.Throws<JsonException>(() => BindingCapabilities.FromJson(App, Permissions, Permissions));
        Assert.Throws<JsonException>(() => BindingCapabilities.FromJson(App, Permissions.Replace("deny", "maybe")));
        Assert.Throws<JsonException>(() => BindingCapabilities.FromJson(App, Permissions.Replace("invoke", "unknown")));
        Assert.Throws<JsonException>(() => BindingCapabilities.FromJson(App, Permissions.Replace("title", "desktop:http.fetch")));
    }
}
