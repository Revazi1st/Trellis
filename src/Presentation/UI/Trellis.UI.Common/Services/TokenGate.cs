using System.Threading.Channels;

namespace Trellis.UI.Common.Services;

/// <summary>
/// One holder at a time, without blocking a thread: what an <see cref="ITokenStore"/> hands out from
/// <see cref="ITokenStore.LockAsync"/>. A host keeps one gate per place a pair lives (UI.Web: one per
/// session; a device: one for the application). It is a channel with room for one item: entering writes
/// the item and waits while the room is taken, leaving takes it out, and those waiting enter in the order
/// they came. It owns nothing to dispose, so a gate can be dropped while somebody still waits at it.
/// </summary>
public sealed class TokenGate
{
    private readonly Channel<bool> _room = Channel.CreateBounded<bool>(1);

    /// <summary>Waits its turn and enters. Dispose what comes back to leave: once is needed, twice is harmless.</summary>
    public async ValueTask<IDisposable> EnterAsync(CancellationToken cancellationToken = default)
    {
        await _room.Writer.WriteAsync(true, cancellationToken);
        return new Exit(_room.Reader);
    }

    private sealed class Exit(ChannelReader<bool> room) : IDisposable
    {
        private int _left;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _left, 1) == 0)
            {
                // Nothing to read back: the item only says the room is taken.
                _ = room.TryRead(out _);
            }
        }
    }
}
