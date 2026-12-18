using System.Threading.Channels;

namespace Sharpite;

// One UI producer, one pipe writer. A slow browser must not let pointer traffic
// crowd out close, resize or resource replies. Only adjacent moves may collapse.
internal sealed class ChromiumCommands
{
    private const int Capacity = 256;
    private readonly Channel<Slot> channel = Channel.CreateBounded<Slot>(
        new BoundedChannelOptions(Capacity) { SingleReader = true, SingleWriter = true });
    private readonly Lock gate = new();
    private Slot? motion;

    internal bool TryWrite(BrowserPacket packet)
    {
        bool move = packet.Command == BrowserCommand.Input && packet.Text.StartsWith("1 ", StringComparison.Ordinal)
            && packet.Text.EndsWith(" 0 0", StringComparison.Ordinal);
        lock (gate)
        {
            if (move && motion is not null && motion.Packet.WindowId == packet.WindowId)
            {
                motion.Packet = packet;
                return true;
            }

            motion = null;
            // Only high-rate position and scroll updates are expendable.
            // Never strand a key, button, focus or visibility transition.
            if (packet.Command == BrowserCommand.Input && channel.Reader.Count >= Capacity - 64 &&
                (move || packet.Text.StartsWith("4 ", StringComparison.Ordinal)))
                return true;
            var slot = new Slot(packet);
            if (!channel.Writer.TryWrite(slot)) return false;
            if (move) motion = slot;
            return true;
        }
    }

    internal async IAsyncEnumerable<BrowserPacket> ReadAllAsync()
    {
        await foreach (var slot in channel.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            BrowserPacket packet;
            lock (gate)
            {
                if (motion == slot) motion = null;
                packet = slot.Packet;
            }
            yield return packet;
        }
    }

    internal void Complete() => channel.Writer.TryComplete();

    private sealed class Slot(BrowserPacket packet)
    {
        internal BrowserPacket Packet = packet;
    }
}
