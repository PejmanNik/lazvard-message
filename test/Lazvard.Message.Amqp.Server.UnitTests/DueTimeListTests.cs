using Microsoft.Extensions.Time.Testing;

namespace Lazvard.Message.Amqp.Server.UnitTests;

public class DueTimeListTests
{
    private static readonly TimeSpan delay = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan tick = TimeSpan.FromMilliseconds(1);

    private readonly FakeTimeProvider timeProvider = new();
    private readonly CancellationTokenSource stopSource = new();
    private readonly Lock syncLock = new();
    private readonly List<long> reported = [];
    private readonly DueTimeList target;

    public DueTimeListTests()
    {
        target = new("list", syncLock, OnDue, timeProvider, NullLogger.Instance, stopSource.Token);
    }

    private void OnDue(long sequenceNumber)
    {
        Assert.True(syncLock.IsHeldByCurrentThread);
        reported.Add(sequenceNumber);
        if (sequenceNumber < 0) throw new InvalidOperationException("failed");
    }

    private DateTime In(TimeSpan time) => timeProvider.GetUtcNow().UtcDateTime + time;

    [Fact]
    public void Add_ReportsEachOfThemOnceOnTimeAndInOrder()
    {
        target.Add(1, In(delay * 2));
        target.Add(3, In(delay));
        target.Add(2, In(delay));

        timeProvider.Advance(delay - tick);
        Assert.Empty(reported);

        timeProvider.Advance(tick);
        Assert.Equal([2, 3], reported);

        timeProvider.Advance(delay * 2);
        Assert.Equal([2, 3, 1], reported);
    }

    [Fact]
    public void Add_LongerThanTheMaximumTimerDelay_IsReportedOnTime()
    {
        target.Add(1, In(TimeSpan.FromDays(60)));

        timeProvider.Advance(TimeSpan.FromDays(60) - tick);
        Assert.Empty(reported);

        timeProvider.Advance(tick);
        Assert.Equal([1], reported);
    }

    [Fact]
    public void Remove_OnlyTheOthersAreReported()
    {
        var dueTime = In(delay);
        target.Add(1, dueTime);
        target.Add(2, dueTime + delay);
        target.Remove(1, dueTime);
        target.Remove(10, dueTime);

        timeProvider.Advance(delay * 2);
        Assert.Equal([2], reported);
    }

    [Fact]
    public void Report_Fails_TheOthersAreStillReported()
    {
        target.Add(-1, In(delay));
        target.Add(1, In(delay));
        target.Add(2, In(delay * 2));

        timeProvider.Advance(delay * 2);
        Assert.Equal([-1, 1, 2], reported);
    }

    [Fact]
    public void Stop_NothingIsReported()
    {
        target.Add(1, In(delay));

        stopSource.Cancel();
        target.Add(2, In(delay / 2));
        timeProvider.Advance(delay * 2);

        Assert.Empty(reported);
    }
}
