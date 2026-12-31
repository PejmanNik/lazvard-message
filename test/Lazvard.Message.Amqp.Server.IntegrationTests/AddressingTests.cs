using Microsoft.Extensions.Time.Testing;

namespace Lazvard.Message.Amqp.Server.IntegrationTests;

[Collection(ManualTimeCollection.Collection)]
public class AddressingTests
{
    private static readonly TimeSpan waitTime = TimeSpan.FromSeconds(2);
    private readonly ServiceBusClient client;
    private readonly FakeTimeProvider time;

    public AddressingTests(ManualTimeFixture fixture)
    {
        client = fixture.Client;
        time = fixture.Time;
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
    public async Task Queue_Peek_ReturnsTheMessage()
    {
        await SendAsync(IsolatedQueues.Peek, new ServiceBusMessage("a"));

        await using var receiver = client.CreateReceiver(IsolatedQueues.Peek);
        var message = await receiver.PeekMessageAsync(0);

        Assert.Equal("a", message.Body.ToString());
    }

    [Fact]
    public async Task Connection_CanOpenManyLinks()
    {
        // each of them is authorized by a request, more than the initial credit of the link that receives them
        for (var i = 0; i < 250; i++)
        {
            await using var receiver = client.CreateReceiver(IsolatedQueues.ManyLinks);
            Assert.Null(await receiver.PeekMessageAsync().WaitAsync(TimeSpan.FromSeconds(10)));
        }
    }

    [Fact]
    public async Task Queue_RenewLock_ExtendsTheLock()
    {
        await SendAsync(IsolatedQueues.Renew, new ServiceBusMessage("a"));

        await using var receiver = client.CreateReceiver(IsolatedQueues.Renew);
        var message = await receiver.ReceiveMessageAsync(waitTime);
        var lockedUntil = message.LockedUntil;

        var elapsed = TimeSpan.FromSeconds(30);
        time.Advance(elapsed);
        await receiver.RenewMessageLockAsync(message);

        Assert.Equal(lockedUntil + elapsed, message.LockedUntil);
        await receiver.CompleteMessageAsync(message);
    }

    [Fact]
    public async Task Queue_Defer_CanReceiveTheDeferredMessage()
    {
        await SendAsync(IsolatedQueues.Defer, new ServiceBusMessage("a"));

        await using var receiver = client.CreateReceiver(IsolatedQueues.Defer);
        var message = await receiver.ReceiveMessageAsync(waitTime);
        await receiver.DeferMessageAsync(message);

        var deferred = await receiver.ReceiveDeferredMessageAsync(message.SequenceNumber);
        Assert.Equal("a", deferred.Body.ToString());
        await receiver.CompleteMessageAsync(deferred);
    }

    [Fact]
    public async Task Queue_DeadLetter_CanReceiveFromTheDeadLetterQueue()
    {
        await SendAsync(IsolatedQueues.DeadLetter, new ServiceBusMessage("a"));

        await using var receiver = client.CreateReceiver(IsolatedQueues.DeadLetter);
        var message = await receiver.ReceiveMessageAsync(waitTime);
        await receiver.DeadLetterMessageAsync(message);

        await using var deadLetterReceiver = client.CreateReceiver(IsolatedQueues.DeadLetter, new ServiceBusReceiverOptions
        {
            SubQueue = SubQueue.DeadLetter
        });
        var deadLetter = await deadLetterReceiver.ReceiveMessageAsync(waitTime);

        Assert.Equal("a", deadLetter?.Body.ToString());
        await deadLetterReceiver.CompleteMessageAsync(deadLetter);
    }

    [Fact]
    public async Task Queue_PeekDeadLetterQueue_ReturnsTheMessage()
    {
        await SendAsync(IsolatedQueues.DeadLetterPeek, new ServiceBusMessage("a"));

        await using var receiver = client.CreateReceiver(IsolatedQueues.DeadLetterPeek);
        await receiver.DeadLetterMessageAsync(await receiver.ReceiveMessageAsync(waitTime));

        await using var deadLetterReceiver = client.CreateReceiver(IsolatedQueues.DeadLetterPeek, new ServiceBusReceiverOptions
        {
            SubQueue = SubQueue.DeadLetter
        });

        Assert.NotNull(await deadLetterReceiver.PeekMessageAsync(0));
    }

    [Fact]
    public async Task Send_WithReplyTo_KeepsTheReplyTo()
    {
        await SendAsync(IsolatedQueues.ReplyTo, new ServiceBusMessage("a") { ReplyTo = "other-queue" });

        await using var receiver = client.CreateReceiver(IsolatedQueues.ReplyTo);
        var message = await receiver.ReceiveMessageAsync(waitTime);

        Assert.Equal("other-queue", message.ReplyTo);
        await receiver.CompleteMessageAsync(message);
    }

    [Fact]
    public async Task Send_Batch_EachMessageIsDelivered()
    {
        await using var sender = client.CreateSender(IsolatedQueues.Batch);
        await sender.SendMessagesAsync(
        [
            new ServiceBusMessage("a") { MessageId = "1", ApplicationProperties = { ["key"] = 1 } },
            new ServiceBusMessage("b") { MessageId = "2", Subject = "subject" },
        ]);

        await using var receiver = client.CreateReceiver(IsolatedQueues.Batch);
        var messages = new Dictionary<string, ServiceBusReceivedMessage>();
        while (messages.Count < 2 && await receiver.ReceiveMessageAsync(waitTime) is { } message)
        {
            messages.Add(message.MessageId, message);
            await receiver.CompleteMessageAsync(message);
        }

        Assert.Equal("a", messages["1"].Body.ToString());
        Assert.Equal(1, messages["1"].ApplicationProperties["key"]);
        Assert.Equal("b", messages["2"].Body.ToString());
        Assert.Equal("subject", messages["2"].Subject);
    }

    [Theory]
    [InlineData("mixedcase", IsolatedQueues.MixedCase)]
    [InlineData(IsolatedQueues.Nested, "Parent/Child")]
    public async Task EntityName_IsCaseInsensitiveAndCanBeNested(string sendTo, string receiveFrom)
    {
        await SendAsync(sendTo, new ServiceBusMessage("a"));

        await using var receiver = client.CreateReceiver(receiveFrom);
        var message = await receiver.ReceiveMessageAsync(waitTime);

        Assert.Equal("a", message?.Body.ToString());
        await receiver.CompleteMessageAsync(message);
    }
}
