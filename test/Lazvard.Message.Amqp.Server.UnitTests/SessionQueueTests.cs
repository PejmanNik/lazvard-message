using Iso8601DurationHelper;
using Lazvard.Message.Amqp.Server.Helpers;
using Microsoft.Extensions.Time.Testing;

namespace Lazvard.Message.Amqp.Server.UnitTests;

public class SessionQueueTests
{
    private static readonly TimeSpan lockDuration = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan waitTime = TimeSpan.FromSeconds(5);

    private readonly FakeTimeProvider timeProvider = new();

    private SessionMessageQueue CreateQueue(IMessageQueue? deadletterQueue = null) =>
        new("sub", CreateConfig(requiresSession: true), CancellationToken.None, deadletterQueue, NullLoggerFactory.Instance, timeProvider);

    private SharedMessageQueue CreateDeadletterQueue() =>
        new("sub", CreateConfig(requiresSession: false), CancellationToken.None, null, NullLoggerFactory.Instance, timeProvider);

    private static QueueConfig CreateConfig(bool requiresSession) => new("sub")
    {
        LockDuration = Duration.FromSeconds((uint)lockDuration.TotalSeconds),
        MaxDeliveryCount = 2,
        RequiresSession = requiresSession,
    };

    private static AmqpMessage CreateMessage(string? sessionId)
    {
        var message = AmqpMessage.Create(new AmqpValue { Value = "body" });
        message.Properties.GroupId = sessionId;

        return message;
    }

    private static (long SequenceNumber, Guid LockToken) LockNext(SessionMessageQueue queue, SessionLock sessionLock)
    {
        var message = queue.TryGetNext(sessionLock);
        Assert.True(message.IsSuccess);
        var locked = queue.TryLock(message.Value, sessionLock.LinkName);
        Assert.True(locked.IsSuccess);
        Assert.True(locked.Value.TryGetLockToken(out var lockToken));

        return (locked.Value.GetSequenceNumber(), lockToken);
    }

    [Fact]
    public void Create_ConfigOfTheOtherKind_Throws()
    {
        Assert.Throws<ArgumentException>("config", () => new SharedMessageQueue(
            "sub", CreateConfig(requiresSession: true), CancellationToken.None, null, NullLoggerFactory.Instance));
        Assert.Throws<ArgumentException>("config", () => new SessionMessageQueue(
            "sub", CreateConfig(requiresSession: false), CancellationToken.None, null, NullLoggerFactory.Instance));
    }

    [Fact]
    public void Expiration_ReleasesTheMessagesInOrderAndCountsTheDelivery()
    {
        using var queue = CreateQueue();
        for (var i = 0; i < 3; i++) queue.Enqueue(CreateMessage("a"));

        var lock1 = queue.TryAcceptSession("a", "link1").Value!;
        var (_, lockToken) = LockNext(queue, lock1);
        LockNext(queue, lock1);
        Assert.False(queue.TryAcceptSession("a", "link2").IsSuccess);

        timeProvider.Advance(lockDuration);

        Assert.True(lock1.Released.IsCancellationRequested);
        Assert.False(queue.TryGetNext(lock1).IsSuccess);
        Assert.False(queue.TryRemove(lockToken, "link1"));

        var lock2 = queue.TryAcceptSession("a", "link2").Value!;
        Assert.Equal([1, 2, 3], Enumerable.Range(0, 3).Select(_ => LockNext(queue, lock2).SequenceNumber));
        Assert.Equal([1u, 1u, 0u], queue.Peek(3, null).Select(x => x.Header.DeliveryCount ?? 0));
    }

    [Fact]
    public void Renew_ExtendsTheSessionAndItsMessages()
    {
        using var queue = CreateQueue();
        queue.Enqueue(CreateMessage("a"));
        var sessionLock = queue.TryAcceptSession("a", "link").Value!;
        var (_, lockToken) = LockNext(queue, sessionLock);

        timeProvider.Advance(lockDuration / 2);
        Assert.Equal(timeProvider.GetUtcNow().UtcDateTime + lockDuration, queue.TryRenewSessionLock("a", "link").Value);
        Assert.False(queue.TryRenewSessionLock("a", "other").IsSuccess);
        Assert.False(queue.TryRenewSessionLock("b", "link").IsSuccess);

        timeProvider.Advance(lockDuration - TimeSpan.FromMilliseconds(1));
        Assert.True(queue.IsLocked(lockToken, "link"));

        timeProvider.Advance(TimeSpan.FromMilliseconds(1));
        Assert.True(sessionLock.Released.IsCancellationRequested);
        Assert.False(queue.IsLocked(lockToken, "link"));
        Assert.False(queue.TryRenewSessionLock("a", "link").IsSuccess);
    }

    [Fact]
    public void Release_OldLock_DoesNotAffectTheNewOne()
    {
        using var queue = CreateQueue();
        var lock1 = queue.TryAcceptSession("a", "link").Value!;
        queue.ReleaseSession(lock1);
        var lock2 = queue.TryAcceptSession("a", "link").Value!;

        queue.ReleaseSession(lock1);
        timeProvider.Advance(lockDuration / 2);

        Assert.False(lock2.Released.IsCancellationRequested);
        Assert.True(queue.IsSessionLocked("link"));
    }

    [Fact]
    public void OtherLinks_CanNotLockTheMessages()
    {
        using var queue = CreateQueue();
        queue.Enqueue(CreateMessage("a"));
        var sessionLock = queue.TryAcceptSession("a", "link").Value!;
        Assert.True(queue.TryAcceptSession("b", "other").IsSuccess);

        var message = queue.TryGetNext(sessionLock).Value!;

        Assert.False(queue.TryLock(message, "other").IsSuccess);
        Assert.False(queue.TryLock(message, "unknown").IsSuccess);
        Assert.True(queue.TryLock(message, "link").IsSuccess);
    }

    [Fact]
    public async Task AcceptNext_WaitersGetTheReleasedSessionInOrder()
    {
        using var queue = CreateQueue();
        queue.Enqueue(CreateMessage("a"));
        var first = (await queue.AcceptNextSessionAsync("link1", waitTime)).Value!;

        var second = queue.AcceptNextSessionAsync("link2", waitTime);
        var third = queue.AcceptNextSessionAsync("link3", waitTime);
        Assert.False(second.IsCompleted);

        queue.ReleaseSession(first);
        Assert.Equal("link2", (await second.WaitAsync(waitTime)).Value!.LinkName);
        Assert.False(third.IsCompleted);

        queue.Enqueue(CreateMessage("b"));
        Assert.Equal("b", (await third.WaitAsync(waitTime)).Value!.SessionId);
    }

    [Fact]
    public async Task AcceptNext_TimeoutOrCancel_DoesNotTakeTheSession()
    {
        using var queue = CreateQueue();
        using var source = new CancellationTokenSource();
        var timedOut = queue.AcceptNextSessionAsync("link1", TimeSpan.FromSeconds(10));
        var canceled = queue.AcceptNextSessionAsync("link2", TimeSpan.FromSeconds(20), source.Token);

        timeProvider.Advance(TimeSpan.FromSeconds(10));
        source.Cancel();
        Assert.False((await timedOut.WaitAsync(waitTime)).IsSuccess);
        Assert.False((await canceled.WaitAsync(waitTime)).IsSuccess);

        queue.Enqueue(CreateMessage("a"));
        Assert.True(queue.TryAcceptSession("a", "link3").IsSuccess);
    }

    [Fact]
    public async Task Accept_LinkThatHoldsOrWaitsForASession_IsRejected()
    {
        using var queue = CreateQueue();
        var waiting = queue.AcceptNextSessionAsync("link", waitTime);

        // the second lock would replace the first one
        Assert.NotEmpty((await queue.AcceptNextSessionAsync("link", waitTime)).Error);
        Assert.NotEmpty(queue.TryAcceptSession("b", "link").Error);

        queue.Enqueue(CreateMessage("a"));
        var sessionLock = (await waiting.WaitAsync(waitTime)).Value!;
        Assert.NotEmpty((await queue.AcceptNextSessionAsync("link", waitTime)).Error);
        Assert.NotEmpty(queue.TryAcceptSession("b", "link").Error);

        LockNext(queue, sessionLock);
        queue.ReleaseSession(sessionLock);
        Assert.True(queue.TryAcceptSession("b", "link").IsSuccess);
    }

    [Fact]
    public void Expiration_MaxDeliveryCountReached_DeadlettersTheMessage()
    {
        using var deadletterQueue = CreateDeadletterQueue();
        using var queue = CreateQueue(deadletterQueue);
        queue.Enqueue(CreateMessage("a"));

        for (var i = 0; i < 2; i++)
        {
            LockNext(queue, queue.TryAcceptSession("a", "link").Value!);
            timeProvider.Advance(lockDuration);
        }

        Assert.Empty(queue.Peek(1, null));
        Assert.Single(deadletterQueue.Peek(1, null));
        Assert.Empty(queue.GetSessionIds());
    }

    [Fact]
    public void Enqueue_WithoutSession_DeadlettersTheMessage()
    {
        using var deadletterQueue = CreateDeadletterQueue();
        using var queue = CreateQueue(deadletterQueue);
        queue.Enqueue(CreateMessage(null));

        Assert.Empty(queue.Peek(1, null));
        Assert.Equal("Session ID is null.", deadletterQueue.Peek(1, null).Single().ApplicationProperties.Map["DeadLetterReason"]);

        using var queueWithoutDeadletter = CreateQueue();
        Assert.Throws<InvalidOperationException>(() => queueWithoutDeadletter.Enqueue(CreateMessage(null)));
    }

    [Fact]
    public async Task ConcurrentReceivers_KeepTheOrderOfEachSession()
    {
        const int sessionCount = 10, messageCount = 200;
        using var queue = CreateQueue();
        var received = new Dictionary<string, List<long>>();
        var remaining = sessionCount * messageCount;

        var writer = Task.Run(() =>
        {
            for (var i = 0; i < sessionCount * messageCount; i++) queue.Enqueue(CreateMessage($"s{i % sessionCount}"));
        });
        var readers = Enumerable.Range(0, 4).Select(reader => Task.Run(async () =>
        {
            for (var i = 0; Volatile.Read(ref remaining) > 0; i++)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
                var accepted = await queue.AcceptNextSessionAsync($"link{reader}-{i}", waitTime, timeout.Token);
                if (!accepted.IsSuccess) continue;

                // leave the session before it's empty, and leave a locked message behind
                var sessionLock = accepted.Value;
                for (var j = 0; j < 7 && queue.TryGetNext(sessionLock).IsSuccess; j++)
                {
                    var (sequenceNumber, lockToken) = LockNext(queue, sessionLock);
                    if (j == 6) break;

                    List<long>? list;
                    lock (received)
                    {
                        if (!received.TryGetValue(sessionLock.SessionId, out list)) received[sessionLock.SessionId] = list = [];
                    }

                    // only one reader has the session
                    list.Add(sequenceNumber);
                    Assert.True(queue.TryRemove(lockToken, sessionLock.LinkName));
                    Interlocked.Decrement(ref remaining);
                }

                queue.ReleaseSession(sessionLock);
            }
        }));
        await Task.WhenAll(readers.Append(writer)).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(sessionCount, received.Count);
        Assert.All(received.Values, x => Assert.Equal(messageCount, x.Count));
        Assert.All(received.Values, x => Assert.Equal(x.Order(), x));
        Assert.Empty(queue.Peek(1, null));
    }
}
