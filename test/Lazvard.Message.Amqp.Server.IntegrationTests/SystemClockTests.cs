namespace Lazvard.Message.Amqp.Server.IntegrationTests;

/// <summary>
/// The other tests of the locks, the scheduled messages and the expiration use a manual clock, these check that the real timers work too
/// </summary>
[Collection(ServerCollection.Collection)]
public class SystemClockTests : IClientFixture
{
    private static readonly TimeSpan waitTime = TimeSpan.FromSeconds(10);
    private readonly ServiceBusClient client;

    public SystemClockTests(ClientFixture clientFixture)
    {
        client = clientFixture.Client;
    }

    [Fact]
    public async Task ScheduledMessage_IsReceivedAfterItsTime()
    {
        await using var sender = client.CreateSender(IsolatedQueues.Schedule);
        await using var receiver = client.CreateReceiver(IsolatedQueues.Schedule);

        var dueTime = DateTimeOffset.UtcNow.AddSeconds(1);
        await sender.ScheduleMessageAsync(new ServiceBusMessage("scheduled"), dueTime);
        var message = await receiver.ReceiveMessageAsync(waitTime);

        Assert.Equal("scheduled", message?.Body.ToString());
        Assert.InRange(message!.EnqueuedTime, dueTime.AddMilliseconds(-1), dueTime + waitTime);
    }

    [Fact]
    public async Task ExpiredMessage_IsDeadletteredAfterItsTime()
    {
        await using var sender = client.CreateSender(IsolatedQueues.ExpirationSystemClock);
        await using var receiver = client.CreateReceiver(
            IsolatedQueues.ExpirationSystemClock, new ServiceBusReceiverOptions { SubQueue = SubQueue.DeadLetter });

        await sender.SendMessageAsync(new ServiceBusMessage("expired") { TimeToLive = TimeSpan.FromSeconds(1) });
        var message = await receiver.ReceiveMessageAsync(waitTime);

        Assert.Equal("expired", message?.Body.ToString());
        Assert.InRange(message!.EnqueuedTime, message.ExpiresAt, message.ExpiresAt + waitTime);
    }

    [Fact]
    public async Task ExpiredLock_ReleasesTheMessage()
    {
        await using var sender = client.CreateSender("Topic1");
        await using var receiver = client.CreateReceiver("Topic1", "Subscription1");

        await sender.SendMessageAsync(new ServiceBusMessage("a"));
        var first = await receiver.ReceiveMessageAsync(waitTime);
        var second = await receiver.ReceiveMessageAsync(waitTime);

        Assert.Equal(first.SequenceNumber, second?.SequenceNumber);
        Assert.Equal(2, second!.DeliveryCount);
        Assert.InRange(DateTimeOffset.UtcNow, first.LockedUntil, DateTimeOffset.MaxValue);
        await receiver.CompleteMessageAsync(second);
    }
}
