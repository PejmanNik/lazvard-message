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
    public async Task Peek_AfterRemovingMessages_KeepsTheOrder()
    {
        using var queue = CreateQueue();
        for (var i = 0; i < 5; i++) queue.Enqueue(CreateMessage());

        var locks = new List<Guid>();
        for (var i = 0; i < 5; i++) locks.Add(await LockNextAsync(queue));

        long[] PeekFrom(long? from, int max = 10) => queue.Peek(max, from)
            .Select(x => (long)x.MessageAnnotations.Map["x-opt-sequence-number"]).ToArray();

        // from the middle, the start and the end of the list
        Assert.True(queue.TryRemove(locks[2], link));
        Assert.Equal([1, 2, 4, 5], PeekFrom(null));
        Assert.Equal([4, 5], PeekFrom(3));
        Assert.Equal([2, 4], PeekFrom(2, 2));

        Assert.True(queue.TryRemove(locks[0], link));
        Assert.True(queue.TryRemove(locks[4], link));
        Assert.Equal([2, 4], PeekFrom(0));

        queue.Enqueue(CreateMessage());
        Assert.Equal([2, 4, 6], PeekFrom(0));
        Assert.Empty(PeekFrom(7));
        Assert.Empty(PeekFrom(0, 0));
    }

    [Fact]
    public async Task Dequeue_RemovedMessage_IsSkipped()
    {
        using var queue = CreateQueue();
        queue.Enqueue(CreateMessage());
        queue.Enqueue(CreateMessage());

        var first = queue.Peek(1, null)[0];
        Assert.True(queue.TryRemove(first));
        Assert.False(queue.TryRemove(first));
        Assert.False(queue.TryLock(first, link).IsSuccess);

        var message = await queue.DequeueAsync();
        Assert.Equal(2L, message.MessageAnnotations.Map["x-opt-sequence-number"]);
    }

    [Fact]
    public async Task Deferred_SameSequenceNumberTwice_ReturnsFailure()
    {
        using var queue = CreateQueue();
        queue.Enqueue(CreateMessage());
        Assert.True(queue.TryDefer(await LockNextAsync(queue), link));

        Assert.False(queue.TryLockDeferred([1, 1], link).IsSuccess);
        Assert.False(queue.TryRemoveDeferred([1, 1]).IsSuccess);
        Assert.True(queue.TryLockDeferred([1], link).IsSuccess);
        Assert.False(queue.TryLockDeferred([1], link).IsSuccess);
    }

    [Fact]
    public async Task TryDeadletter_WithoutDeadletterQueue_KeepsTheLock()
    {
        using var queue = CreateQueue();
        queue.Enqueue(CreateMessage());
        var lockToken = await LockNextAsync(queue);

        Assert.False(queue.TryDeadletter(lockToken, link));
        Assert.True(queue.IsLocked(lockToken, link));
    }

    [Fact]
    public async Task ConcurrentUse_DeliversEveryMessageOnce()
    {
        const int count = 2000;
        using var queue = CreateQueue();
        var received = new System.Collections.Concurrent.ConcurrentBag<string>();

        var writer = Task.Run(() =>
        {
            for (var i = 0; i < count; i++)
            {
                var message = CreateMessage();
                message.Properties.MessageId = i.ToString();
                queue.Enqueue(message);
            }
        });

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var remaining = count;
        var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            while (Interlocked.Decrement(ref remaining) >= 0)
            {
                var locked = queue.TryLock(await queue.DequeueAsync(timeout.Token), link).Value!;
                received.Add(locked.Properties.MessageId.ToString()!);
                Assert.True(queue.TryRemove(new Guid(locked.DeliveryTag.Array!), link));
            }
        }));
        await Task.WhenAll(readers.Append(writer));

        Assert.Equal(count, received.Distinct().Count());
        Assert.Equal(count, received.Count);
        Assert.Empty(queue.Peek(1, null));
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
