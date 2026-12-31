using Lazvard.Message.Amqp.Server.Constants;
using System.Diagnostics.CodeAnalysis;

namespace Lazvard.Message.Amqp.Server;

/// <summary>
/// All of the messages of a queue in the order of the sequence number, whatever their state is.
/// It's not thread-safe, the queue that owns it is responsible for the synchronization
/// </summary>
internal sealed class MessageStore
{
    private readonly Dictionary<long, BrokerMessage> items = [];
    private BrokerMessage? firstItem;
    private BrokerMessage? lastItem;
    private long lastSequenceNumber;

    public BrokerMessage this[long sequenceNumber] => items[sequenceNumber];

    public bool TryGet(long sequenceNumber, [NotNullWhen(true)] out BrokerMessage? item) =>
        items.TryGetValue(sequenceNumber, out item);

    /// <summary>
    /// Add the stored message to the end with a new sequence number
    /// </summary>
    public BrokerMessage Add(AmqpMessage storedMessage, DateTime expiresAt, bool isScheduled = false)
    {
        var sequenceNumber = ++lastSequenceNumber;
        object boxedSequenceNumber = sequenceNumber;
        var annotations = storedMessage.MessageAnnotations.Map;
        annotations[AmqpMessageConstants.SequenceNumber] = boxedSequenceNumber;
        annotations[AmqpMessageConstants.EnqueueSequenceNumber] = boxedSequenceNumber;

        var item = new BrokerMessage(storedMessage, sequenceNumber) { ExpiresAt = expiresAt, IsScheduled = isScheduled };
        items.Add(sequenceNumber, item);

        item.Previous = lastItem;
        if (lastItem is null) firstItem = item;
        else lastItem.Next = item;
        lastItem = item;

        return item;
    }

    public void Remove(BrokerMessage item)
    {
        items.Remove(item.SequenceNumber);

        if (item.Previous is null) firstItem = item.Next;
        else item.Previous.Next = item.Next;

        if (item.Next is null) lastItem = item.Previous;
        else item.Next.Previous = item.Previous;

        item.Previous = item.Next = null;
    }

    /// <summary>
    /// The messages are read while enumerating, so the store should not change before it's finished
    /// </summary>
    /// <param name="sequenceNumber">The first sequence number to return, inclusive</param>
    public IEnumerable<BrokerMessage> GetFrom(long sequenceNumber)
    {
        if (!items.TryGetValue(sequenceNumber, out var item))
        {
            item = firstItem;
            while (item is not null && item.SequenceNumber < sequenceNumber) item = item.Next;
        }

        for (; item is not null; item = item.Next) yield return item;
    }
}
