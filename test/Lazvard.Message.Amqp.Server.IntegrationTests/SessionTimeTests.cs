using Microsoft.Azure.Amqp;
using Microsoft.Extensions.Time.Testing;

namespace Lazvard.Message.Amqp.Server.IntegrationTests;

/// <summary>
/// The session tests that depend on the clock of the server
/// </summary>
[Collection(ManualTimeCollection.Collection)]
public class SessionTimeTests
{
    private static readonly TimeSpan waitTime = TimeSpan.FromSeconds(5);
    // it's in the configuration of the queue
    private static readonly TimeSpan lockDuration = TimeSpan.FromSeconds(1);

    private readonly ServiceBusClient client;
    private readonly FakeTimeProvider time;
    private readonly int port;

    public SessionTimeTests(ManualTimeFixture fixture)
    {
        client = fixture.Client;
        time = fixture.Time;
        port = fixture.Port;
    }

    [Fact]
    public async Task AcceptNextSession_NoSession_TimesOut()
    {
        await using var noRetryClient = new ServiceBusClient(ClientFixture.GetConnectionString(port),
            new ServiceBusClientOptions { RetryOptions = new ServiceBusRetryOptions { MaxRetries = 0 } });
        var next = noRetryClient.AcceptNextSessionAsync(SessionQueues.Timeout);

        // there is no way to know when the server starts to wait
        using var timeout = new CancellationTokenSource(waitTime);
        while (!next.IsCompleted)
        {
            time.Advance(TimeSpan.FromMinutes(1));
            await Task.Delay(10, timeout.Token);
        }

        var exception = await Assert.ThrowsAsync<ServiceBusException>(() => next);
        Assert.Equal(ServiceBusFailureReason.ServiceTimeout, exception.Reason);
        // it's the answer of the server, not the timeout of the client
        Assert.Contains("There is no available session", exception.ToString());
    }

    [Fact]
    public async Task LockExpiration_ReleasesTheSession()
    {
        await using var sender = client.CreateSender(SessionQueues.Expiration);
        await sender.SendMessageAsync(new ServiceBusMessage("1") { SessionId = "a" });

        await using var receiver1 = await client.AcceptSessionAsync(SessionQueues.Expiration, "a");
        var message1 = await receiver1.ReceiveMessageAsync(waitTime);

        // keep it longer than the lock duration
        for (var i = 0; i < 3; i++)
        {
            time.Advance(lockDuration * 0.6);
            await receiver1.RenewSessionLockAsync();
            Assert.Equal(time.GetUtcNow() + lockDuration, receiver1.SessionLockedUntil);
        }

        time.Advance(lockDuration);

        await using var receiver2 = await client.AcceptNextSessionAsync(SessionQueues.Expiration).WaitAsync(waitTime);
        Assert.Equal("a", receiver2.SessionId);
        Assert.Equal(2, (await receiver2.ReceiveMessageAsync(waitTime)).DeliveryCount);

        Assert.True(receiver1.IsClosed);
        // the client disposes the receiver as soon as the server closes its link
        await Assert.ThrowsAnyAsync<Exception>(() => receiver1.CompleteMessageAsync(message1));
        Assert.NotNull(await receiver2.PeekMessageAsync(0));
    }

    [Fact]
    public async Task LockExpiration_ClosesTheLinkWithSessionLockLost()
    {
        var (connection, link) = await SessionTests.OpenLinkAsync(SessionQueues.Expiration, "raw", port: port);
        var closed = new TaskCompletionSource();
        link.SafeAddClosed((_, _) => closed.TrySetResult());

        time.Advance(lockDuration);
        await closed.Task.WaitAsync(waitTime);

        var exception = Assert.IsType<AmqpException>(link.TerminalException);
        Assert.Equal("com.microsoft:session-lock-lost", exception.Error.Condition.Value);

        await connection.CloseAsync(waitTime);
    }
}
