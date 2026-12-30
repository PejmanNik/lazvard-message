using Lazvard.Message.Amqp.Server.Helpers;

namespace Lazvard.Message.Amqp.Server.UnitTests.Helpers;

public class AsyncAutoResetEventTests
{
    [Fact]
    public async Task Set_BeforeWaiting_IsKeptOnlyOnce()
    {
        var target = new AsyncAutoResetEvent();
        target.Set();
        target.Set();

        await target.WaitAsync(CancellationToken.None);

        Assert.False(target.WaitAsync(CancellationToken.None).IsCompleted);
    }
}
