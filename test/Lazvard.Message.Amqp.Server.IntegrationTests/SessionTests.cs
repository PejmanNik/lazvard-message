using Microsoft.Azure.Amqp;
using Microsoft.Azure.Amqp.Encoding;
using Microsoft.Azure.Amqp.Framing;
using System.Collections.Concurrent;

namespace Lazvard.Message.Amqp.Server.IntegrationTests;

[Collection(ServerCollection.Collection)]
public class SessionTests : IClientFixture
{
    private static readonly TimeSpan waitTime = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan shortTime = TimeSpan.FromMilliseconds(200);
    private readonly ServiceBusClient client;

    public SessionTests(ClientFixture clientFixture)
    {
        client = clientFixture.Client;
    }

    private static ServiceBusMessage CreateMessage(string sessionId, string body) => new(body) { SessionId = sessionId };

    private async Task SendAsync(string queue, params (string SessionId, string Body)[] messages)
    {
        await using var sender = client.CreateSender(queue);
        await sender.SendMessagesAsync(messages.Select(x => CreateMessage(x.SessionId, x.Body)));
    }

    private static ServiceBusClient CreateClient(TimeSpan tryTimeout) => new(
        $"Endpoint=sb://localhost:{ServerFixture.Port}/;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=1;UseDevelopmentEmulator=true;",
        new ServiceBusClientOptions { RetryOptions = new ServiceBusRetryOptions { TryTimeout = tryTimeout, MaxRetries = 0 } });

    private static async Task<List<string>> ReceiveAllAsync(ServiceBusSessionReceiver receiver, int count)
    {
        var bodies = new List<string>();
        while (bodies.Count < count && await receiver.ReceiveMessageAsync(waitTime) is { } message)
        {
            Assert.Equal(receiver.SessionId, message.SessionId);
            bodies.Add(message.Body.ToString());
            await receiver.CompleteMessageAsync(message);
        }

        return bodies;
    }

    [Fact]
    public async Task AcceptSession_ReceivesOnlyItsMessagesInOrder()
    {
        await SendAsync(SessionQueues.Order, Enumerable.Range(0, 60).Select(x => ($"s{x % 3}", x.ToString())).ToArray());

        await using var receiver1 = await client.AcceptSessionAsync(SessionQueues.Order, "s1");
        await using var receiver2 = await client.AcceptSessionAsync(SessionQueues.Order, "s2");
        Assert.InRange(receiver1.SessionLockedUntil, DateTimeOffset.UtcNow.AddSeconds(50), DateTimeOffset.UtcNow.AddSeconds(61));

        var results = await Task.WhenAll(ReceiveAllAsync(receiver1, 20), ReceiveAllAsync(receiver2, 20));

        Assert.Equal(Enumerable.Range(0, 20).Select(x => (x * 3 + 1).ToString()), results[0]);
        Assert.Equal(Enumerable.Range(0, 20).Select(x => (x * 3 + 2).ToString()), results[1]);
        Assert.Null(await receiver1.ReceiveMessageAsync(shortTime));

        // the messages that are sent later are received by the same receiver
        await SendAsync(SessionQueues.Order, ("s1", "new"));
        Assert.Equal(["new"], await ReceiveAllAsync(receiver1, 1));
    }

    [Fact]
    public async Task Receive_WithPrefetch_KeepsTheOrder()
    {
        await SendAsync(SessionQueues.Prefetch, Enumerable.Range(0, 100).Select(x => ("a", x.ToString())).ToArray());

        await using var receiver = await client.AcceptNextSessionAsync(SessionQueues.Prefetch,
            new ServiceBusSessionReceiverOptions { PrefetchCount = 30 });

        Assert.Equal(Enumerable.Range(0, 100).Select(x => x.ToString()), await ReceiveAllAsync(receiver, 100));
    }

    [Fact]
    public async Task AcceptNextSession_SkipsTheLockedSessions()
    {
        await SendAsync(SessionQueues.Next, ("a", "1"), ("b", "2"));

        await using var receiver1 = await client.AcceptNextSessionAsync(SessionQueues.Next);
        await using var receiver2 = await client.AcceptNextSessionAsync(SessionQueues.Next);

        Assert.Equal("a", receiver1.SessionId);
        Assert.Equal("b", receiver2.SessionId);
        Assert.Equal(["2"], await ReceiveAllAsync(receiver2, 1));
    }

    [Fact]
    public async Task AcceptNextSession_WaitsForTheFirstMessage()
    {
        var next = client.AcceptNextSessionAsync(SessionQueues.Wait);
        await Task.Delay(shortTime);
        Assert.False(next.IsCompleted);

        await SendAsync(SessionQueues.Wait, ("a", "1"));

        await using var receiver = await next.WaitAsync(waitTime);
        Assert.Equal("a", receiver.SessionId);
        Assert.Equal(["1"], await ReceiveAllAsync(receiver, 1));
    }

    [Fact]
    public async Task AcceptNextSession_Canceled_LeavesTheSessionAvailable()
    {
        using var source = new CancellationTokenSource(shortTime);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.AcceptNextSessionAsync(SessionQueues.Cancel, cancellationToken: source.Token));
        await Task.Delay(shortTime);

        await SendAsync(SessionQueues.Cancel, ("a", "1"));

        await using var receiver = await client.AcceptNextSessionAsync(SessionQueues.Cancel).WaitAsync(waitTime);
        Assert.Equal("a", receiver.SessionId);
    }

    [Fact]
    public async Task AcceptNextSession_NoSession_TimesOut()
    {
        await using var shortClient = CreateClient(TimeSpan.FromSeconds(1));

        var exception = await Assert.ThrowsAsync<ServiceBusException>(() =>
            shortClient.AcceptNextSessionAsync(SessionQueues.Timeout));

        Assert.Equal(ServiceBusFailureReason.ServiceTimeout, exception.Reason);
        // it's the answer of the server, not the timeout of the client
        Assert.Contains("There is no available session", exception.ToString());
    }

    [Fact]
    public async Task AcceptSession_AlreadyLocked_Fails()
    {
        await using var receiver = await client.AcceptSessionAsync(SessionQueues.Locked, "a");

        await using var shortClient = CreateClient(TimeSpan.FromSeconds(3));
        var exception = await Assert.ThrowsAsync<ServiceBusException>(() =>
            shortClient.AcceptSessionAsync(SessionQueues.Locked, "a"));

        Assert.Equal(ServiceBusFailureReason.SessionCannotBeLocked, exception.Reason);
    }

    [Fact]
    public async Task Close_ReleasesTheMessagesWithoutCountingTheDelivery()
    {
        await SendAsync(SessionQueues.Close, ("a", "1"), ("a", "2"));

        for (var i = 0; i < 4; i++)
        {
            await using var receiver = await client.AcceptNextSessionAsync(SessionQueues.Close).WaitAsync(waitTime);
            var message = await receiver.ReceiveMessageAsync(waitTime);

            Assert.Equal("1", message.Body.ToString());
            Assert.Equal(1, message.DeliveryCount);
        }

        // an abandoned message counts, and it's received again before the next one
        await using var last = await client.AcceptSessionAsync(SessionQueues.Close, "a");
        await last.AbandonMessageAsync(await last.ReceiveMessageAsync(waitTime));
        var abandoned = await last.ReceiveMessageAsync(waitTime);
        Assert.Equal("1", abandoned.Body.ToString());
        Assert.Equal(2, abandoned.DeliveryCount);
    }

    [Fact]
    public async Task LockExpiration_ReleasesTheSession()
    {
        await SendAsync(SessionQueues.Expiration, ("a", "1"));

        await using var receiver1 = await client.AcceptSessionAsync(SessionQueues.Expiration, "a");
        var message1 = await receiver1.ReceiveMessageAsync(waitTime);

        // keep it longer than the lock duration
        for (var i = 0; i < 3; i++)
        {
            await Task.Delay(600);
            var before = receiver1.SessionLockedUntil;
            await receiver1.RenewSessionLockAsync();
            Assert.True(receiver1.SessionLockedUntil > before);
        }

        await using var receiver2 = await client.AcceptNextSessionAsync(SessionQueues.Expiration).WaitAsync(waitTime);
        Assert.Equal("a", receiver2.SessionId);
        Assert.Equal(2, (await receiver2.ReceiveMessageAsync(waitTime)).DeliveryCount);

        Assert.True(receiver1.IsClosed);
        // the client disposes the receiver as soon as the server closes its link
        await Assert.ThrowsAnyAsync<Exception>(() => receiver1.CompleteMessageAsync(message1));
        Assert.NotNull(await receiver2.PeekMessageAsync(0));
    }

    [Fact]
    public async Task SessionState_IsKeptForTheNextReceiver()
    {
        await using (var receiver = await client.AcceptSessionAsync(SessionQueues.State, "a"))
        {
            Assert.Null(await receiver.GetSessionStateAsync());
            await receiver.SetSessionStateAsync(new BinaryData("state"));
            Assert.Equal("state", (await receiver.GetSessionStateAsync()).ToString());
        }

        await using (var receiver = await client.AcceptSessionAsync(SessionQueues.State, "a"))
        {
            Assert.Equal("state", (await receiver.GetSessionStateAsync()).ToString());
            await receiver.SetSessionStateAsync(null);
            Assert.Null(await receiver.GetSessionStateAsync());
        }

        await using var other = await client.AcceptSessionAsync(SessionQueues.State, "b");
        Assert.Null(await other.GetSessionStateAsync());
    }

    [Fact]
    public async Task Defer_OnlyTheSameSessionCanReceiveIt()
    {
        await SendAsync(SessionQueues.Defer, ("a", "1"), ("a", "2"));

        long sequenceNumber;
        await using (var receiver = await client.AcceptSessionAsync(SessionQueues.Defer, "a"))
        {
            var message = await receiver.ReceiveMessageAsync(waitTime);
            sequenceNumber = message.SequenceNumber;
            await receiver.DeferMessageAsync(message);
            Assert.Equal(["2"], await ReceiveAllAsync(receiver, 1));
        }

        await using var other = await client.AcceptSessionAsync(SessionQueues.Defer, "b");
        var exception = await Assert.ThrowsAsync<ServiceBusException>(() => other.ReceiveDeferredMessageAsync(sequenceNumber));
        Assert.Equal(ServiceBusFailureReason.MessageNotFound, exception.Reason);

        await using var same = await client.AcceptSessionAsync(SessionQueues.Defer, "a");
        var deferred = await same.ReceiveDeferredMessageAsync(sequenceNumber);
        Assert.Equal("1", deferred.Body.ToString());
        await same.CompleteMessageAsync(deferred);
        Assert.Null(await same.PeekMessageAsync(0));
    }

    [Fact]
    public async Task Peek_SessionReceiver_ReturnsOnlyItsMessages()
    {
        await SendAsync(SessionQueues.Peek, ("a", "1"), ("b", "2"), ("a", "3"));

        await using var receiver = await client.AcceptSessionAsync(SessionQueues.Peek, "a");
        Assert.Equal(["1", "3"], (await receiver.PeekMessagesAsync(10)).Select(x => x.Body.ToString()));

        await using var plainReceiver = client.CreateReceiver(SessionQueues.Peek);
        Assert.Equal(["1", "2", "3"], (await plainReceiver.PeekMessagesAsync(10)).Select(x => x.Body.ToString()));
    }

    [Fact]
    public async Task DeadLetter_IsReceivedWithoutSession()
    {
        await SendAsync(SessionQueues.DeadLetter, ("a", "1"));

        await using var receiver = await client.AcceptNextSessionAsync(SessionQueues.DeadLetter);
        await receiver.DeadLetterMessageAsync(await receiver.ReceiveMessageAsync(waitTime), "reason");

        await using var deadLetterReceiver = client.CreateReceiver(SessionQueues.DeadLetter,
            new ServiceBusReceiverOptions { SubQueue = SubQueue.DeadLetter });
        var deadLetter = await deadLetterReceiver.ReceiveMessageAsync(waitTime);

        Assert.Equal("reason", deadLetter.DeadLetterReason);
        Assert.Equal("a", deadLetter.SessionId);
        await deadLetterReceiver.CompleteMessageAsync(deadLetter);
    }

    [Fact]
    public async Task ReceiveAndDelete_RemovesTheMessages()
    {
        await SendAsync(SessionQueues.ReceiveAndDelete, ("a", "1"), ("a", "2"));

        await using var receiver = await client.AcceptNextSessionAsync(SessionQueues.ReceiveAndDelete,
            new ServiceBusSessionReceiverOptions { ReceiveMode = ServiceBusReceiveMode.ReceiveAndDelete });

        Assert.Equal("1", (await receiver.ReceiveMessageAsync(waitTime)).Body.ToString());
        Assert.Equal("2", (await receiver.ReceiveMessageAsync(waitTime)).Body.ToString());
        Assert.Null(await receiver.PeekMessageAsync(0));
    }

    [Fact]
    public async Task InvalidUse_IsRejected()
    {
        await using var sender = client.CreateSender(SessionQueues.Invalid);
        await Assert.ThrowsAsync<InvalidOperationException>(() => sender.SendMessageAsync(new ServiceBusMessage("a")));

        // none of the messages of the batch are sent
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sender.SendMessagesAsync([CreateMessage("a", "1"), new ServiceBusMessage("2")]));

        await using var plainReceiver = client.CreateReceiver(SessionQueues.Invalid);
        Assert.Null(await plainReceiver.PeekMessageAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => plainReceiver.ReceiveMessageAsync(waitTime));

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.AcceptSessionAsync("Queue1", "a"));
        await Assert.ThrowsAsync<NotSupportedException>(() => client.AcceptSessionAsync(SessionQueues.Invalid, "a",
            new ServiceBusSessionReceiverOptions { EnableNonExclusiveSession = true }));
    }

    [Fact]
    public async Task Topic_MessageWithoutSession_IsDeadLetteredOnlyInTheSessionSubscription()
    {
        await SendAsync("SessionTopic", ("a", "1"));
        await using var sender = client.CreateSender("SessionTopic");
        await sender.SendMessageAsync(new ServiceBusMessage("2"));

        await using var plainReceiver = client.CreateReceiver("SessionTopic", "Plain");
        Assert.Equal(["1", "2"], (await plainReceiver.PeekMessagesAsync(10)).Select(x => x.Body.ToString()));

        await using var receiver = await client.AcceptNextSessionAsync("SessionTopic", "Sessions");
        Assert.Equal(["1"], await ReceiveAllAsync(receiver, 1));

        await using var deadLetterReceiver = client.CreateReceiver("SessionTopic", "Sessions",
            new ServiceBusReceiverOptions { SubQueue = SubQueue.DeadLetter });
        var deadLetter = await deadLetterReceiver.ReceiveMessageAsync(waitTime);
        Assert.Equal("2", deadLetter.Body.ToString());
        Assert.Equal("Session ID is null.", deadLetter.DeadLetterReason);
    }

    [Fact]
    public async Task GetMessageSessions_ReturnsTheActiveSessionsAndTheStates()
    {
        async Task<List<string>> ListAsync(DateTimeOffset? updatedAfter = null)
        {
            var result = new List<string>();
            var sessions = updatedAfter is { } time
                ? client.GetMessageSessionsAsync(SessionQueues.List, time)
                : client.GetMessageSessionsAsync(SessionQueues.List);
            await foreach (var session in sessions) result.Add(session);

            return result;
        }

        Assert.Empty(await ListAsync());

        var messageSessions = Enumerable.Range(100, 150).Select(x => x.ToString()).ToArray();
        await SendAsync(SessionQueues.List, messageSessions.Select(x => (x, "body")).ToArray());
        var start = DateTimeOffset.UtcNow.AddSeconds(-1);
        await using var receiver = await client.AcceptSessionAsync(SessionQueues.List, "state");
        await receiver.SetSessionStateAsync(new BinaryData("a"));

        Assert.Equal([.. messageSessions, "state"], await ListAsync());
        Assert.Equal(["state"], await ListAsync(start));
        Assert.Empty(await ListAsync(DateTimeOffset.UtcNow.AddMinutes(1)));
    }

    [Fact]
    public async Task SessionProcessor_ProcessesEverySessionInOrder()
    {
        const int sessionCount = 6, messageCount = 10;
        var received = new ConcurrentDictionary<string, ConcurrentQueue<int>>();
        var errors = new ConcurrentQueue<Exception>();
        var remaining = sessionCount * messageCount;
        var done = new TaskCompletionSource();

        await using var processor = client.CreateSessionProcessor(SessionQueues.Processor, new ServiceBusSessionProcessorOptions
        {
            MaxConcurrentSessions = 2,
            SessionIdleTimeout = shortTime,
        });
        processor.ProcessMessageAsync += args =>
        {
            received.GetOrAdd(args.SessionId, _ => []).Enqueue(int.Parse(args.Message.Body.ToString()));
            if (Interlocked.Decrement(ref remaining) == 0) done.TrySetResult();
            return Task.CompletedTask;
        };
        processor.ProcessErrorAsync += args =>
        {
            errors.Enqueue(args.Exception);
            return Task.CompletedTask;
        };
        await processor.StartProcessingAsync();

        await SendAsync(SessionQueues.Processor, Enumerable.Range(0, sessionCount * messageCount)
            .Select(x => ($"s{x % sessionCount}", x.ToString())).ToArray());

        await done.Task.WaitAsync(TimeSpan.FromSeconds(15));
        await processor.StopProcessingAsync();

        Assert.Empty(errors);
        Assert.Equal(sessionCount, received.Count);
        Assert.All(received.Values, x => Assert.Equal(x.Order(), x));
        Assert.All(received.Values, x => Assert.Equal(messageCount, x.Count));
    }

    private static readonly AmqpSymbol filterName = "com.microsoft:session-filter";
    private static readonly TimeSpan amqpTimeout = TimeSpan.FromSeconds(3);

    private static async Task<(AmqpConnection, ReceivingAmqpLink)> OpenLinkAsync(
        string queue, object? filter, string? linkName = null)
    {
        var connection = await new AmqpConnectionFactory().OpenConnectionAsync($"amqp://localhost:{ServerFixture.Port}", amqpTimeout);
        var session = connection.CreateSession(new AmqpSessionSettings());
        await session.OpenAsync(amqpTimeout);

        var link = new ReceivingAmqpLink(session, new AmqpLinkSettings
        {
            LinkName = linkName ?? Guid.NewGuid().ToString(),
            Role = true,
            // the credit is sent before the session is accepted
            TotalLinkCredit = 1,
            AutoSendFlow = true,
            Source = new Source { Address = queue, FilterSet = new FilterSet { { filterName, filter } } },
            Target = new Target { Address = "test" },
            SettleType = SettleMode.SettleOnDispose,
        });
        await link.OpenAsync(amqpTimeout);

        return (connection, link);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("a")]
    public async Task Attach_DescribedFilter_RespondsInTheSameFormat(string? sessionId)
    {
        await SendAsync(SessionQueues.Described, ("a", "1"));

        // some of the clients in other languages send the filter as a described type
        var (connection, link) = await OpenLinkAsync(SessionQueues.Described, new DescribedType(filterName, sessionId));

        var filter = Assert.IsType<DescribedType>(((Source)link.Settings.Source).FilterSet[filterName]);
        Assert.Equal("a", filter.Value);
        Assert.NotNull(await link.ReceiveMessageAsync(amqpTimeout));

        await connection.CloseAsync(amqpTimeout);
    }

    private static async Task<int> RenewSessionAsync(AmqpConnection connection, string queue, string linkName, string sessionId)
    {
        var session = connection.CreateSession(new AmqpSessionSettings());
        await session.OpenAsync(amqpTimeout);
        var link = new RequestResponseAmqpLink("test", session, $"{queue}/$management", new Fields());
        await link.OpenAsync(amqpTimeout);

        using var request = AmqpMessage.Create(new AmqpValue { Value = new AmqpMap { { new MapKey("session-id"), sessionId } } });
        request.ApplicationProperties.Map["operation"] = "com.microsoft:renew-session-lock";
        request.ApplicationProperties.Map["associated-link-name"] = linkName;
        using var response = await link.RequestAsync(request, amqpTimeout);

        return (int)response.ApplicationProperties.Map["statusCode"];
    }

    private static string GetSessionId(ReceivingAmqpLink link) =>
        (string)((Source)link.Settings.Source).FilterSet[filterName];

    [Fact]
    public async Task SameLinkName_WaitingInTwoConnections_EachReceivesItsSession()
    {
        const string queue = SessionQueues.SameLinkName, linkName = "same";
        var opening = new[] { OpenLinkAsync(queue, null, linkName), OpenLinkAsync(queue, null, linkName) };
        await Task.Delay(shortTime);
        Assert.All(opening, x => Assert.False(x.IsCompleted));

        await SendAsync(queue, ("a", "1"), ("b", "2"));
        var links = await Task.WhenAll(opening);
        var sessionIds = links.Select(x => GetSessionId(x.Item2)).ToArray();
        Assert.Equal(["a", "b"], sessionIds.Order());

        for (var i = 0; i < 2; i++)
        {
            var (connection, link) = links[i];
            var message = await link.ReceiveMessageAsync(amqpTimeout);
            Assert.NotNull(message);
            Assert.Equal(sessionIds[i], message.Properties.GroupId);

            // the management requests only have the name of the link
            Assert.Equal(200, await RenewSessionAsync(connection, queue, linkName, sessionIds[i]));
            Assert.Equal(410, await RenewSessionAsync(connection, queue, linkName, sessionIds[1 - i]));

            var outcome = await link.DisposeMessageAsync(message.DeliveryTag, AmqpConstants.AcceptedOutcome, false, amqpTimeout);
            Assert.IsType<Accepted>(outcome);
        }

        foreach (var (connection, _) in links) await connection.CloseAsync(amqpTimeout);
    }

    [Fact]
    public async Task SameLinkName_HeldByAnotherConnection_AcceptsTheFreeSessions()
    {
        const string queue = SessionQueues.SameLinkNameHeld, linkName = "same";
        var (connection1, _) = await OpenLinkAsync(queue, "a", linkName);

        var (connection2, link2) = await OpenLinkAsync(queue, "b", linkName);
        Assert.Equal("b", GetSessionId(link2));

        await SendAsync(queue, ("c", "1"));
        var (connection3, link3) = await OpenLinkAsync(queue, null, linkName);
        Assert.Equal("c", GetSessionId(link3));

        foreach (var connection in new[] { connection1, connection2, connection3 }) await connection.CloseAsync(amqpTimeout);
    }

    [Fact]
    public async Task LockExpiration_ClosesTheLinkWithSessionLockLost()
    {
        var (connection, link) = await OpenLinkAsync(SessionQueues.Expiration, "raw");
        var closed = new TaskCompletionSource();
        link.SafeAddClosed((_, _) => closed.TrySetResult());

        await closed.Task.WaitAsync(amqpTimeout);

        var exception = Assert.IsType<AmqpException>(link.TerminalException);
        Assert.Equal("com.microsoft:session-lock-lost", exception.Error.Condition.Value);

        await connection.CloseAsync(amqpTimeout);
    }
}
