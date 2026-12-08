using System.Collections.Concurrent;
using System.Threading.Channels;

namespace WoodenHousesAPI.Services;

/// <summary>
/// In-process "new mail" notifications for open dashboard tabs. The webhook
/// (and the backfill poll) publish here after filing a message; each open
/// mailbox stream subscribes and refreshes the moment mail lands, instead of
/// waiting for its timer. One API instance, so in-memory is enough.
/// </summary>
public class MailboxEvents
{
    private readonly ConcurrentDictionary<Guid, Channel<string>> _subscribers = new();

    public int SubscriberCount => _subscribers.Count;

    /// <summary>Tells every open stream that <paramref name="accountEmail"/> has new mail.</summary>
    public void Publish(string accountEmail)
    {
        foreach (var channel in _subscribers.Values)
            channel.Writer.TryWrite(accountEmail);
    }

    /// <summary>Subscribes until the returned handle is disposed.</summary>
    public Subscription Subscribe()
    {
        // Bounded and drop-oldest: a stalled tab can't grow memory, and it only
        // needs to know *that* something changed — it reloads the list anyway.
        var channel = Channel.CreateBounded<string>(new BoundedChannelOptions(64)
        {
            FullMode     = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
        });
        var id = Guid.NewGuid();
        _subscribers[id] = channel;
        return new Subscription(channel.Reader, () =>
        {
            if (_subscribers.TryRemove(id, out var c)) c.Writer.TryComplete();
        });
    }

    public sealed class Subscription(ChannelReader<string> reader, Action unsubscribe) : IDisposable
    {
        public ChannelReader<string> Reader { get; } = reader;
        public void Dispose() => unsubscribe();
    }
}
