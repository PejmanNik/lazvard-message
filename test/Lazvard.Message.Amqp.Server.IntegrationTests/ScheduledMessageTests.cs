using Microsoft.Extensions.Time.Testing;

namespace Lazvard.Message.Amqp.Server.IntegrationTests;

[Collection(ManualTimeCollection.Collection)]
public class ScheduledMessageTests
{
    private const string topic = "ScheduledTopic";

    private static readonly TimeSpan delay = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan tick = TimeSpan.FromMilliseconds(1);
    private static readonly TimeSpan waitTime = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan shortTime = TimeSpan.FromMilliseconds(200);
    private readonly ServiceBusClient client;
    private readonly FakeTimeProvider time;
    private readonly int port;

    public ScheduledMessageTests(ManualTimeFixture fixture)
    {
        client = fixture.Client;
        time = fixture.Time;
        port = fixture.Port;
    }

    private static void AssertReceivedOnTime(ServiceBusReceivedMessage? message, string body, DateTimeOffset dueTime)
    {
        Assert.NotNull(message);
        Assert.Equal(body, message.Body.ToString());
        Assert.Equal(ServiceBusMessageState.Active, message.State);
        Assert.Equal(dueTime, message.ScheduledEnqueueTime);
        Assert.Equal(dueTime, message.EnqueuedTime);
    }

    [Fact]
    public async Task ScheduleMessage_Queue_IsPeekedAndThenReceivedOnTime()
    {
        await using var sender = client.CreateSender(IsolatedQueues.Schedule);
        await using var receiver = client.CreateReceiver(IsolatedQueues.Schedule);

        var dueTime = time.GetUtcNow() + delay;
        var sequenceNumber = await sender.ScheduleMessageAsync(new ServiceBusMessage("scheduled") { MessageId = "id" }, dueTime);

        time.Advance(delay - tick);
        var peeked = await receiver.PeekMessageAsync();
        Assert.Equal(sequenceNumber, peeked.SequenceNumber);
        Assert.Equal(ServiceBusMessageState.Scheduled, peeked.State);
        Assert.Equal(0, peeked.DeliveryCount);

        time.Advance(tick);
        var message = await receiver.ReceiveMessageAsync(waitTime);
        AssertReceivedOnTime(message, "scheduled", dueTime);
        Assert.Equal("id", message.MessageId);
        Assert.NotEqual(sequenceNumber, message.SequenceNumber);

        await receiver.CompleteMessageAsync(message);
        Assert.Null(await receiver.PeekMessageAsync(0));
    }

    [Fact]
    public async Task SendMessages_WithScheduledEnqueueTime_DoNotBlockTheOthers()
    {
        await using var sender = client.CreateSender(IsolatedQueues.ScheduleSend);
        await using var receiver = client.CreateReceiver(IsolatedQueues.ScheduleSend);

        var dueTime = time.GetUtcNow() + delay;
        await sender.SendMessagesAsync(
        [
            new ServiceBusMessage("later") { ScheduledEnqueueTime = dueTime },
            new ServiceBusMessage("now"),
        ]);

        var first = await receiver.ReceiveMessageAsync(waitTime);
        Assert.Equal("now", first.Body.ToString());
        // otherwise its lock expires too
        await receiver.CompleteMessageAsync(first);

        time.Advance(delay);
        AssertReceivedOnTime(await receiver.ReceiveMessageAsync(waitTime), "later", dueTime);
    }

    [Fact]
    public async Task CancelScheduledMessages_OnlyTheOthersAreReceived()
    {
        await using var sender = client.CreateSender(IsolatedQueues.ScheduleCancel);
        await using var receiver = client.CreateReceiver(IsolatedQueues.ScheduleCancel);

        var dueTime = time.GetUtcNow() + delay;
        var sequenceNumbers = await sender.ScheduleMessagesAsync(
            Enumerable.Range(0, 4).Select(x => new ServiceBusMessage(x.ToString())), dueTime);
        Assert.Equal(4, sequenceNumbers.Distinct().Count());

        await sender.CancelScheduledMessageAsync(sequenceNumbers[0]);
        await sender.CancelScheduledMessagesAsync([sequenceNumbers[1], sequenceNumbers[3]]);

        // none of them is canceled if one of them is not found
        var exception = await Assert.ThrowsAsync<ServiceBusException>(
            () => sender.CancelScheduledMessagesAsync([sequenceNumbers[2], sequenceNumbers[0]]));
        Assert.Equal(ServiceBusFailureReason.MessageNotFound, exception.Reason);

        time.Advance(delay);
        AssertReceivedOnTime(await receiver.ReceiveMessageAsync(waitTime), "2", dueTime);
        Assert.Null(await receiver.ReceiveMessageAsync(shortTime));

        // it's too late to cancel it
        await Assert.ThrowsAsync<ServiceBusException>(() => sender.CancelScheduledMessageAsync(sequenceNumbers[2]));
    }

    [Fact]
    public async Task ScheduleMessage_InThePast_IsReceivedImmediately()
    {
        await using var sender = client.CreateSender(IsolatedQueues.SchedulePast);
        await using var receiver = client.CreateReceiver(IsolatedQueues.SchedulePast);

        var sequenceNumber = await sender.ScheduleMessageAsync(new ServiceBusMessage("past"), time.GetUtcNow().AddMinutes(-1));
        var message = await receiver.ReceiveMessageAsync(waitTime);

        Assert.Equal("past", message.Body.ToString());
        Assert.Equal(sequenceNumber, message.SequenceNumber);
    }

    [Fact]
    public async Task ScheduleMessage_Topic_EachSubscriptionGetsItOnTime()
    {
        await using var sender = client.CreateSender(topic);
        await using var receiver1 = client.CreateReceiver(topic, "Subscription1");
        await using var receiver2 = client.CreateReceiver(topic, "Subscription2");

        var dueTime = time.GetUtcNow() + delay;
        var canceled = await sender.ScheduleMessageAsync(new ServiceBusMessage("canceled"), dueTime);
        await sender.ScheduleMessageAsync(new ServiceBusMessage("scheduled"), dueTime);
        await sender.SendMessageAsync(new ServiceBusMessage("sent") { ScheduledEnqueueTime = dueTime + tick });
        await sender.CancelScheduledMessageAsync(canceled);

        // it stays in the topic until it's due
        Assert.Null(await receiver1.PeekMessageAsync());

        // the order of the delivery is not guaranteed when both of them are available
        time.Advance(delay);
        foreach (var receiver in new[] { receiver1, receiver2 })
        {
            AssertReceivedOnTime(await receiver.ReceiveMessageAsync(waitTime), "scheduled", dueTime);
        }

        time.Advance(tick);
        foreach (var receiver in new[] { receiver1, receiver2 })
        {
            AssertReceivedOnTime(await receiver.ReceiveMessageAsync(waitTime), "sent", dueTime + tick);
            Assert.Null(await receiver.ReceiveMessageAsync(shortTime));
        }
    }

    [Fact]
    public async Task ScheduleMessage_Session_IsReceivedByItsSession()
    {
        await using var sender = client.CreateSender(SessionQueues.Schedule);
        var dueTime = time.GetUtcNow() + delay;

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => sender.ScheduleMessageAsync(new ServiceBusMessage("invalid"), dueTime));
        await sender.ScheduleMessageAsync(new ServiceBusMessage("scheduled") { SessionId = "a" }, dueTime);

        time.Advance(delay);
        await using var receiver = await client.AcceptNextSessionAsync(SessionQueues.Schedule);
        Assert.Equal("a", receiver.SessionId);
        AssertReceivedOnTime(await receiver.ReceiveMessageAsync(waitTime), "scheduled", dueTime);
    }

    [Fact]
    public async Task ScheduleMessage_Subscription_IsNotAllowed()
    {
        await using var sender = client.CreateSender($"{topic}/Subscriptions/Subscription1");

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => sender.ScheduleMessageAsync(new ServiceBusMessage("invalid"), time.GetUtcNow() + delay));
    }

    [Fact]
    public async Task ScheduleMessage_InParallel_KeepsEachMessageAndItsResponse()
    {
        const int count = 300;
        await using var sender = client.CreateSender(IsolatedQueues.ScheduleParallel);
        await using var receiver = client.CreateReceiver(IsolatedQueues.ScheduleParallel);
        var dueTime = time.GetUtcNow() + delay;

        // the binary values can point to the received buffer, which the library reuses for the next requests
        static byte[] CreateData(int id) => Enumerable.Repeat((byte)id, 500).ToArray();

        var sequenceNumbers = await Task.WhenAll(Enumerable.Range(0, count).Select(async id =>
        {
            var message = new ServiceBusMessage(CreateData(id)) { MessageId = id.ToString() };
            message.ApplicationProperties["data"] = CreateData(id);
            var sequenceNumber = await sender.ScheduleMessageAsync(message, dueTime);
            await receiver.PeekMessagesAsync(5, 0);

            return sequenceNumber;
        }));

        for (var id = 0; id < count; id++)
        {
            var message = await receiver.PeekMessageAsync(sequenceNumbers[id]);

            Assert.Equal(sequenceNumbers[id], message.SequenceNumber);
            Assert.Equal(id.ToString(), message.MessageId);
            Assert.Equal(CreateData(id), message.Body.ToArray());
            Assert.Equal(CreateData(id), message.ApplicationProperties["data"]);
        }
    }

    [Theory]
    [InlineData("EmptyTopic", "There is no subscriber")]
    [InlineData("EmptyTopic/Subscriptions/unknown", "Can not find the subscription")]
    public async Task ScheduleMessage_NobodyCanReceive_Fails(string address, string error)
    {
        // the client retries some of the errors
        await using var noRetryClient = new ServiceBusClient(ClientFixture.GetConnectionString(port),
            new ServiceBusClientOptions { RetryOptions = new ServiceBusRetryOptions { MaxRetries = 0 } });
        await using var sender = noRetryClient.CreateSender(address);

        var exception = await Assert.ThrowsAnyAsync<Exception>(
            () => sender.ScheduleMessageAsync(new ServiceBusMessage("invalid"), time.GetUtcNow() + delay));
        Assert.Contains(error, exception.ToString());
    }

    [Fact]
    public async Task PeekMessage_Topic_IsNotAllowed()
    {
        await using var receiver = client.CreateReceiver(topic);

        await Assert.ThrowsAsync<InvalidOperationException>(() => receiver.PeekMessageAsync());
    }
}
