using Microsoft.Azure.Amqp;
using Microsoft.Azure.Amqp.Framing;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lazvard.Message.Amqp.Server.UnitTests;

/// <summary>
/// Guards against allocation regressions. The limits have some room for the debug builds and the growth of the collections
/// </summary>
public class AllocationTests
{
    private const int count = 1000;
    private const string link = "link";

    private readonly MessageQueue queue = new(
        new TopicSubscriptionConfig("sub") { MaxDeliveryCount = int.MaxValue },
        CancellationToken.None,
        null,
        NullLoggerFactory.Instance);

    private static double Measure(Action<int> action)
    {
        action(0);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 1; i < count; i++) action(i);

        return (GC.GetAllocatedBytesForCurrentThread() - before) / (double)(count - 1);
    }

    private static AmqpMessage CreateMessage()
    {
        var message = AmqpMessage.Create(new Data { Value = new ArraySegment<byte>(new byte[100]) });
        message.Properties.MessageId = "id";
        message.ApplicationProperties.Map["key"] = "value";

        return AmqpMessage.CreateAmqpStreamMessage(new BufferListStream(message.GetPayload()), true);
    }

    private Guid[] LockMessages()
    {
        var message = CreateMessage();
        for (var i = 0; i < count; i++) queue.Enqueue(message);

        return Enumerable.Range(0, count)
            .Select(_ => new Guid(queue.TryLock(queue.DequeueAsync().Result, link).Value!.DeliveryTag.Array!))
            .ToArray();
    }

    [Fact]
    public void CompleteAndCheckLock_DoNotAllocate()
    {
        var locks = LockMessages();

        Assert.Equal(0, Measure(i => queue.IsLocked(locks[i], link)));
        Assert.Equal(0, Measure(i => queue.TryRemove(locks[i], link)));
    }

    [Fact]
    public void RenewLock_AllocatesOnlyForTheExpirationQueue()
    {
        var locks = LockMessages();

        Assert.InRange(Measure(i => queue.TryRenewLocks(locks.AsSpan(i, 1), link)), 0, 200);
    }

    [Fact]
    public void EnqueueAndLock_StayInTheBudget()
    {
        var message = CreateMessage();

        Assert.InRange(Measure(_ => queue.Enqueue(message)), 0, 3500);
        Assert.InRange(Measure(_ => queue.TryLock(queue.DequeueAsync().Result, link).Value!.GetPayload()), 0, 4000);
    }
}
