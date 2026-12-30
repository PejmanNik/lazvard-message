namespace Lazvard.Message.Amqp.Server;

/// <summary>
/// The custom state of a session, the data is null when it's not set
/// </summary>
public readonly record struct SessionState(byte[]? Data);

/// <summary>
/// The messages with the same session id. It's not thread-safe, the queue that owns it is responsible for the synchronization
/// </summary>
internal sealed class MessageSession(string id)
{
    // can have stale entries for the messages that are not available anymore, they are dropped when they are at the front
    private readonly PriorityQueue<BrokerMessage, long> availableItems = new();

    public string Id { get; } = id;

    /// <summary>
    /// The messages that are locked by the holder of the session, they don't have their own expiration
    /// </summary>
    public Dictionary<Guid, BrokerMessage> LockedItems { get; } = [];
    public int MessageCount { get; set; }
    public SessionLock? Lock { get; set; }
    public SessionState State { get; private set; }
    public DateTime StateUpdatedTime { get; private set; }

    /// <summary>
    /// There is nothing to keep, it can be created again when it's needed
    /// </summary>
    public bool IsUnused => MessageCount == 0 && Lock is null && State.Data is null;

    public void SetState(SessionState state, DateTime updatedTime)
    {
        State = state;
        StateUpdatedTime = updatedTime;
    }

    /// <summary>
    /// Lock an item that is not available anymore
    /// </summary>
    public void AddLocked(BrokerMessage item)
    {
        LockedItems.Add(item.LockToken, item);
        // drop its stale entry, otherwise there is one more each time that it's released
        PeekAvailable();
    }

    public void AddAvailable(BrokerMessage item) => availableItems.Enqueue(item, item.SequenceNumber);

    /// <summary>
    /// The available message with the lowest sequence number
    /// </summary>
    public BrokerMessage? PeekAvailable()
    {
        while (availableItems.TryPeek(out var item, out _))
        {
            if (item.IsAvailable) return item;
            availableItems.Dequeue();
        }

        return null;
    }
}
