using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Exercises authorization at the document boundary.</summary>
public sealed class BindingPolicyTests
{
    private sealed record PolicyEvent(string Value) : IEvent;
    private sealed record PolicyRequest(string Value) : IRequest<string>;
    static BindingPolicyTests()
    {
        var json = new JsonSerializerOptions { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
        GeneratedBindings.Method("policy.read", null, true, (_, _, _) => ValueTask.FromResult(JsonSerializer.SerializeToElement("ok")));
        GeneratedBindings.Event<PolicyEvent>("policy.event", (JsonTypeInfo<PolicyEvent>)json.GetTypeInfo(typeof(PolicyEvent)));
        GeneratedBindings.Request<PolicyRequest, string>("policy.request", (JsonTypeInfo<PolicyRequest>)json.GetTypeInfo(typeof(PolicyRequest)), (JsonTypeInfo<string>)json.GetTypeInfo(typeof(string)));
    }

    /// <summary>Generated modules can register in parallel while other pages resolve methods.</summary>
    [Fact]
    public void ConcurrentRegistrationPreservesExportsAndRejectsDuplicates()
    {
        var prefix = "parallel." + Guid.NewGuid().ToString("N") + ".";
        var exposed = new HashSet<Type>();
        static ValueTask<JsonElement> Invoke(IServiceProvider _, JsonElement args, CancellationToken token) =>
            ValueTask.FromResult(args);
        Parallel.For(0, 256, index =>
        {
            GeneratedBindings.Method(prefix + index, null, true, Invoke);
            Assert.NotNull(GeneratedBindings.Find("policy.read", exposed));
        });
        for (int i = 0; i < 256; i++)
            Assert.NotNull(GeneratedBindings.Find(prefix + i, exposed));
        Assert.Throws<ArgumentException>(() => GeneratedBindings.Method(prefix + 1, null, true, Invoke));
    }

    /// <summary>Denials apply to calls and later outgoing traffic.</summary>
    [Fact]
    public async Task DeniesCallsAndRechecksSubscribedEventsAndRequests()
    {
        using var app = SharpiteApp.CreateBuilder().Build();
        bool allow = true;
        BindingPolicyContext? seen = null;
        var options = new WindowOptions("editor").UseBindingPolicy(context => { seen = context; return allow; });
        var owner = new Window(app, 1, options, null, null);
        var messages = new List<Envelope>();
        var document = new Document(app.Services, app.Exports, null, "doc", action => action(),
            value => messages.Add(JsonSerializer.Deserialize(value, BridgeJson.Default.Envelope)!), owner: owner);
        try
        {
            allow = false;
            var args = JsonSerializer.SerializeToElement(new object?[] { null, "safe" });
            document.Receive(new Envelope("invoke", "policy.read", 1, args) { Omitted = "10" });
            Assert.Equal("forbidden", Assert.Single(messages).Error);
            Assert.Equal("invoke", seen!.Operation);
            Assert.Equal("10", seen.Omitted);
            Assert.Equal("safe", seen.Arguments!.Value[1].GetString());
            messages.Clear();
            allow = true;
            document.Receive(new("subscribe", "policy.event"));
            allow = false;
            document.Emit(new PolicyEvent("private"));
            Assert.Empty(messages);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => document.RequestAsync(new PolicyRequest("private"), TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken));
            Assert.Empty(messages);
            options.UseBindingPolicy(_ => throw new InvalidOperationException("private"));
            document.Receive(new("invoke", "policy.read", 2, args));
            Assert.Equal("forbidden", Assert.Single(messages).Error);
        }
        finally { await document.EndAsync(); }
    }
}
