using Microsoft.Extensions.Time.Testing;

namespace Lazvard.Message.Amqp.Server.IntegrationTests;

[Collection(ManualTimeCollection.Collection)]
public class MessageExpirationTests
{
    private const string topic = "ExpirationTopic";

    private static readonly TimeSpan timeToLive = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan tick = TimeSpan.FromMilliseconds(1);
    private static readonly TimeSpan waitTime = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan shortTime = TimeSpan.FromMilliseconds(200);
    private static readonly ServiceBusReceiverOptions deadletterOptions = new() { SubQueue = SubQueue.DeadLetter };

    private readonly ServiceBusClient client;
    private readonly FakeTimeProvider time;

    public MessageExpirationTests(ManualTimeFixture fixture)
    {
        client = fixture.Client;
        time = fixture.Time;
    }

    private async Task SendAsync(string entity, params ServiceBusMessage[] messages)
    {
        await using var sender = client.CreateSender(entity);
        await sender.SendMessagesAsync(messages);
    }

    private static ServiceBusMessage CreateMessage(string body, string? sessionId = null) =>
        new(body) { TimeToLive = timeToLive, SessionId = sessionId };

    private static void AssertExpired(ServiceBusReceivedMessage? message, string body)
    {
        Assert.NotNull(message);
        Assert.Equal(body, message.Body.ToString());
        Assert.Equal("TTLExpiredException", message.DeadLetterReason);
        Assert.NotEmpty(message.DeadLetterErrorDescription);
    }

    [Fact]
    public async Task Expired_IsDroppedByDefault()
    {
        await SendAsync(IsolatedQueues.ExpirationDrop, CreateMessage("expired"), new ServiceBusMessage("active"));
        await using var receiver = client.CreateReceiver(IsolatedQueues.ExpirationDrop);
        await using var deadletterReceiver = client.CreateReceiver(IsolatedQueues.ExpirationDrop, deadletterOptions);

        time.Advance(timeToLive - tick);
        Assert.Equal(2, (await receiver.PeekMessagesAsync(10, 0)).Count);

        time.Advance(tick);
        var message = await receiver.ReceiveMessageAsync(waitTime);
        Assert.Equal("active", message.Body.ToString());
        await receiver.CompleteMessageAsync(message);
        Assert.Null(await receiver.ReceiveMessageAsync(shortTime));
        Assert.Null(await deadletterReceiver.PeekMessageAsync());
    }

    [Fact]
    public async Task Expired_DeadletteringIsEnabled_IsReceivedFromTheDeadletterQueue()
    {
        await SendAsync(IsolatedQueues.ExpirationDeadLetter, CreateMessage("expired"));
        await using var receiver = client.CreateReceiver(IsolatedQueues.ExpirationDeadLetter);
        await using var deadletterReceiver = client.CreateReceiver(IsolatedQueues.ExpirationDeadLetter, deadletterOptions);

        time.Advance(timeToLive);
        var expiredTime = time.GetUtcNow();
        // the messages of the dead-letter queue don't expire
        time.Advance(timeToLive * 2);

        Assert.Null(await receiver.PeekMessageAsync());
        var message = await deadletterReceiver.ReceiveMessageAsync(waitTime);
        AssertExpired(message, "expired");
        Assert.Equal(expiredTime, message.ExpiresAt);
        await deadletterReceiver.CompleteMessageAsync(message);
    }

    [Fact]
    public async Task ExpiredWhileLocked_CanBeCompletedButNotAbandoned()
    {
        await SendAsync(IsolatedQueues.ExpirationLocked, CreateMessage("message"), CreateMessage("message"));
        await using var receiver = client.CreateReceiver(IsolatedQueues.ExpirationLocked);
        await using var deadletterReceiver = client.CreateReceiver(IsolatedQueues.ExpirationLocked, deadletterOptions);
        var completed = await receiver.ReceiveMessageAsync(waitTime);
        var abandoned = await receiver.ReceiveMessageAsync(waitTime);

        time.Advance(timeToLive);
        await receiver.CompleteMessageAsync(completed);
        Assert.Null(await deadletterReceiver.PeekMessageAsync());

        await receiver.AbandonMessageAsync(abandoned);
        AssertExpired(await deadletterReceiver.ReceiveMessageAsync(waitTime), "message");
        Assert.Null(await receiver.PeekMessageAsync(0));
    }

    [Fact]
    public async Task ExpiredWhileDeferred_CanStillBeReceived()
    {
        await SendAsync(IsolatedQueues.ExpirationDeferred, CreateMessage("deferred"));
        await using var receiver = client.CreateReceiver(IsolatedQueues.ExpirationDeferred);
        var message = await receiver.ReceiveMessageAsync(waitTime);
        await receiver.DeferMessageAsync(message);

        time.Advance(timeToLive * 2);
        var deferred = await receiver.ReceiveDeferredMessageAsync(message.SequenceNumber);
        Assert.Equal("deferred", deferred.Body.ToString());
        await receiver.CompleteMessageAsync(deferred);
    }

    [Fact]
    public async Task Expired_Topic_EachSubscriptionUsesItsOwnSettings()
    {
        await SendAsync(topic, new ServiceBusMessage("message"));
        await using var shortReceiver = client.CreateReceiver(topic, "Short");
        await using var longReceiver = client.CreateReceiver(topic, "Long");
        await using var deadletterReceiver = client.CreateReceiver(topic, "Short", deadletterOptions);

        // it's in the configuration of the subscription
        time.Advance(TimeSpan.FromMinutes(1));

        Assert.Null(await shortReceiver.PeekMessageAsync());
        AssertExpired(await deadletterReceiver.ReceiveMessageAsync(waitTime), "message");
        Assert.Equal("message", (await longReceiver.ReceiveMessageAsync(waitTime))?.Body.ToString());
    }

    [Fact]
    public async Task Expired_Session_TheOtherMessagesOfTheSessionAreReceived()
    {
        await SendAsync(SessionQueues.MessageExpiration,
            CreateMessage("expired", "a"), new ServiceBusMessage("active") { SessionId = "a" }, CreateMessage("expired", "b"));

        time.Advance(timeToLive);

        await using var receiver = await client.AcceptNextSessionAsync(SessionQueues.MessageExpiration);
        Assert.Equal("a", receiver.SessionId);
        Assert.Equal("active", (await receiver.ReceiveMessageAsync(waitTime))?.Body.ToString());
        Assert.Null(await receiver.ReceiveMessageAsync(shortTime));
    }
}
