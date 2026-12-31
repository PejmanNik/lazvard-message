using Iso8601DurationHelper;
using Lazvard.Message.Amqp.Server.Constants;
using Lazvard.Message.Amqp.Server.Helpers;
using Microsoft.Extensions.Time.Testing;

namespace Lazvard.Message.Amqp.Server.UnitTests;

public class ScheduledMessageTests
{
    private const string link = "link";
    private static readonly TimeSpan delay = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan tick = TimeSpan.FromMilliseconds(1);

    private readonly FakeTimeProvider timeProvider = new();
    private readonly CancellationTokenSource stopSource = new();

    private DateTime UtcNow => timeProvider.GetUtcNow().UtcDateTime;

    private SharedMessageQueue CreateQueue(uint timeToLiveHours = 1) =>
        new("sub", CreateConfig(timeToLiveHours), stopSource.Token, null, NullLoggerFactory.Instance, timeProvider);

    private SessionMessageQueue CreateSessionQueue(IMessageQueue? deadletterQueue = null) =>
        new("sub", CreateConfig(requiresSession: true), stopSource.Token, deadletterQueue, NullLoggerFactory.Instance, timeProvider);

    private static QueueConfig CreateConfig(uint timeToLiveHours = 1, bool requiresSession = false) =>
        new("sub") { TimeToLive = Duration.FromHours(timeToLiveHours), RequiresSession = requiresSession };

    private Topic CreateTopic(params IMessageTarget[] subscriptions) =>
        new("topic", subscriptions, NullLoggerFactory.Instance, timeProvider, stopSource.Token);

    private AmqpMessage CreateMessage(string id, TimeSpan? delay = null, string? sessionId = null)
    {
        var message = AmqpMessage.Create(new AmqpValue { Value = "body" });
        message.Properties.MessageId = id;
        message.Properties.GroupId = sessionId;
        if (delay is not null)
        {
            message.MessageAnnotations.Map[AmqpMessageConstants.ScheduledEnqueueTime] = UtcNow + delay.Value;
        }

        return message;
    }

    private static object GetState(AmqpMessage message) => message.MessageAnnotations.Map[AmqpMessageConstants.MessageState];

    private static string[] GetIds(IEnumerable<AmqpMessage> messages) =>
        messages.Select(x => x.Properties.MessageId.ToString()!).ToArray();

    [Fact]
    public async Task Enqueue_Scheduled_IsAvailableExactlyOnTimeWithNewSequenceNumber()
    {
        using var queue = CreateQueue();
        Assert.Equal(1, queue.Enqueue(CreateMessage("a", delay)));
        Assert.Equal(2, queue.Enqueue(CreateMessage("b")));
        Assert.Equal(2, (await queue.DequeueAsync()).GetSequenceNumber());
        var next = queue.DequeueAsync().AsTask();

        timeProvider.Advance(delay - tick);
        var scheduled = queue.Peek(1, null).Single();
        Assert.False(next.IsCompleted);
        Assert.Equal(AmqpMessageConstants.ScheduledState, GetState(scheduled));

        timeProvider.Advance(tick);
        var message = await next.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(3, message.GetSequenceNumber());
        Assert.Equal(AmqpMessageConstants.ActiveState, GetState(message));
        Assert.Equal(UtcNow, message.MessageAnnotations.Map[AmqpMessageConstants.EnqueuedTime]);
        // the time to live starts when it's enqueued
        Assert.Equal(UtcNow + TimeSpan.FromHours(1), message.Properties.AbsoluteExpiryTime);
        Assert.Equal(["b", "a"], GetIds(queue.Peek(10, null)));

        // the peeked copy is not changed
        Assert.Equal(1, scheduled.GetSequenceNumber());
        Assert.Equal(AmqpMessageConstants.ScheduledState, GetState(scheduled));
    }

    [Fact]
    public void Enqueue_Scheduled_AreEnqueuedInTheOrderOfTheirTime()
    {
        // long enough to keep the first ones until the last one is due
        using var queue = CreateQueue(timeToLiveHours: 24 * 7);
        queue.Enqueue(CreateMessage("last", TimeSpan.FromDays(3)));
        queue.Enqueue(CreateMessage("second", delay));
        queue.Enqueue(CreateMessage("third", delay));
        queue.Enqueue(CreateMessage("first", delay / 2));

        // longer than the maximum delay of the timer
        timeProvider.Advance(TimeSpan.FromDays(2));
        Assert.Equal(["last", "first", "second", "third"], GetIds(queue.Peek(10, null)));

        timeProvider.Advance(TimeSpan.FromDays(1));
        Assert.Equal(["first", "second", "third", "last"], GetIds(queue.Peek(10, null)));
    }

    [Fact]
    public void Scheduled_CanNotBeLockedOrRemoved()
    {
        using var queue = CreateQueue();
        var sequenceNumber = queue.Enqueue(CreateMessage("a", delay));
        var message = queue.Peek(1, null).Single();

        Assert.False(queue.TryLock(message, link).IsSuccess);
        Assert.False(queue.TryReEnqueue(message));
        Assert.False(queue.TryRemove(message));
        Assert.False(queue.TryLockDeferred([sequenceNumber], link).IsSuccess);
    }

    [Fact]
    public void TryCancelScheduled_RemovesAllOrNone()
    {
        using var queue = CreateQueue();
        var first = queue.Enqueue(CreateMessage("a", delay));
        var second = queue.Enqueue(CreateMessage("b", delay * 2));
        var active = queue.Enqueue(CreateMessage("c"));

        Assert.False(queue.TryCancelScheduled([first, active]));
        Assert.False(queue.TryCancelScheduled([first, 100]));
        Assert.Equal(3, queue.Peek(10, null).Count);

        Assert.True(queue.TryCancelScheduled([first, first]));
        Assert.False(queue.TryCancelScheduled([first]));

        timeProvider.Advance(delay * 2);
        Assert.Equal(["c", "b"], GetIds(queue.Peek(10, null)));
        Assert.False(queue.TryCancelScheduled([second]));
    }

    [Fact]
    public async Task Scheduled_BelongsToItsSessionOnlyWhenItIsDue()
    {
        using var queue = CreateSessionQueue();
        queue.Enqueue(CreateMessage("a", delay, "session"));

        Assert.Empty(queue.GetSessionIds());
        Assert.Single(queue.Peek(1, null, "session"));
        var sessionLock = queue.TryAcceptSession("other", link).Value!;
        var next = queue.AcceptNextSessionAsync("link2", delay * 2);
        Assert.False(next.IsCompleted);

        timeProvider.Advance(delay);
        Assert.Equal(["session"], queue.GetSessionIds());
        Assert.False(queue.TryGetNext(sessionLock).IsSuccess);
        var accepted = await next.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("session", accepted.Value!.SessionId);
        Assert.True(queue.TryGetNext(accepted.Value).IsSuccess);
    }

    [Fact]
    public void Scheduled_WithoutSession_IsDeadletteredWhenItIsDue()
    {
        using var deadletterQueue = CreateQueue();
        using var queue = CreateSessionQueue(deadletterQueue);
        queue.Enqueue(CreateMessage("a", delay));
        Assert.Empty(deadletterQueue.Peek(1, null));

        timeProvider.Advance(delay);
        Assert.Empty(queue.Peek(1, null));
        Assert.Equal(AmqpMessageConstants.ActiveState, GetState(deadletterQueue.Peek(1, null).Single()));
    }

    [Fact]
    public void Topic_SubscriptionsReceiveTheMessagesWhenTheyAreDue()
    {
        using var first = CreateQueue();
        using var second = CreateQueue();
        using var topic = CreateTopic(first, second);
        var message = CreateMessage("a", delay);
        message.Header.Ttl = 1000;
        Assert.Equal(1, topic.Enqueue(message));
        Assert.Equal(2, topic.Enqueue(CreateMessage("b")));
        Assert.Equal(["b"], GetIds(first.Peek(10, null)));

        timeProvider.Advance(delay);
        foreach (var subscription in new[] { first, second })
        {
            Assert.Equal(["b", "a"], GetIds(subscription.Peek(10, null)));
            var forwarded = subscription.Peek(10, null)[1];
            Assert.Equal(AmqpMessageConstants.ActiveState, GetState(forwarded));
            Assert.Equal(UtcNow.AddSeconds(1), forwarded.Properties.AbsoluteExpiryTime);
        }
    }

    [Fact]
    public void Topic_CancelScheduled_RemovesAllOrNone()
    {
        using var subscription = CreateQueue();
        using var topic = CreateTopic(subscription);
        var first = topic.Enqueue(CreateMessage("a", delay));
        topic.Enqueue(CreateMessage("b", delay));

        Assert.False(topic.TryCancelScheduled([first, 100]));
        Assert.True(topic.TryCancelScheduled([first]));

        timeProvider.Advance(delay);
        Assert.Equal(["b"], GetIds(subscription.Peek(10, null)));
    }

    [Fact]
    public void Topic_EnqueueFails_TheOtherMessagesAreStillSent()
    {
        // it doesn't have a dead-letter queue, so it can't accept a message without a session
        using var subscription = CreateSessionQueue();
        using var topic = CreateTopic(subscription);
        topic.Enqueue(CreateMessage("a", delay));
        topic.Enqueue(CreateMessage("b", delay, "session"));

        timeProvider.Advance(delay);
        Assert.Equal(["b"], GetIds(subscription.Peek(10, null)));
    }

    [Fact]
    public void Stop_ScheduledIsNotEnqueued()
    {
        using var queue = CreateQueue();
        queue.Enqueue(CreateMessage("a", delay));

        stopSource.Cancel();
        timeProvider.Advance(delay * 2);

        Assert.Equal(AmqpMessageConstants.ScheduledState, GetState(queue.Peek(1, null).Single()));
    }
}
