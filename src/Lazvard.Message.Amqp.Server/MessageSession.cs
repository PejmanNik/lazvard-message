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
    // the deferred messages and the ones that are being settled are in neither of the collections, but they are counted
    private readonly SortedSet<BrokerMessage> availableItems = new(BrokerMessage.SequenceNumberComparer);
    // they don't have their own expiration, they are locked as long as the session is
    private readonly Dictionary<Guid, BrokerMessage> lockedItems = [];
    private int messageCount;

    public string Id { get; } = id;
    public SessionLock? Lock { get; set; }
    public SessionState State { get; private set; }
    public DateTime StateUpdatedTime { get; private set; }

    /// <summary>
    /// There is nothing to keep, it can be created again when it's needed
    /// </summary>
    public bool IsUnused => messageCount == 0 && Lock is null && State.Data is null;

    /// <summary>
    /// The available message with the lowest sequence number
    /// </summary>
    public BrokerMessage? NextAvailable => availableItems.Min;

    /// <summary>
    /// Add a new message, it's not available yet
    /// </summary>
    public void Add(BrokerMessage item)
    {
        item.Session = this;
        messageCount++;
    }

    /// <summary>
    /// Remove a message that is not locked
    /// </summary>
    public void Remove(BrokerMessage item)
    {
        availableItems.Remove(item);
        messageCount--;
    }

    /// <returns>False if it's already available</returns>
    public bool TryMakeAvailable(BrokerMessage item) => availableItems.Add(item);

    /// <summary>
    /// Keep a message that is just locked, it's not available anymore
    /// </summary>
    public void AddLocked(BrokerMessage item)
    {
        availableItems.Remove(item);
        lockedItems.Add(item.LockToken, item);
    }

    public bool IsLocked(Guid lockToken) => lockedItems.ContainsKey(lockToken);

    public Result<BrokerMessage> TryRemoveLocked(Guid lockToken) =>
        lockedItems.Remove(lockToken, out var item) ? item : Result.Fail();

    public IReadOnlyList<BrokerMessage> RemoveAllLocked()
    {
        var items = lockedItems.Values.ToArray();
        lockedItems.Clear();

        return items;
    }

    public void SetState(SessionState state, DateTime updatedTime)
    {
        State = state;
        StateUpdatedTime = updatedTime;
    }
}
