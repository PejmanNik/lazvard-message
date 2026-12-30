using Azure.Messaging.ServiceBus;

namespace Lazvard.Message.Amqp.Server.IntegrationTests;

[Collection(ServerCollection.Collection)]
public class SettlementTests : IClientFixture
{
    private static readonly TimeSpan waitTime = TimeSpan.FromSeconds(2);
    private static readonly ServiceBusReceiverOptions deadLetterOptions = new() { SubQueue = SubQueue.DeadLetter };
    private readonly ServiceBusClient client;

    public SettlementTests(ClientFixture clientFixture)
    {
        client = clientFixture.Client;
    }

    private async Task SendAsync(string queue, params ServiceBusMessage[] messages)
    {
        await using var sender = client.CreateSender(queue);
        foreach (var message in messages)
        {
            await sender.SendMessageAsync(message);
        }
    }

    [Fact]
    public async Task Receive_OnlyLocksTheRequestedMessages()
    {
        await SendAsync(IsolatedQueues.Credit, new("1"), new("2"), new("3"), new("4"));

        await using var receiver1 = client.CreateReceiver(IsolatedQueues.Credit);
        var first = await receiver1.ReceiveMessageAsync(waitTime);

        await using var receiver2 = client.CreateReceiver(IsolatedQueues.Credit);
        var others = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            var message = await receiver2.ReceiveMessageAsync(waitTime);
            Assert.NotNull(message);
            others.Add(message.Body.ToString());
        }

        Assert.Equal(["1", "2", "3", "4"], others.Append(first.Body.ToString()).Order());
    }

    [Fact]
    public async Task Receive_WaitingWithManyCredits_GetsAllOfTheMessages()
    {
        await using var receiver = client.CreateReceiver(IsolatedQueues.Prefetch, new ServiceBusReceiverOptions { PrefetchCount = 100 });
        Assert.Null(await receiver.ReceiveMessageAsync(TimeSpan.FromMilliseconds(100)));

        await using var sender = client.CreateSender(IsolatedQueues.Prefetch);
        await sender.SendMessagesAsync(Enumerable.Range(0, 100).Select(x => new ServiceBusMessage(x.ToString())));

        var bodies = new HashSet<string>();
        while (bodies.Count < 100 && await receiver.ReceiveMessageAsync(waitTime) is { } message)
        {
            Assert.True(bodies.Add(message.Body.ToString()));
            await receiver.CompleteMessageAsync(message);
        }

        Assert.Equal(100, bodies.Count);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(500_000)]
    public async Task Receive_KeepsTheBodyAfterAbandon(int size)
    {
        var body = new byte[size];
        Random.Shared.NextBytes(body);
        await SendAsync(IsolatedQueues.LargeBody, new ServiceBusMessage(body));

        await using var receiver = client.CreateReceiver(IsolatedQueues.LargeBody);
        var message = await receiver.ReceiveMessageAsync(waitTime);
        Assert.Equal(body, message.Body.ToArray());
        await receiver.AbandonMessageAsync(message);

        message = await receiver.ReceiveMessageAsync(waitTime);
        Assert.Equal(body, message.Body.ToArray());
        Assert.Equal(2, message.DeliveryCount);
        await receiver.CompleteMessageAsync(message);
    }

    [Fact]
    public async Task ReceiveAndDelete_RemovesTheMessage()
    {
        await SendAsync(IsolatedQueues.ReceiveAndDelete, new ServiceBusMessage("a"));

        await using var receiver = client.CreateReceiver(IsolatedQueues.ReceiveAndDelete, new ServiceBusReceiverOptions
        {
            ReceiveMode = ServiceBusReceiveMode.ReceiveAndDelete
        });

        Assert.NotNull(await receiver.ReceiveMessageAsync(waitTime));
        Assert.Null(await receiver.PeekMessageAsync(0));
    }

    [Fact]
    public async Task Receive_TwoReceiversWithTheSameIdentifier_BothGetMessages()
    {
        await using var receiver1 = client.CreateReceiver(IsolatedQueues.SharedIdentifier, new ServiceBusReceiverOptions { Identifier = "id" });
        await using var receiver2 = client.CreateReceiver(IsolatedQueues.SharedIdentifier, new ServiceBusReceiverOptions { Identifier = "id" });

        await SendAsync(IsolatedQueues.SharedIdentifier, new("1"), new("2"));

        Assert.NotNull(await receiver1.ReceiveMessageAsync(waitTime));
        Assert.NotNull(await receiver2.ReceiveMessageAsync(waitTime));
    }

    [Fact]
    public async Task DeadLetter_KeepsTheReasonAndProperties()
    {
        await SendAsync(IsolatedQueues.DeadLetterReason, new ServiceBusMessage("a"));

        await using var receiver = client.CreateReceiver(IsolatedQueues.DeadLetterReason);
        var message = await receiver.ReceiveMessageAsync(waitTime);
        await receiver.DeadLetterMessageAsync(message, new Dictionary<string, object> { ["key"] = "value" }, "reason", "description");

        await using var deadLetterReceiver = client.CreateReceiver(IsolatedQueues.DeadLetterReason, deadLetterOptions);
        var deadLetter = await deadLetterReceiver.ReceiveMessageAsync(waitTime);

        Assert.Equal("reason", deadLetter.DeadLetterReason);
        Assert.Equal("description", deadLetter.DeadLetterErrorDescription);
        Assert.Equal("value", deadLetter.ApplicationProperties["key"]);
    }

    [Fact]
    public async Task DeadLetter_DeferredMessage_KeepsTheReason()
    {
        await SendAsync(IsolatedQueues.DeadLetterDeferred, new ServiceBusMessage("a"));

        // the deferred messages are settled by the management link
        await using var receiver = client.CreateReceiver(IsolatedQueues.DeadLetterDeferred);
        var message = await receiver.ReceiveMessageAsync(waitTime);
        await receiver.DeferMessageAsync(message);
        var deferred = await receiver.ReceiveDeferredMessageAsync(message.SequenceNumber);
        await receiver.DeadLetterMessageAsync(deferred, new Dictionary<string, object> { ["key"] = "value" }, "reason", "description");

        await using var deadLetterReceiver = client.CreateReceiver(IsolatedQueues.DeadLetterDeferred, deadLetterOptions);
        var deadLetter = await deadLetterReceiver.ReceiveMessageAsync(waitTime);

        Assert.Equal("reason", deadLetter.DeadLetterReason);
        Assert.Equal("description", deadLetter.DeadLetterErrorDescription);
        Assert.Equal("value", deadLetter.ApplicationProperties["key"]);

        // the lock is already released
        var exception = await Assert.ThrowsAsync<ServiceBusException>(() => receiver.CompleteMessageAsync(deferred));
        Assert.Equal(ServiceBusFailureReason.MessageLockLost, exception.Reason);
    }

    [Fact]
    public async Task Abandon_MaxDeliveryCount_SetsTheDeadLetterReason()
    {
        await SendAsync(IsolatedQueues.MaxDelivery, new ServiceBusMessage("a"));

        await using var receiver = client.CreateReceiver(IsolatedQueues.MaxDelivery);
        for (var i = 0; i < 2; i++)
        {
            await receiver.AbandonMessageAsync(await receiver.ReceiveMessageAsync(waitTime));
        }

        await using var deadLetterReceiver = client.CreateReceiver(IsolatedQueues.MaxDelivery, deadLetterOptions);
        var deadLetter = await deadLetterReceiver.ReceiveMessageAsync(waitTime);

        Assert.Equal("MaxDeliveryCountExceeded", deadLetter.DeadLetterReason);
    }

    [Fact]
    public async Task AbandonAndDefer_ModifyTheProperties()
    {
        await SendAsync(IsolatedQueues.ModifiedProperties, new ServiceBusMessage("a"));

        await using var receiver = client.CreateReceiver(IsolatedQueues.ModifiedProperties);
        var message = await receiver.ReceiveMessageAsync(waitTime);
        await receiver.AbandonMessageAsync(message, new Dictionary<string, object> { ["abandon"] = 1 });

        message = await receiver.ReceiveMessageAsync(waitTime);
        Assert.Equal(1, message.ApplicationProperties["abandon"]);
        await receiver.DeferMessageAsync(message, new Dictionary<string, object> { ["defer"] = "value" });

        var deferred = await receiver.ReceiveDeferredMessageAsync(message.SequenceNumber);
        Assert.Equal(1, deferred.ApplicationProperties["abandon"]);
        Assert.Equal("value", deferred.ApplicationProperties["defer"]);
    }

    [Fact]
    public async Task ReceiveDeferred_OneIsMissing_LeavesTheOthersAvailable()
    {
        await SendAsync(IsolatedQueues.PartialDefer, new ServiceBusMessage("a"));

        await using var receiver = client.CreateReceiver(IsolatedQueues.PartialDefer);
        var message = await receiver.ReceiveMessageAsync(waitTime);
        await receiver.DeferMessageAsync(message);

        await using var deleteReceiver = client.CreateReceiver(IsolatedQueues.PartialDefer, new ServiceBusReceiverOptions
        {
            ReceiveMode = ServiceBusReceiveMode.ReceiveAndDelete
        });
        await Assert.ThrowsAsync<ServiceBusException>(() =>
            deleteReceiver.ReceiveDeferredMessagesAsync([message.SequenceNumber, 1000]));

        Assert.NotNull(await deleteReceiver.ReceiveDeferredMessageAsync(message.SequenceNumber));
    }

    [Fact]
    public async Task Peek_ReturnsEveryMessageInOrder()
    {
        await SendAsync(IsolatedQueues.PeekFrom, new("1"), new("2"), new("3"));

        await using var receiver = client.CreateReceiver(IsolatedQueues.PeekFrom);
        var bodies = new List<string>();
        while (await receiver.PeekMessageAsync() is { } message)
        {
            bodies.Add(message.Body.ToString());
        }

        Assert.Equal(["1", "2", "3"], bodies);
        Assert.Equal(2, (await receiver.PeekMessageAsync(2)).SequenceNumber);
    }

    [Fact]
    public async Task Send_WithTimeToLive_UsesTheSmallerValue()
    {
        await SendAsync(IsolatedQueues.TimeToLive,
            new ServiceBusMessage("short") { TimeToLive = TimeSpan.FromMinutes(5) },
            new ServiceBusMessage("long") { TimeToLive = TimeSpan.FromDays(100) },
            new ServiceBusMessage("default"));

        await using var receiver = client.CreateReceiver(IsolatedQueues.TimeToLive);
        var messages = (await receiver.PeekMessagesAsync(3, 0)).ToDictionary(x => x.Body.ToString());

        Assert.Equal(TimeSpan.FromMinutes(5), messages["short"].TimeToLive);
        Assert.Equal(TimeSpan.FromDays(14), messages["long"].TimeToLive);
        Assert.Equal(TimeSpan.FromDays(14), messages["default"].TimeToLive);
    }
}
