using System.Buffers.Binary;
using System.Text.Json;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Verifies trusted worker boundaries separately from the native integration test.</summary>
public sealed class IpcIsolationTests
{
    /// <summary>Valid JSON payloads can grow when wrapped and serialized for the worker.</summary>
    [Fact]
    public void FullSizeEscapedUnicodeFitsWorkerEnvelope()
    {
        var large = new string('\u4e00', 1_600_000);
        var nested = new string('[', 63) + "\"" + large + "\"" + new string(']', 63);
        var args = JsonElement.Parse(nested);
        using var buffer = new MemoryStream();
        var type = IsolationJson.Default.IsolationRequest;
        IpcIsolation.Write(buffer, new IsolationRequest(1, new("main", "sharpite://localhost", "linux",
            "invoke", "echo", args, null, null, null)), type);
        buffer.Position = 0;
        var copy = IpcIsolation.Read(buffer, type);
        Assert.True(JsonElement.DeepEquals(args, copy!.Message.Data!.Value));
        Assert.Null(IpcIsolation.Read(buffer, type));
    }

    /// <summary>Reject frames outside the allowed size range before allocating a message.</summary>
    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(int.MaxValue)]
    public void InvalidLengthFails(int length)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, length);
        using var input = new MemoryStream(bytes);
        Assert.Throws<InvalidDataException>(() => IpcIsolation.Read(input, IsolationJson.Default.IsolationRequest));
    }

    /// <summary>Truncation cannot be interpreted as approval or EOF between messages.</summary>
    [Fact]
    public async Task PartialReplyIsRejected()
    {
        using var output = new MemoryStream([1, 0, 0]);
        using var input = new MemoryStream();
        var request = new IsolationRequest(1, new("main", "sharpite://localhost", "linux", "subscribe", "updates", null, null, null, null));
        await Assert.ThrowsAsync<EndOfStreamException>(() => IpcIsolation.ExchangeAsync(input, output, request, TestContext.Current.CancellationToken));
    }

    /// <summary>Worker paths are explicit. The host cannot search PATH for the worker.</summary>
    [Fact]
    public void RelativeExecutableRejected()
    {
        var window = new WindowOptions("probe");
        Assert.Throws<ArgumentException>(() => window.UseIpcIsolation("worker"));
        Assert.Null(window.IpcWorker);
    }

    /// <summary>A worker decision owns its payload even after the input document is disposed.</summary>
    [Fact]
    public void ReplacementIsIndependent()
    {
        IpcDecision decision;
        using (var json = JsonDocument.Parse("[42]")) decision = IpcDecision.Replace(json.RootElement);
        Assert.Equal(42, decision.Data!.Value[0].GetInt32());
        Assert.Throws<ArgumentException>(() => IpcDecision.Replace(default));
        Assert.False(IpcDecision.Deny.Allowed);
    }
}
