using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Sharpite.Tests;

public sealed partial class ManagedRuntimeTests
{
    private const string StreamName = "test.stream";

    private static void RegisterStreamBinding()
    {
        GeneratedBindings.Stream(StreamName, typeof(StreamProbe), false,
            (services, args, _, token) => ValueTask.FromResult(services.GetRequiredService<StreamProbe>().Read(args[0].GetBoolean(), token)),
            Info<int>());
        GeneratedBindings.Error<MissingFiles, string[]>(StreamName, "MissingFiles", Info<string[]>());
    }

    private sealed class StreamProbe : IDisposable
    {
        internal int Items;
        internal bool EnumeratorDisposed;
        internal bool ScopeDisposed;

        internal async IAsyncEnumerable<int> Read(bool fail, [EnumeratorCancellation] CancellationToken token)
        {
            try
            {
                yield return Interlocked.Increment(ref Items);
                await Task.Yield();
                token.ThrowIfCancellationRequested();
                if (fail) throw new MissingFiles(["one.zip"]);
                yield return Interlocked.Increment(ref Items);
            }
            finally { EnumeratorDisposed = true; }
        }

        public void Dispose() => ScopeDisposed = true;
    }

    /// <summary>A stream only advances for its next numbered pull and cleans up before completing.</summary>
    [Fact]
    public async Task StreamProducesOneItemPerMatchingPull()
    {
        var probe = new StreamProbe();
        await using var services = new ServiceCollection().AddScoped(_ => probe).BuildServiceProvider();
        var (doc, sent) = Create(services, new HashSet<Type> { typeof(StreamProbe) });
        try
        {
            doc.Receive(new("stream", StreamName, 1, Json("[false]")));
            await CheckItem(1);
            var secondPull = new Envelope("stream-next", StreamName, 1) { Sequence = 2 };
            doc.Receive(secondPull with { Name = "test.explicit" });
            doc.Receive(secondPull with { Id = 2 });
            doc.Receive(secondPull with { Sequence = 3 });
            Assert.Equal(1, Volatile.Read(ref probe.Items));
            doc.Receive(secondPull);
            doc.Receive(secondPull);
            await CheckItem(2);
            Assert.False(probe.EnumeratorDisposed);

            doc.Receive(secondPull with { Sequence = 3 });
            var done = await Next(sent);
            Assert.Equal(("reply", StreamName, 1L), (done.Kind, done.Name, done.Id));
            Assert.Null(done.Error);
            Assert.Equal("null", done.Data?.GetRawText() ?? "null");
            Assert.True(probe.EnumeratorDisposed);
            Assert.Empty(sent);
        }
        finally { await doc.EndAsync(); }
        Assert.True(probe.ScopeDisposed);

        async Task CheckItem(int expected)
        {
            var item = await Next(sent);
            Assert.Equal(("stream-item", StreamName, 1L, (long?)expected), (item.Kind, item.Name, item.Id, item.Sequence));
            Assert.Equal(expected, item.Data?.GetInt32());
            Assert.Equal(expected, Volatile.Read(ref probe.Items));
        }
    }

    /// <summary>Cancellation, expiration and retirement dispose a waiting enumerator.</summary>
    /// <param name="end">The signal that ends the suspended stream.</param>
    [Theory]
    [InlineData("cancel")]
    [InlineData("deadline")]
    [InlineData("retire")]
    public async Task StreamDisposesWhenTheConsumerStops(string end)
    {
        var probe = new StreamProbe();
        var clock = new ManualDeadline();
        await using var services = new ServiceCollection().AddScoped(_ => probe).BuildServiceProvider();
        var (doc, sent) = Create(services, new HashSet<Type> { typeof(StreamProbe) }, clock: clock);
        try
        {
            doc.Receive(new("stream", StreamName, 1, Json("[false]")));
            Assert.Equal(1, (await Next(sent)).Data?.GetInt32());
            if (end == "retire") await doc.EndAsync();
            else
            {
                if (end == "cancel") doc.Receive(new("cancel", StreamName, 1));
                else clock.Expire();
                Assert.Equal("cancelled", (await Next(sent)).Error);
            }
            Assert.True(probe.EnumeratorDisposed);
            Assert.Equal(1, Volatile.Read(ref probe.Items));
            Assert.Empty(sent);
        }
        finally { await doc.EndAsync(); }
        Assert.True(probe.ScopeDisposed);
    }

    /// <summary>Streams reuse method permissions and declaration-scoped errors.</summary>
    [Fact]
    public async Task StreamUsesExportPermissionsAndDeclaredErrors()
    {
        await using var services = new ServiceCollection().AddScoped(_ => new StreamProbe()).BuildServiceProvider();
        var exposed = new HashSet<Type> { typeof(StreamProbe) };
        var (denied, rejected) = Create(services, exposed, new HashSet<string>());
        var start = new Envelope("stream", StreamName, 1, Json("[true]"));
        var (allowed, replies) = Create(services, exposed, new HashSet<string> { StreamName });
        try
        {
            denied.Receive(start);
            Assert.Equal("forbidden", (await Next(rejected)).Error);
            allowed.Receive(start with { Kind = "invoke" });
            Assert.Equal("invalid_call", (await Next(replies)).Error);
            allowed.Receive(start);
            Assert.Equal(1, (await Next(replies)).Data?.GetInt32());
            allowed.Receive(new("stream-next", StreamName, 1) { Sequence = 2 });
            var failure = await Next(replies);
            Assert.Equal("binding_error", failure.Error);
            Assert.Equal("MissingFiles", failure.Data?.GetProperty("type").GetString());
            Assert.Equal("one.zip", failure.Data?.GetProperty("details")[0].GetString());
        }
        finally
        {
            await denied.EndAsync();
            await allowed.EndAsync();
        }
    }
}
