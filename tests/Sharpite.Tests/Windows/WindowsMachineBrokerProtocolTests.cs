using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Qualifies Windows machine handoff framing entirely in memory.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsMachineBrokerProtocolTests
{
    private const byte Envelope = 1;
    private const byte Package = 2;
    private const byte Ready = 3;
    private const byte Commit = 4;
    private const int HeaderSize = 14;

    /// <summary>A valid Ready decision transfers the stage only on Commit.</summary>
    /// <param name="commit">Whether the client requests Commit or Abort.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReadyDecisionTransfersOrDisposesThePreparedStage(bool commit)
    {
        if (!OperatingSystem.IsWindows()) return;
        var fixture = new Fixture();
        using var toBroker = new MemoryChannel();
        using var toClient = new MemoryChannel();
        using var source = new MemoryStream(fixture.Payload);
        using var timeout = Deadline();
        var receive = WindowsMachineBrokerProtocol.ReceiveAsync(toBroker, toClient, fixture.Policy, fixture.Prepare, timeout.Token);
        var reported = await WindowsMachineBrokerProtocol.SendAsync(toClient, toBroker, fixture.Envelope,
            fixture.Payload.Length, source, _ =>
            {
                Assert.NotNull(fixture.Prepared);
                Assert.Equal(0, fixture.Prepared.Disposals);
                return ValueTask.FromResult(commit);
            }, timeout.Token);
        Assert.Equal(commit, reported);
        var transferred = await receive;
        Assert.NotNull(fixture.Prepared);
        if (commit)
        {
            Assert.NotNull(transferred);
            Assert.Same(fixture.Prepared, transferred);
            Assert.Equal(0, transferred.Disposals);
            transferred.Dispose();
        }
        else Assert.Null(transferred);
        Assert.Equal(1, fixture.Prepared.Disposals);
    }

    /// <summary>Malformed requests are rejected before creating a protected stage or issuing Ready.</summary>
    /// <param name="caseName">The wire error to exercise.</param>
    [Theory]
    [InlineData("wrong-first-frame")]
    [InlineData("oversized-envelope")]
    [InlineData("wrong-version")]
    [InlineData("unsigned-envelope")]
    [InlineData("declared-short")]
    [InlineData("declared-surplus")]
    public async Task RejectsInvalidAuthorizationAndLengthBeforePreparation(string caseName)
    {
        if (!OperatingSystem.IsWindows()) return;
        var fixture = new Fixture();
        byte[] wire = caseName switch
        {
            "wrong-first-frame" => Header(Commit, 16),
            "oversized-envelope" => Header(Envelope, UpdateManifest.MaximumEnvelopeBytes + 1),
            "wrong-version" => Header(Envelope, fixture.Envelope.Length, version: 2),
            "unsigned-envelope" => [.. Header(Envelope, 2), .. "{}"u8],
            "declared-short" => [.. Frame(Envelope, fixture.Envelope), .. Header(Package, fixture.Payload.Length - 1)],
            "declared-surplus" => [.. Frame(Envelope, fixture.Envelope), .. Header(Package, fixture.Payload.Length + 1)],
            _ => throw new ArgumentOutOfRangeException(nameof(caseName))
        };
        using var input = new MemoryStream(wire);
        using var output = new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(() => WindowsMachineBrokerProtocol.ReceiveAsync(input,
            output, fixture.Policy, fixture.Prepare, TestContext.Current.CancellationToken));
        Assert.Null(fixture.Prepared);
        Assert.Equal(0, output.Length);
    }

    /// <summary>Physical EOF during the envelope or package cannot produce Ready.</summary>
    /// <param name="envelope">Whether the envelope rather than the package is truncated.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RejectsTruncatedFrame(bool envelope)
    {
        if (!OperatingSystem.IsWindows()) return;
        var fixture = new Fixture();
        byte[] bytes = envelope ? [.. Header(Envelope, fixture.Envelope.Length), .. fixture.Envelope.AsSpan(0, 3)] :
            [.. Frame(Envelope, fixture.Envelope), .. Header(Package, fixture.Payload.Length), .. fixture.Payload.AsSpan(0, 3)];
        using var input = new MemoryStream(bytes);
        using var output = new MemoryStream();
        await Assert.ThrowsAsync<EndOfStreamException>(() => WindowsMachineBrokerProtocol.ReceiveAsync(input, output,
            fixture.Policy, fixture.Prepare, TestContext.Current.CancellationToken));
        Assert.Null(fixture.Prepared);
        Assert.Equal(0, output.Length);
    }

    /// <summary>An unfinished package cannot be acknowledged even if a stage callback returns an object.</summary>
    [Fact]
    public async Task DisposesAStageReturnedBeforeItsPackageFrameWasConsumed()
    {
        if (!OperatingSystem.IsWindows()) return;
        var fixture = new Fixture();
        using var input = new MemoryStream(fixture.Request());
        using var output = new MemoryStream();
        var incomplete = new TrackedStage();
        await Assert.ThrowsAsync<InvalidDataException>(() => WindowsMachineBrokerProtocol.ReceiveAsync(input, output,
            fixture.Policy, (_, _, _) => Task.FromResult(incomplete), TestContext.Current.CancellationToken));
        Assert.Equal(1, incomplete.Disposals);
        Assert.Equal(0, output.Length);
    }

    /// <summary>Unframed surplus bytes or invalid control frames after the package cannot commit a stage.</summary>
    /// <param name="surplus">Whether the next bytes are malformed rather than a wrong control kind.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RejectsSurplusWireBytesAndWrongControlSequence(bool surplus)
    {
        if (!OperatingSystem.IsWindows()) return;
        var fixture = new Fixture();
        byte[] control = surplus ? new byte[HeaderSize] : Frame(Ready, new byte[16]);
        using var input = new MemoryStream([.. fixture.Request(), .. control]);
        using var output = new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(() => WindowsMachineBrokerProtocol.ReceiveAsync(input, output,
            fixture.Policy, fixture.Prepare, TestContext.Current.CancellationToken));
        Assert.NotNull(fixture.Prepared);
        Assert.Equal(1, fixture.Prepared.Disposals);
    }

    /// <summary>A syntactically valid Commit must echo the receipt for the active Ready.</summary>
    [Fact]
    public async Task RejectsACommitWithAnIncorrectReadyReceipt()
    {
        if (!OperatingSystem.IsWindows()) return;
        var fixture = new Fixture();
        using var toBroker = new MemoryChannel();
        using var toClient = new MemoryChannel();
        using var timeout = Deadline();
        var receive = WindowsMachineBrokerProtocol.ReceiveAsync(toBroker, toClient, fixture.Policy, fixture.Prepare, timeout.Token);
        await toBroker.WriteAsync(fixture.Request(), timeout.Token);
        var ready = new byte[HeaderSize + 16];
        await toClient.ReadExactlyAsync(ready, timeout.Token);
        Assert.Equal(Ready, ready[5]);
        ready[HeaderSize] ^= 0x80;
        await toBroker.WriteAsync(Frame(Commit, ready.AsSpan(HeaderSize)), timeout.Token);
        await Assert.ThrowsAsync<InvalidDataException>(() => receive);
        Assert.NotNull(fixture.Prepared);
        Assert.Equal(1, fixture.Prepared.Disposals);
    }

    /// <summary>A client-side surplus is rejected and closing the failed stream releases a prepared stage.</summary>
    [Fact]
    public async Task RejectsExtraSourceBytesAndCleansUpAfterDisconnect()
    {
        if (!OperatingSystem.IsWindows()) return;
        var fixture = new Fixture();
        using var toBroker = new MemoryChannel();
        using var toClient = new MemoryChannel();
        using var oversized = new MemoryStream([.. fixture.Payload, 0x42]);
        using var timeout = Deadline();
        var receive = WindowsMachineBrokerProtocol.ReceiveAsync(toBroker, toClient, fixture.Policy, fixture.Prepare, timeout.Token);
        await Assert.ThrowsAsync<InvalidDataException>(() => WindowsMachineBrokerProtocol.SendAsync(toClient, toBroker,
            fixture.Envelope, fixture.Payload.Length, oversized, _ => throw new InvalidOperationException("Unexpected Ready decision."), timeout.Token));
        toBroker.Complete();
        await Assert.ThrowsAsync<EndOfStreamException>(() => receive);
        Assert.NotNull(fixture.Prepared);
        Assert.Equal(1, fixture.Prepared.Disposals);
    }

    /// <summary>Cancellation after Ready releases the pending stage on the broker side.</summary>
    [Fact]
    public async Task CancellationWhileWaitingForCommitDisposesStage()
    {
        if (!OperatingSystem.IsWindows()) return;
        var fixture = new Fixture();
        using var toBroker = new MemoryChannel();
        using var toClient = new MemoryChannel();
        using var source = new MemoryStream(fixture.Payload);
        using var timeout = Deadline();
        var receive = WindowsMachineBrokerProtocol.ReceiveAsync(toBroker, toClient, fixture.Policy, fixture.Prepare, timeout.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WindowsMachineBrokerProtocol.SendAsync(toClient, toBroker,
            fixture.Envelope, fixture.Payload.Length, source, _ =>
            {
                timeout.Cancel();
                return ValueTask.FromResult(true);
            }, timeout.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => receive);
        Assert.NotNull(fixture.Prepared);
        Assert.Equal(1, fixture.Prepared.Disposals);
    }

    /// <summary>Cancellation after staging but before Ready releases the stage without issuing a receipt.</summary>
    [Fact]
    public async Task CancellationBeforeReadyDisposesStageWithoutAcknowledging()
    {
        if (!OperatingSystem.IsWindows()) return;
        var fixture = new Fixture();
        using var input = new MemoryStream(fixture.Request());
        using var output = new MemoryStream();
        using var timeout = Deadline();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WindowsMachineBrokerProtocol.ReceiveAsync(input, output,
            fixture.Policy, async (envelope, stream, token) =>
            {
                var prepared = await fixture.Prepare(envelope, stream, token);
                timeout.Cancel();
                return prepared;
            }, timeout.Token));
        Assert.NotNull(fixture.Prepared);
        Assert.Equal(1, fixture.Prepared.Disposals);
        Assert.Equal(0, output.Length);
    }

    /// <summary>A wrong broker response cannot solicit an update decision or a Commit.</summary>
    [Fact]
    public async Task SenderRejectsAnInvalidReadyFrame()
    {
        if (!OperatingSystem.IsWindows()) return;
        var fixture = new Fixture();
        using var input = new MemoryStream(Frame(Commit, new byte[16]));
        using var output = new MemoryStream();
        using var source = new MemoryStream(fixture.Payload);
        await Assert.ThrowsAsync<InvalidDataException>(() => WindowsMachineBrokerProtocol.SendAsync(input, output,
            fixture.Envelope, fixture.Payload.Length, source, _ => throw new InvalidOperationException("Unexpected update decision."),
            TestContext.Current.CancellationToken));
        Assert.Equal(fixture.Request(), output.ToArray());
    }

    private static CancellationTokenSource Deadline()
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        return timeout;
    }

    private static byte[] Header(byte kind, long size, byte version = 1)
    {
        byte[] header = [(byte)'S', (byte)'P', (byte)'U', (byte)'P', version, kind, 0, 0, 0, 0, 0, 0, 0, 0];
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(6), size);
        return header;
    }

    private static byte[] Frame(byte kind, ReadOnlySpan<byte> bytes) => [.. Header(kind, bytes.Length), .. bytes];

    private sealed class TrackedStage : IDisposable
    {
        internal int Disposals { get; private set; }
        public void Dispose() => Disposals++;
    }

    private sealed class Fixture
    {
        private const string AppId = "org.sharpite.broker-protocol";
        internal byte[] Payload { get; } = [1, 2, 3, 4, 5, 6, 7, 8, 9];
        internal byte[] Envelope { get; }
        internal WindowsMachineUpdatePolicy Policy { get; }
        internal TrackedStage? Prepared { get; private set; }

        internal Fixture()
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var registration = new WindowsMachinePolicyRegistration(1, AppId, "x64", "perMachine", "Probe.exe",
                "msi", "6d33f5c2-78bc-4876-a22c-9e2f1978df25", "1.0.0", key.ExportSubjectPublicKeyInfo());
            var data = JsonSerializer.SerializeToUtf8Bytes(registration, WindowsMachinePolicyJson.Default.WindowsMachinePolicyRegistration);
            Policy = WindowsMachineUpdatePolicy.ParseRegistration(data, @"C:\Program Files\" + AppId, Architecture.X64);
            var manifest = new UpdateManifest(1, AppId, Policy.Target, "1.1.0", "https://updates.example/package.msi",
                Payload.Length, Convert.ToHexString(SHA256.HashData(Payload)));
            Envelope = [.. "\n"u8, .. manifest.Sign(key), .. "  "u8];
        }

        internal byte[] Request() => [.. Frame(WindowsMachineBrokerProtocolTests.Envelope, Envelope), .. Frame(Package, Payload)];

        internal async Task<TrackedStage> Prepare(ReadOnlyMemory<byte> signed, Stream stream, CancellationToken token)
        {
            Assert.Equal(Envelope, signed.ToArray());
            using var output = new MemoryStream();
            await WindowsMachineMsiStage.CopyExactAsync(stream, output, Payload.Length, token);
            Assert.Equal(Payload, output.ToArray());
            return Prepared = new TrackedStage();
        }
    }

    private sealed class MemoryChannel : Stream
    {
        private readonly Channel<byte[]> queue = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        private ReadOnlyMemory<byte> current;

        internal void Complete() => queue.Writer.TryComplete();
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.IsEmpty) return 0;
            if (current.IsEmpty)
            {
                if (!await queue.Reader.WaitToReadAsync(cancellationToken)) return 0;
                current = await queue.Reader.ReadAsync(cancellationToken);
            }
            int count = Math.Min(current.Length, buffer.Length);
            current[..count].CopyTo(buffer);
            current = current[count..];
            return count;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            queue.Writer.WriteAsync(buffer.ToArray(), cancellationToken);

        protected override void Dispose(bool disposing)
        {
            if (disposing) Complete();
            base.Dispose(disposing);
        }

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
