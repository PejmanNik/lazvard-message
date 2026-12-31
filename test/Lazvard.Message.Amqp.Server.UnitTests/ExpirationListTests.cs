using Microsoft.Extensions.Time.Testing;
using Moq;

namespace Lazvard.Message.Amqp.Server.UnitTests;

public class ExpirationListTests
{
    private static readonly TimeSpan lockTime = TimeSpan.FromSeconds(30);

    private readonly FakeTimeProvider timeProvider = new();
    private readonly CancellationTokenSource stopSource = new();
    private readonly ExpirationList target;
    private readonly Mock<Action<BrokerMessage>> onExpiration;

    public ExpirationListTests()
    {
        onExpiration = new Mock<Action<BrokerMessage>>();
        target = new ExpirationList(
            onExpiration.Object,
            timeProvider,
            stopSource.Token);
    }

    private BrokerMessage BuildMessage(TimeSpan? duration = null)
    {
        var lockedUntil = timeProvider.GetUtcNow().UtcDateTime + (duration ?? lockTime);
        return new BrokerMessage(new Mock<AmqpMessage>().Object)
            .Lock(Guid.NewGuid(), lockedUntil, "link");
    }

    [Fact]
    public void TryAddAndRemoveBeforeExpiration_DonNotCallOnExpiration()
    {
        var brokerMessage = BuildMessage();

        var added = target.TryAdd(brokerMessage);
        Assert.True(added);

        var removed = target.TryRemove(brokerMessage.LockToken, brokerMessage.LockHolderLink);
        Assert.True(removed.IsSuccess);

        timeProvider.Advance(lockTime);

        onExpiration.Verify(x => x(It.IsAny<BrokerMessage>()), Times.Never);
    }

    [Fact]
    public void TryAddAndRemoveAfterExpiration_ReturnFailure()
    {
        var brokerMessage = BuildMessage();

        var added = target.TryAdd(brokerMessage);
        Assert.True(added);

        timeProvider.Advance(lockTime);

        var removed = target.TryRemove(brokerMessage.LockToken, brokerMessage.LockHolderLink);
        Assert.False(removed.IsSuccess);

        onExpiration.Verify(x => x(It.Is<BrokerMessage>(bm => bm == brokerMessage)), Times.Once);
    }

    [Fact]
    public void Expiration_IsReportedExactlyOnTime()
    {
        var brokerMessage = BuildMessage();
        target.TryAdd(brokerMessage);

        timeProvider.Advance(lockTime - TimeSpan.FromMilliseconds(1));
        Assert.True(target.TryGet(brokerMessage.LockToken, brokerMessage.LockHolderLink).IsSuccess);
        onExpiration.Verify(x => x(It.IsAny<BrokerMessage>()), Times.Never);

        timeProvider.Advance(TimeSpan.FromMilliseconds(1));
        Assert.False(target.TryGet(brokerMessage.LockToken, brokerMessage.LockHolderLink).IsSuccess);
        onExpiration.Verify(x => x(brokerMessage), Times.Once);
        Assert.Equal(0, target.Count);
    }

    [Fact]
    public void Expiration_ShorterLockAddedLater_IsReportedFirst()
    {
        var longLock = BuildMessage(lockTime * 2);
        var shortLock = BuildMessage(lockTime);
        target.TryAdd(longLock);
        target.TryAdd(shortLock);

        timeProvider.Advance(lockTime);
        onExpiration.Verify(x => x(shortLock), Times.Once);
        onExpiration.Verify(x => x(longLock), Times.Never);

        timeProvider.Advance(lockTime);
        onExpiration.Verify(x => x(longLock), Times.Once);
    }

    [Fact]
    public void Expiration_LongerThanTheMaximumTimerDelay_IsReportedOnTime()
    {
        var brokerMessage = BuildMessage(TimeSpan.FromDays(3));
        target.TryAdd(brokerMessage);

        timeProvider.Advance(TimeSpan.FromDays(2));
        onExpiration.Verify(x => x(brokerMessage), Times.Never);

        timeProvider.Advance(TimeSpan.FromDays(1));
        onExpiration.Verify(x => x(brokerMessage), Times.Once);
    }

    [Fact]
    public void Expiration_AfterStop_IsNotReported()
    {
        target.TryAdd(BuildMessage());

        stopSource.Cancel();
        timeProvider.Advance(lockTime * 2);

        onExpiration.Verify(x => x(It.IsAny<BrokerMessage>()), Times.Never);
    }

    [Fact]
    public void TryAdd_AddingExistingItem_ReturnsFalse()
    {
        var brokerMessage = BuildMessage();

        var added1 = target.TryAdd(brokerMessage);
        Assert.True(added1);

        var added2 = target.TryAdd(brokerMessage);
        Assert.False(added2);
    }

    [Fact]
    public void TryToRemove_NonExisting_ReturnFailure()
    {
        var removalResult = target.TryRemove(Guid.NewGuid(), "NotExist");
        Assert.False(removalResult.IsSuccess);
    }

    [Fact]
    public void TryGet_ItemExists_ReturnsMessage()
    {
        var brokerMessage = BuildMessage();
        target.TryAdd(brokerMessage);

        var result = target.TryGet(brokerMessage.LockToken, brokerMessage.LockHolderLink);

        Assert.True(result.IsSuccess);
        Assert.Equal(brokerMessage, result.Value);
    }

    [Fact]
    public void TryGet_ItemDoesNotExists_ReturnsFailure()
    {
        var result = target.TryGet(Guid.NewGuid(), "NotExist");

        Assert.False(result.IsSuccess);
    }
}
