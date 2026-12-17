using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Sharpite.Tests;

public sealed partial class ManagedRuntimeTests
{
    private const string Conditional = "test.conditional";

    private static void RegisterConditionalBinding()
    {
        GeneratedBindings.Method(Conditional, null, true, async (_, args, _) =>
        {
            await Task.Yield();
            return args[0].GetString() switch
            {
                "declared" => throw new MissingFiles(["one.zip"]),
                "private" => throw new IOException("internal file path"),
                "cancel" => throw new OperationCanceledException(),
                _ => args[1]
            };
        });
        GeneratedBindings.Error<MissingFiles, string[]>(Conditional, "MissingFiles", Info<string[]>());
    }

    /// <summary>A declaration only changes a matching exception, even when a call ID is reused after failure.</summary>
    [Fact]
    public async Task DeclaredErrorsPreserveSuccessfulValues()
    {
        await using var services = new ServiceCollection().BuildServiceProvider();
        var (doc, sent) = Create(services, new HashSet<Type>());
        try
        {
            var call = new Envelope("invoke", Conditional, 1);
            (string Action, string Error)[] failures =
                [("declared", "binding_error"), ("private", "call_failed"), ("cancel", "cancelled")];
            foreach (var (action, expected) in failures)
            {
                doc.Receive(call with { Data = JsonSerializer.SerializeToElement(new[] { action }) });
                var failure = await Next(sent);
                Assert.Equal(expected, failure.Error);
                if (action == "declared")
                    Assert.Equal("missing", failure.Data!.Value.GetProperty("code").GetString());
                else
                    Assert.Null(failure.Data);

                foreach (var value in new[] { "false", "0", "[]", "null", """{"error":"binding_error","code":"missing"}""" })
                {
                    doc.Receive(call with { Data = Json($"""["ok",{value}]""") });
                    var reply = await Next(sent);
                    Assert.Null(reply.Error);
                    Assert.Equal(value, reply.Data?.GetRawText() ?? "null");
                }
            }
        }
        finally { await doc.EndAsync(); }
    }

    /// <summary>Invalid argument containers never dispatch a method or consume a pending call slot.</summary>
    /// <param name="seed">Seed for reproducing the generated argument values.</param>
    [Theory]
    [InlineData(173)]
    [InlineData(6219)]
    public async Task MalformedInvocationsLeaveTheBridgeUsable(int seed)
    {
        await using var services = new ServiceCollection().BuildServiceProvider();
        var (doc, sent) = Create(services, new HashSet<Type>());
        var random = new Random(seed);
        try
        {
            var call = new Envelope("invoke", "test.explicit");
            for (var id = 1; id <= 300; id++)
            {
                var bytes = new byte[random.Next(64)];
                random.NextBytes(bytes);
                var text = Convert.ToBase64String(bytes);
                JsonElement? invalid = (id % 6) switch
                {
                    0 => null,
                    1 => Json("null"),
                    2 => JsonSerializer.SerializeToElement(random.NextInt64()),
                    3 => JsonSerializer.SerializeToElement(random.Next(2) == 1),
                    4 => JsonSerializer.SerializeToElement(text),
                    _ => JsonSerializer.SerializeToElement(new { args = new[] { text } })
                };
                doc.Receive(call with { Id = id, Data = invalid });
                Assert.True(sent.TryDequeue(out var rejection));
                Assert.Equal(new Envelope("reply", call.Name, id, Error: "invalid_call", DocumentId: "doc-1"), rejection);
                Assert.Empty(sent);
            }
            doc.Receive(call with { Id = 300, Data = Json("[]") });
            Assert.Equal("explicit", (await Next(sent)).Data?.GetString());
        }
        finally { await doc.EndAsync(); }
    }

    /// <summary>Duplicate and nonpositive IDs never displace a pending call or generate an extra reply.</summary>
    [Fact]
    public async Task InvocationLimitPreservesPendingCalls()
    {
        await using var services = new ServiceCollection().BuildServiceProvider();
        var (doc, sent) = Create(services, new HashSet<Type>());
        try
        {
            var call = new Envelope("invoke", "test.explicit", Data: Json("[]"));
            var ids = Enumerable.Range(1, 256).ToArray();
            new Random(173).Shuffle(ids);
            // Completions stay queued until Next pumps the dispatcher, even if a worker finishes early.
            foreach (var id in ids)
            {
                doc.Receive(call with { Id = id });
                doc.Receive(call with { Id = id, Name = "test.private" });
                doc.Receive(call with { Id = -id });
            }
            doc.Receive(call with { Id = 0 });
            Assert.Empty(sent);
            doc.Receive(call with { Id = 257 });
            var overflow = await Next(sent);
            Assert.Equal(257, overflow.Id);
            Assert.Equal("invalid_call", overflow.Error);

            var remaining = ids.Select(id => (long)id).ToHashSet();
            while (remaining.Count > 0)
            {
                var reply = await Next(sent);
                Assert.True(remaining.Remove(reply.Id), $"Unexpected reply ID {reply.Id}");
                Assert.Null(reply.Error);
                Assert.Equal("explicit", reply.Data?.GetString());
            }
            doc.Receive(call with { Id = 257 });
            var retry = await Next(sent);
            Assert.Equal(257, retry.Id);
            Assert.Equal("explicit", retry.Data?.GetString());
            Assert.Empty(sent);
        }
        finally { await doc.EndAsync(); }
    }

    private static Envelope HandlerFailure(long id, string reason, string name = "test.request") =>
        new("failure", name, id, JsonSerializer.SerializeToElement(reason));

    private static Envelope HandlerResult(long id, JsonElement data) => new("result", "test.request", id, data);

    /// <summary>Only the matching request fails, without disclosing handler diagnostics to the caller.</summary>
    [Fact]
    public async Task HandlerFailuresStayWithTheirRequest()
    {
        await using var services = new ServiceCollection().BuildServiceProvider();
        var (doc, sent) = Create(services, new HashSet<Type>());
        Task<string> Request(int id) =>
            doc.RequestAsync(new TestRequest(id), TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        try
        {
            var first = Request(1);
            var firstId = (await Next(sent)).Id;
            var other = Request(2);
            var otherId = (await Next(sent)).Id;
            doc.Receive(HandlerFailure(firstId, "handler_failed", "other.request"));
            doc.Receive(HandlerFailure(otherId, "private diagnostics"));
            var failed = await Assert.ThrowsAsync<InvalidOperationException>(() => other);
            Assert.Equal("Frontend handler failed.", failed.Message);
            doc.Receive(HandlerFailure(firstId, "no_handler"));
            var missing = await Assert.ThrowsAsync<InvalidOperationException>(() => first);
            Assert.Equal("Frontend handler missing.", missing.Message);

            var malformed = Request(3);
            doc.Receive(HandlerResult((await Next(sent)).Id, Json("{}")));
            await Assert.ThrowsAsync<JsonException>(() => malformed);
            var retry = Request(4);
            var retryId = (await Next(sent)).Id;
            doc.Receive(HandlerResult(firstId, Json("\"late\"")));
            doc.Receive(HandlerResult(retryId, Json("\"recovered\"")));
            Assert.Equal("recovered", await retry);
        }
        finally { await doc.EndAsync(); }
    }

    /// <summary>Reaching the request limit rejects only the overflow and releases space after a failure.</summary>
    [Fact]
    public async Task RequestLimitRecoversAfterFailure()
    {
        await using var services = new ServiceCollection().BuildServiceProvider();
        var (doc, sent) = Create(services, new HashSet<Type>());
        Task<string> Request(int id) =>
            doc.RequestAsync(new TestRequest(id), TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        var pending = Enumerable.Range(1, 256).Select(Request).ToArray();
        try
        {
            var ids = sent.Select(message => message.Id).ToArray();
            Assert.Equal(256, ids.Distinct().Count());
            sent.Clear();
            var overflow = await Assert.ThrowsAsync<InvalidOperationException>(() => Request(257));
            Assert.Equal("Too many pending requests.", overflow.Message);
            Assert.Empty(sent);
            doc.Receive(HandlerFailure(ids[0], "handler_failed"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => pending[0]);
            var retry = Request(258);
            var replacement = Assert.Single(sent);
            Assert.DoesNotContain(replacement.Id, ids);
            doc.Receive(HandlerResult(replacement.Id, Json("\"ok\"")));
            Assert.Equal("ok", await retry);
        }
        finally { await doc.EndAsync(); }
        var remaining = pending.Skip(1).ToArray();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.WhenAll(remaining));
        Assert.All(remaining, task => Assert.True(task.IsCanceled));
    }
}
