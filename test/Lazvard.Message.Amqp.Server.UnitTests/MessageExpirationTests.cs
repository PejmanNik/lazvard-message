using Iso8601DurationHelper;
using Lazvard.Message.Amqp.Server.Constants;
using Lazvard.Message.Amqp.Server.Helpers;
using Microsoft.Extensions.Time.Testing;

namespace Lazvard.Message.Amqp.Server.UnitTests;

public class MessageExpirationTests
{
    private const string link = "link";
    private static readonly TimeSpan lockDuration = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan timeToLive = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan queueTimeToLive = TimeSpan.FromHours(1);
    private static readonly TimeSpan tick = TimeSpan.FromMilliseconds(1);
    private static readonly TimeSpan waitTime = TimeSpan.FromSeconds(5);

    private readonly FakeTimeProvider timeProvider = new();
    private readonly SharedMessageQueue deadletterQueue;

    public MessageExpirationTests()
    {
        deadletterQueue = new("dead", new QueueConfig("dead") { HasExpiration = false },
            CancellationToken.None, null, NullLoggerFactory.Instance, timeProvider);
    }

    private SharedMessageQueue CreateQueue(bool isDeadlettering = true, int maxDeliveryCount = 10) =>
        new("sub", CreateConfig(isDeadlettering, maxDeliveryCount),
            CancellationToken.None, deadletterQueue, NullLoggerFactory.Instance, timeProvider);

    private SessionMessageQueue CreateSessionQueue() =>
        new("sub", CreateConfig(requiresSession: true),
            CancellationToken.None, deadletterQueue, NullLoggerFactory.Instance, timeProvider);

    private static QueueConfig CreateConfig(
        bool isDeadlettering = true, int maxDeliveryCount = 10, bool requiresSession = false) => new("sub")
        {
            LockDuration = Duration.FromSeconds((uint)lockDuration.TotalSeconds),
            TimeToLive = Duration.FromSeconds((uint)queueTimeToLive.TotalSeconds),
            DeadLetteringOnMessageExpiration = isDeadlettering,
            MaxDeliveryCount = maxDeliveryCount,
            RequiresSession = requiresSession,
        };

    private static AmqpMessage CreateMessage(TimeSpan? timeToLive = null, string? sessionId = null)
    {
        var message = AmqpMessage.Create(new AmqpValue { Value = "body" });
        message.Properties.GroupId = sessionId;
        if (timeToLive is not null) message.Header.Ttl = (uint)timeToLive.Value.TotalMilliseconds;

        return message;
    }

    private static async Task<Guid> LockNextAsync(SharedMessageQueue queue)
    {
        var message = await queue.DequeueAsync().AsTask().WaitAsync(waitTime);
        Assert.True(queue.TryLock(message, link).Value!.TryGetLockToken(out var lockToken));

        return lockToken;
    }

    private static string GetReason(AmqpMessage message)
    {
        Assert.True(message.GetAppProperties(DeadLetterProperties.Reason, out var reason));
        return reason;
    }

    private void AssertExpired(MessageQueue queue)
    {
        Assert.Empty(queue.Peek(10, null));
        Assert.Equal(DeadLetterProperties.Expired, GetReason(deadletterQueue.Peek(10, null).Single()));
    }

    [Fact]
    public void Expiration_MessageTimeToLive_IsDeadletteredExactlyOnTime()
    {
        using var queue = CreateQueue();
        queue.Enqueue(CreateMessage(timeToLive));
        var expiresAt = queue.Peek(1, null).Single().Properties.AbsoluteExpiryTime;

        timeProvider.Advance(timeToLive - tick);
        Assert.Single(queue.Peek(10, null));
        Assert.Empty(deadletterQueue.Peek(10, null));

        timeProvider.Advance(tick);
        AssertExpired(queue);
        var deadletter = deadletterQueue.Peek(1, null).Single();
        Assert.True(deadletter.GetAppProperties(DeadLetterProperties.ErrorDescription, out _));
        // it's still visible when it was expired
        Assert.Equal(timeProvider.GetUtcNow().UtcDateTime, expiresAt);
        Assert.Equal(expiresAt, deadletter.Properties.AbsoluteExpiryTime);
        Assert.Equal((uint)timeToLive.TotalMilliseconds, deadletter.Header.Ttl);
    }

    [Fact]
    public void Expiration_DeadletteringIsDisabled_DropsTheMessage()
    {
        using var queue = CreateQueue(isDeadlettering: false);
        queue.Enqueue(CreateMessage(timeToLive));

        timeProvider.Advance(timeToLive);
        Assert.Empty(queue.Peek(10, null));
        Assert.Empty(deadletterQueue.Peek(10, null));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(1000)]
    public void Expiration_NoOrLongerMessageTimeToLive_UsesTheOneOfTheQueue(int? hours)
    {
        using var queue = CreateQueue();
        queue.Enqueue(CreateMessage(hours is null ? null : TimeSpan.FromHours(hours.Value)));

        timeProvider.Advance(queueTimeToLive - tick);
        Assert.Single(queue.Peek(10, null));

        timeProvider.Advance(tick);
        AssertExpired(queue);
    }

    [Fact]
    public async Task Expiration_OnlyTheOthersAreDequeued()
    {
        using var queue = CreateQueue();
        queue.Enqueue(CreateMessage(timeToLive));
        queue.Enqueue(CreateMessage());
        queue.Enqueue(CreateMessage(timeToLive));

        timeProvider.Advance(timeToLive);
        Assert.Equal(2, (await queue.DequeueAsync().AsTask().WaitAsync(waitTime)).GetSequenceNumber());

        var next = queue.DequeueAsync().AsTask();
        Assert.False(next.IsCompleted);
        queue.Enqueue(CreateMessage());
        Assert.Equal(4, (await next.WaitAsync(waitTime)).GetSequenceNumber());
    }

    [Fact]
    public async Task Expiration_DequeuedButNotLocked_IsNotAvailableAnymore()
    {
        using var queue = CreateQueue();
        queue.Enqueue(CreateMessage(timeToLive));
        var message = await queue.DequeueAsync();

        timeProvider.Advance(timeToLive);
        Assert.False(queue.TryLock(message, link).IsSuccess);
        Assert.False(queue.TryReEnqueue(message));
        AssertExpired(queue);
    }

    [Fact]
    public async Task Expiration_Locked_CanBeRenewedAndCompleted()
    {
        using var queue = CreateQueue();
        queue.Enqueue(CreateMessage(timeToLive));
        var lockToken = await LockNextAsync(queue);

        timeProvider.Advance(timeToLive);
        Assert.True(queue.TryRenewLocks([lockToken], link).IsSuccess);
        Assert.Single(queue.Peek(10, null));

        Assert.True(queue.TryRemove(lockToken, link));
        timeProvider.Advance(lockDuration);
        Assert.Empty(deadletterQueue.Peek(10, null));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Expiration_Locked_ExpiresWhenItIsReleased(bool isAbandoned)
    {
        using var queue = CreateQueue();
        queue.Enqueue(CreateMessage(timeToLive));
        var lockToken = await LockNextAsync(queue);

        timeProvider.Advance(timeToLive);
        Assert.Empty(deadletterQueue.Peek(10, null));

        if (isAbandoned) Assert.True(queue.TryRelease(lockToken, link));
        else timeProvider.Advance(lockDuration);

        AssertExpired(queue);
        Assert.Equal(1u, deadletterQueue.Peek(1, null).Single().Header.DeliveryCount);
    }

    [Fact]
    public async Task Expiration_ReleasedBefore_StillExpiresOnTime()
    {
        using var queue = CreateQueue();
        queue.Enqueue(CreateMessage(timeToLive));
        Assert.True(queue.TryRelease(await LockNextAsync(queue), link));
        Assert.Single(queue.Peek(10, null));

        timeProvider.Advance(timeToLive);
        AssertExpired(queue);
    }

    [Fact]
    public async Task Expiration_MaxDeliveryCountReached_IsDeadletteredOnlyForThat()
    {
        using var queue = CreateQueue(maxDeliveryCount: 1);
        queue.Enqueue(CreateMessage(timeToLive));
        var lockToken = await LockNextAsync(queue);

        timeProvider.Advance(timeToLive);
        Assert.True(queue.TryRelease(lockToken, link));

        Assert.Empty(queue.Peek(10, null));
        Assert.Equal(DeadLetterProperties.MaxDeliveryCountExceeded, GetReason(deadletterQueue.Peek(10, null).Single()));
    }

    [Fact]
    public async Task Expiration_Deferred_NeverExpires()
    {
        using var queue = CreateQueue();
        var sequenceNumber = queue.Enqueue(CreateMessage(timeToLive));
        Assert.True(queue.TryDefer(await LockNextAsync(queue), link));

        timeProvider.Advance(queueTimeToLive);
        var locked = queue.TryLockDeferred([sequenceNumber], link);
        Assert.True(locked.IsSuccess);
        Assert.True(locked.Value.Single().TryGetLockToken(out var lockToken));

        Assert.True(queue.TryRelease(lockToken, link));
        Assert.Single(queue.Peek(10, null));
        Assert.Empty(deadletterQueue.Peek(10, null));
    }

    [Fact]
    public void Expiration_Scheduled_StartsWhenItIsEnqueued()
    {
        using var queue = CreateQueue();
        var message = CreateMessage(timeToLive);
        var delay = timeToLive * 2;
        message.MessageAnnotations.Map[AmqpMessageConstants.ScheduledEnqueueTime] = timeProvider.GetUtcNow().UtcDateTime + delay;
        queue.Enqueue(message);

        timeProvider.Advance(delay);
        timeProvider.Advance(timeToLive - tick);
        Assert.Single(queue.Peek(10, null));

        timeProvider.Advance(tick);
        AssertExpired(queue);
    }

    [Fact]
    public void Deadletter_NeverExpires()
    {
        using var queue = CreateQueue();
        queue.Enqueue(CreateMessage(timeToLive));

        timeProvider.Advance(TimeSpan.FromDays(100));
        AssertExpired(queue);
    }

    [Fact]
    public async Task Expiration_Session_IsNotOfferedAnymore()
    {
        using var queue = CreateSessionQueue();
        queue.Enqueue(CreateMessage(timeToLive, "a"));
        queue.Enqueue(CreateMessage(null, "b"));

        timeProvider.Advance(timeToLive);
        Assert.Equal(DeadLetterProperties.Expired, GetReason(deadletterQueue.Peek(10, null).Single()));
        Assert.Equal(["b"], queue.GetSessionIds());
        Assert.Equal("b", (await queue.AcceptNextSessionAsync(link, waitTime)).Value!.SessionId);
    }

    [Fact]
    public void Expiration_LockedSession_SkipsTheAvailableOnesAndKeepsTheLockedOnes()
    {
        using var queue = CreateSessionQueue();
        for (var i = 0; i < 2; i++) queue.Enqueue(CreateMessage(timeToLive, "a"));
        queue.Enqueue(CreateMessage(null, "a"));
        var sessionLock = queue.TryAcceptSession("a", link).Value!;
        Assert.True(queue.TryLock(queue.TryGetNext(sessionLock).Value!, link).IsSuccess);

        timeProvider.Advance(timeToLive);
        Assert.Single(deadletterQueue.Peek(10, null));
        Assert.Equal(3, queue.TryGetNext(sessionLock).Value!.GetSequenceNumber());

        // it isn't counted as a delivery, but the message is not protected anymore
        queue.ReleaseSession(sessionLock);
        Assert.Equal(3, queue.Peek(10, null).Single().GetSequenceNumber());
        Assert.Equal([0u, 0u], deadletterQueue.Peek(10, null).Select(x => x.Header.DeliveryCount));
    }

    [Fact]
    public void Expiration_WithoutReceiver_DoesNotKeepTheMessage()
    {
        using var queue = CreateQueue(isDeadlettering: false);
        var message = EnqueueAndTrack(queue);

        timeProvider.Advance(timeToLive);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Assert.False(message.IsAlive);
    }

    // the locals of the caller can keep the message in the debug builds
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static WeakReference EnqueueAndTrack(MessageQueue queue)
    {
        queue.Enqueue(CreateMessage(timeToLive));
        // the peeked copy shares the properties with the stored message
        return new WeakReference(queue.Peek(1, null).Single().Properties);
    }
}
