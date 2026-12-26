using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Sharpite.Tests;

public sealed partial class ManagedRuntimeTests
{
    private const string BinaryName = "test.binary";
    private const string BinaryStreamName = "test.binary-stream";
    private const string UploadName = "test.upload";
    private static readonly byte[] BinarySample = [0, 7, 128, 255];

    private static void RegisterBinaryBindings()
    {
        GeneratedBindings.Binary(BinaryName, null, true, (_, args, _, _) => ValueTask.FromResult(
            args.GetArrayLength() > 0 ? new BinaryResult(new byte[args[0].GetInt32()]) : new(BinarySample)));
        GeneratedBindings.BinaryStream(BinaryStreamName, null, true, (_, _, _, token) => ValueTask.FromResult(Read(token)));
        GeneratedBindings.Method(UploadName, null, true, 1, (_, args, _, input, _) =>
            ValueTask.FromResult(JsonSerializer.SerializeToElement(args[0].GetString() + Convert.ToHexString(input.Bytes.Span), Info<string>())));

        static async IAsyncEnumerable<BinaryResult> Read([EnumeratorCancellation] CancellationToken token)
        {
            yield return new(BinarySample);
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            yield return default;
        }
    }

    /// <summary>An invocation accepts an exact body from a single ticket owned by its document.</summary>
    [Fact]
    public async Task RawInputUsesOneTimeDocumentTickets()
    {
        await using var services = new ServiceCollection().BuildServiceProvider();
        var (doc, sent) = Create(services, new HashSet<Type>(), useBinaryUploads: true);
        var (other, _) = Create(services, new HashSet<Type>(), useBinaryUploads: true);
        try
        {
            doc.Receive(new("invoke", UploadName, 1, Json("""["bytes=",null]"""))
                { Binary = "upload", BinaryLength = BinarySample.Length });
            var reservation = await Next(sent);
            Assert.Equal(("upload", UploadName, 1L), (reservation.Kind, reservation.Name, reservation.Id));
            var ticket = Assert.IsType<string>(reservation.Data?.GetString());
            Assert.False(other.AcceptBinaryUpload(ticket, _ => throw new InvalidOperationException()));
            Assert.True(doc.AcceptBinaryUpload(ticket, expected => expected == BinarySample.Length ? BinarySample : null));
            Assert.False(doc.AcceptBinaryUpload(ticket, _ => throw new InvalidOperationException()));
            Assert.Equal("bytes=000780FF", (await Next(sent)).Data?.GetString());

            doc.Receive(new("invoke", UploadName, 2, Json("""["",null]""")) { Binary = "upload", BinaryLength = 1 });
            var cancelled = Assert.IsType<string>((await Next(sent)).Data?.GetString());
            doc.Receive(new("cancel", UploadName, 2));
            Assert.False(doc.AcceptBinaryUpload(cancelled, _ => throw new InvalidOperationException()));
            Assert.Equal("cancelled", (await Next(sent)).Error);

            doc.Receive(new("invoke", UploadName, 3, Json("""["",null]""")) { Binary = "upload", BinaryLength = 1 });
            var truncated = Assert.IsType<string>((await Next(sent)).Data?.GetString());
            Assert.False(doc.AcceptBinaryUpload(truncated, _ => []));
            Assert.False(doc.AcceptBinaryUpload(truncated, _ => throw new InvalidOperationException()));
            doc.Receive(new("cancel", UploadName, 3));
            Assert.Equal("cancelled", (await Next(sent)).Error);
        }
        finally
        {
            await doc.EndAsync();
            await other.EndAsync();
        }
    }

    /// <summary>Remote grants permit bounded inline arguments and preserve existing export checks.</summary>
    [Fact]
    public async Task RemoteBinaryInputsUseInlineTransportAndRespectGrants()
    {
        await using var services = new ServiceCollection().BuildServiceProvider();
        var (doc, sent) = Create(services, new HashSet<Type>(), new HashSet<string> { UploadName }, useBinaryUploads: true);
        var (denied, errors) = Create(services, new HashSet<Type>(), new HashSet<string>(), useBinaryUploads: true);
        try
        {
            var call = new Envelope("invoke", UploadName, 1, Json("""["bytes=","AAeA/w=="]"""))
                { Binary = "base64", BinaryLength = BinarySample.Length };
            doc.Receive(call);
            Assert.Equal("bytes=000780FF", (await Next(sent)).Data?.GetString());
            denied.Receive(call);
            Assert.Equal("forbidden", (await Next(errors)).Error);

            doc.Receive(call with { Id = 2, Data = Json("""["",null]"""), Binary = "upload" });
            Assert.Equal("invalid_call", (await Next(sent)).Error);
            doc.Receive(call with { Id = 3, BinaryLength = BinaryAssets.MaxInline + 1 });
            Assert.Equal("binary_limit", (await Next(sent)).Error);
            doc.Receive(call with { Id = 4, BinaryLength = 3 });
            Assert.Equal("invalid_call", (await Next(sent)).Error);
        }
        finally
        {
            await doc.EndAsync();
            await denied.EndAsync();
        }
    }

    /// <summary>A raw reply is available once, only to the document that called the binding.</summary>
    [Fact]
    public async Task BinaryRepliesUseOneTimeDocumentAssets()
    {
        await using var services = new ServiceCollection().BuildServiceProvider();
        var (doc, sent) = Create(services, new HashSet<Type>(), useBinaryAssets: true);
        var (other, _) = Create(services, new HashSet<Type>(), useBinaryAssets: true);
        try
        {
            doc.Receive(new("invoke", BinaryName, 1, Json("[]")));
            var reply = await Next(sent);
            Assert.Equal(("reply", BinaryName, 1L, "asset"), (reply.Kind, reply.Name, reply.Id, reply.Binary));
            var ticket = Assert.IsType<string>(reply.Data?.GetString());
            Assert.Equal(404, other.ReadBinaryAsset(ticket).Status);
            var asset = doc.ReadBinaryAsset(ticket);
            Assert.Equal("Cache-Control: no-store\r\n", asset.Headers);
            Assert.Equal((200, "application/octet-stream"), (asset.Status, asset.Mime));
            Assert.Equal(BinarySample, asset.Bytes);
            Assert.Equal(404, doc.ReadBinaryAsset(ticket).Status);
        }
        finally
        {
            await doc.EndAsync();
            await other.EndAsync();
        }
    }

    /// <summary>Stream cancellation revokes outstanding binary items.</summary>
    [Fact]
    public async Task CancellingABinaryStreamRevokesItsOutstandingItem()
    {
        await using var services = new ServiceCollection().BuildServiceProvider();
        var (doc, sent) = Create(services, new HashSet<Type>(), useBinaryAssets: true);
        try
        {
            doc.Receive(new("stream", BinaryStreamName, 1, Json("[]")));
            var first = await Next(sent);
            Assert.Equal(("stream-item", 1L, "asset"), (first.Kind, first.Sequence!.Value, first.Binary));
            var ticket = Assert.IsType<string>(first.Data?.GetString());
            doc.Receive(new("cancel", BinaryStreamName, 1));
            Assert.Equal(404, doc.ReadBinaryAsset(ticket).Status);
            Assert.Equal("cancelled", (await Next(sent)).Error);

            doc.Receive(new("invoke", BinaryName, 2, Json("[]")));
            var reply = await Next(sent);
            var retiringTicket = Assert.IsType<string>(reply.Data?.GetString());
            await doc.EndAsync();
            Assert.Equal(404, doc.ReadBinaryAsset(retiringTicket).Status);
        }
        finally { await doc.EndAsync(); }
    }

    /// <summary>Granted remote bindings deliver bounded inline bytes without creating an asset.</summary>
    [Fact]
    public async Task RemoteBinaryRepliesUseBoundedInlineTransport()
    {
        await using var services = new ServiceCollection().BuildServiceProvider();
        var (doc, sent) = Create(services, new HashSet<Type>(), new HashSet<string> { BinaryName }, useBinaryAssets: true);
        try
        {
            doc.Receive(new("invoke", BinaryName, 1, Json("[]")));
            var result = await Next(sent);
            Assert.Equal("base64", result.Binary);
            Assert.Equal(BinarySample, Convert.FromBase64String(Assert.IsType<string>(result.Data?.GetString())));
            doc.Receive(new("invoke", BinaryName, 2, Json($"[{BinaryAssets.MaxInline + 1}]")));
            Assert.Equal("binary_limit", (await Next(sent)).Error);
            doc.Receive(new("stream", BinaryStreamName, 3, Json("[]")));
            Assert.Equal("forbidden", (await Next(sent)).Error);
        }
        finally { await doc.EndAsync(); }
    }

    /// <summary>Binary handoffs snapshot mutable data and limit the number of unclaimed assets.</summary>
    [Fact]
    public void BinaryAssetStoreBoundsOutstandingSnapshots()
    {
        using var assets = new BinaryAssets(TimeProvider.System);
        byte[] reusable = [20, 40];
        var first = assets.Stage(1, BinaryName, reusable);
        Array.Clear(reusable);
        for (int i = 2; i <= 64; ++i) assets.Stage(i, BinaryName, default);
        Assert.Throws<BinaryLimitException>(() => assets.Stage(65, BinaryName, default));
        Assert.Equal(new byte[] { 20, 40 }, assets.Claim(first).Bytes);
        Assert.Equal(200, assets.Claim(assets.Stage(65, BinaryName, default)).Status);
    }

    /// <summary>A late expiry callback retires only the ticket that created it.</summary>
    [Fact]
    public void ExpiredBinaryAssetCannotBeClaimed()
    {
        var clock = new SmokeClock();
        using var assets = new BinaryAssets(clock);
        var old = assets.Stage(1, BinaryName, BinarySample);
        var current = assets.Stage(2, BinaryName, BinarySample);
        clock.Fire(0);
        Assert.Equal(404, assets.Claim(old).Status);
        Assert.Equal(BinarySample, assets.Claim(current).Bytes);
        clock.Fire(1);
        Assert.Equal(404, assets.Claim(current).Status);
    }
}
