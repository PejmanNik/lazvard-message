using Microsoft.Azure.Amqp;
using Microsoft.Azure.Amqp.Framing;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lazvard.Message.Amqp.Server.UnitTests;

public class ConsumerTests
{
    private static SendingAmqpLink CreateLink(uint credit, SettleMode settleMode) => new(new AmqpLinkSettings
    {
        LinkName = "link",
        Role = false,
        TotalLinkCredit = credit,
        SettleType = settleMode,
    });

    private static async Task<(MessageQueue, AmqpMessage)> CreateQueueAsync()
    {
        var queue = new MessageQueue(new TopicSubscriptionConfig("sub"), CancellationToken.None, null, NullLoggerFactory.Instance);
        queue.Enqueue(AmqpMessage.Create(new AmqpValue { Value = "body" }));

        return (queue, await queue.DequeueAsync());
    }

    [Theory]
    [InlineData(SettleMode.SettleOnDispose)]
    [InlineData(SettleMode.SettleOnSend)]
    public async Task TryToDeliver_SendFails_ReleasesTheMessage(SettleMode settleMode)
    {
        var (queue, message) = await CreateQueueAsync();
        // the link isn't attached to a session, so it fails to send
        var target = new Consumer(CreateLink(1, settleMode), queue, () => { }, NullLoggerFactory.Instance);

        Assert.Equal(DeliveryResult.Delivered, target.TryToDeliver(message));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        var released = await queue.DequeueAsync(timeout.Token);
        Assert.Equal(1u, released.Header.DeliveryCount);
    }

    [Fact]
    public async Task TryToDeliver_NoCredit_DoesNotLockTheMessage()
    {
        var (queue, message) = await CreateQueueAsync();
        var target = new Consumer(CreateLink(0, SettleMode.SettleOnDispose), queue, () => { }, NullLoggerFactory.Instance);

        Assert.Equal(DeliveryResult.NoCredit, target.TryToDeliver(message));
        Assert.True(queue.TryLock(message, "other").IsSuccess);
    }

    [Fact]
    public async Task TryToDeliver_LockedMessage_KeepsTheCredit()
    {
        var (queue, message) = await CreateQueueAsync();
        queue.TryLock(message, "other");
        var target = new Consumer(CreateLink(1, SettleMode.SettleOnDispose), queue, () => { }, NullLoggerFactory.Instance);

        Assert.Equal(DeliveryResult.MessageNotAvailable, target.TryToDeliver(message));
        Assert.True(target.HasCredit);
    }
}
