using Iso8601DurationHelper;
using Microsoft.Azure.Amqp;
using Microsoft.Azure.Amqp.Framing;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lazvard.Message.Amqp.Server.UnitTests;

public class MessageQueueTests
{
    private const string link = "link";

    private static MessageQueue CreateQueue(IMessageQueue? deadletterQueue = null, uint lockSeconds = 60) => new(
        new TopicSubscriptionConfig("sub") { LockDuration = Duration.FromSeconds(lockSeconds), MaxDeliveryCount = 2 },
        CancellationToken.None,
        deadletterQueue,
        NullLoggerFactory.Instance);

    private static AmqpMessage CreateMessage() => AmqpMessage.Create(new AmqpValue { Value = "body" });

    private static async Task<Guid> LockNextAsync(MessageQueue queue)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var message = await queue.DequeueAsync(timeout.Token);
        var locked = queue.TryLock(message, link);
        Assert.True(locked.IsSuccess);

        return new Guid(locked.Value.DeliveryTag.Array!);
    }

    [Fact]
    public async Task Dequeue_ReleasedMessage_ComesBeforeTheNewerOnes()
    {
        using var queue = CreateQueue();
        queue.Enqueue(CreateMessage());
        queue.Enqueue(CreateMessage());

        var first = await LockNextAsync(queue);
        Assert.True(queue.TryRelease(first, link));

        var message = await queue.DequeueAsync();
        Assert.Equal(1L, message.MessageAnnotations.Map["x-opt-sequence-number"]);
    }

    [Fact]
    public async Task TryLock_AlreadyLocked_ReturnsFailure()
    {
        using var queue = CreateQueue();
        queue.Enqueue(CreateMessage());

        var message = await queue.DequeueAsync();
        Assert.True(queue.TryLock(message, link).IsSuccess);
        Assert.False(queue.TryLock(message, link).IsSuccess);
        Assert.False(queue.TryReEnqueue(message));
    }

    [Fact]
    public async Task Settle_ExpiredLock_ReturnsFailureAndRequeuesOnTime()
    {
        using var queue = CreateQueue(lockSeconds: 1);
        queue.Enqueue(CreateMessage());
        var lockToken = await LockNextAsync(queue);

        // the lock should not live longer than its duration
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(1400));
        await queue.DequeueAsync(timeout.Token);

        Assert.False(queue.TryRemove(lockToken, link));
        Assert.Single(queue.Peek(10, null));
    }

    [Fact]
    public async Task TryRenewLocks_OneIsLost_RenewsNone()
    {
        using var queue = CreateQueue();
        queue.Enqueue(CreateMessage());
        queue.Enqueue(CreateMessage());
        var lock1 = await LockNextAsync(queue);
        var lock2 = await LockNextAsync(queue);

        Assert.True(queue.TryRenewLocks([lock1, lock2], link).IsSuccess);
        Assert.False(queue.TryRenewLocks([lock1, Guid.NewGuid()], link).IsSuccess);
        Assert.False(queue.TryRenewLocks([], link).IsSuccess);
        Assert.True(queue.IsLocked(lock1, link));
    }

    [Fact]
    public async Task TryRelease_WithoutDeadletterQueue_StaysAvailable()
    {
        using var queue = CreateQueue();
        queue.Enqueue(CreateMessage());

        for (var i = 0; i < 5; i++)
        {
            Assert.True(queue.TryRelease(await LockNextAsync(queue), link));
        }

        Assert.Single(queue.Peek(10, null));
    }

    [Fact]
    public async Task CompleteWhileExpiring_NeverBringsTheMessageBack()
    {
        const int count = 200;
        using var queue = CreateQueue(lockSeconds: 1);
        var locks = new List<Guid>();
        for (var i = 0; i < count; i++)
        {
            queue.Enqueue(CreateMessage());
            locks.Add(await LockNextAsync(queue));
        }

        // settle them around the expiration time
        await Task.Delay(900);
        var completed = 0;
        foreach (var chunk in locks.Chunk(10))
        {
            completed += chunk.AsParallel().Count(x => queue.TryRemove(x, link));
            await Task.Delay(10);
        }

        await Task.Delay(300);
        Assert.Equal(count - completed, queue.Peek(count, null).Count);
    }
}
