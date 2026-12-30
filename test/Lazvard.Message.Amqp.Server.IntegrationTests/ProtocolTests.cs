using Microsoft.Azure.Amqp;
using Microsoft.Azure.Amqp.Encoding;
using Microsoft.Azure.Amqp.Framing;

namespace Lazvard.Message.Amqp.Server.IntegrationTests;

/// <summary>
/// The requests that the Azure SDK never sends
/// </summary>
[Collection(ServerCollection.Collection)]
public sealed class ProtocolTests : IAsyncLifetime
{
    private const string queue = IsolatedQueues.Protocol;
    private static readonly TimeSpan timeout = TimeSpan.FromSeconds(3);
    private AmqpConnection connection = null!;
    private AmqpSession session = null!;

    public async Task InitializeAsync()
    {
        connection = await new AmqpConnectionFactory().OpenConnectionAsync($"amqp://localhost:{ServerFixture.Port}", timeout);
        session = connection.CreateSession(new AmqpSessionSettings());
        await session.OpenAsync(timeout);
    }

    public Task DisposeAsync() => connection.CloseAsync(timeout);

    private async Task<(int Status, string? Condition)> RequestAsync(string? operation, object? body, string? linkName = "link")
    {
        var link = new RequestResponseAmqpLink("test", session, $"{queue}/$management", new Fields());
        await link.OpenAsync(timeout);

        var request = body is null
            ? AmqpMessage.Create(new Data { Value = new ArraySegment<byte>([1]) })
            : AmqpMessage.Create(new AmqpValue { Value = body });
        if (operation is not null) request.ApplicationProperties.Map["operation"] = operation;
        if (linkName is not null) request.ApplicationProperties.Map["associated-link-name"] = linkName;
        using var response = await link.RequestAsync(request, timeout);

        response.ApplicationProperties.Map.TryGetValue("errorCondition", out AmqpSymbol condition);
        var result = ((int)response.ApplicationProperties.Map["statusCode"], condition.Value);
        await link.CloseAsync(timeout);

        return result;
    }

    private static AmqpMap CreateMap(params (string Key, object Value)[] items)
    {
        var map = new AmqpMap();
        foreach (var (key, value) in items) map.Add(new MapKey(key), value);

        return map;
    }

    [Fact]
    public async Task Management_InvalidRequests_ReturnBadRequest()
    {
        Assert.Equal(400, (await RequestAsync(null, new AmqpMap())).Status);
        Assert.Equal(400, (await RequestAsync("unknown", new AmqpMap())).Status);
        Assert.Equal(400, (await RequestAsync("com.microsoft:update-disposition", new AmqpMap())).Status);
        Assert.Equal(400, (await RequestAsync("com.microsoft:receive-by-sequence-number", new AmqpMap())).Status);
        Assert.Equal(400, (await RequestAsync("com.microsoft:peek-message", new AmqpMap())).Status);
        Assert.Equal(400, (await RequestAsync("com.microsoft:schedule-message", new AmqpMap())).Status);
        Assert.Equal(400, (await RequestAsync("com.microsoft:schedule-message",
            CreateMap(("messages", new List<AmqpMap> { CreateMap(("message-id", "a")) })))).Status);
        Assert.Equal(400, (await RequestAsync("com.microsoft:cancel-scheduled-message", new AmqpMap())).Status);
        Assert.Equal(400, (await RequestAsync("com.microsoft:renew-lock", CreateMap(("lock-tokens", new[] { Guid.NewGuid() })), linkName: null)).Status);
    }

    [Theory]
    [InlineData("com.microsoft:renew-lock")]
    [InlineData("com.microsoft:update-disposition")]
    public async Task Management_LostLock_ReturnsLockLost(string operation)
    {
        var result = await RequestAsync(operation, CreateMap(
            ("lock-tokens", new[] { Guid.NewGuid() }), ("disposition-status", "completed")));

        Assert.Equal((410, "com.microsoft:message-lock-lost"), result);
    }

    [Fact]
    public async Task Management_HandlerThrows_ReturnsInternalError()
    {
        // the parameters should be in a map
        var result = await RequestAsync("com.microsoft:peek-message", null);

        Assert.Equal(500, result.Status);
    }

    private async Task<Outcome> SendAsync(string address, AmqpMessage message, uint? format = null)
    {
        message.MessageFormat = format;
        var link = new SendingAmqpLink(session, new AmqpLinkSettings
        {
            LinkName = Guid.NewGuid().ToString(),
            Role = false,
            Source = new Source { Address = "test" },
            Target = new Target { Address = address },
            SettleType = SettleMode.SettleOnDispose,
        });
        await link.OpenAsync(timeout);
        var outcome = await link.SendMessageAsync(message, new ArraySegment<byte>([1]), AmqpConstants.NullBinary, timeout);
        await link.CloseAsync(timeout);

        return outcome;
    }

    [Fact]
    public async Task Send_InvalidBatch_IsRejected()
    {
        var message = AmqpMessage.Create(new AmqpValue { Value = "not a batch" });

        Assert.IsType<Rejected>(await SendAsync(queue, message, AmqpConstants.AmqpBatchedMessageFormat));
    }

    [Fact]
    public async Task Send_ManagementRequestWithUnknownReplyTo_IsRejected()
    {
        var message = AmqpMessage.Create(new AmqpValue { Value = new AmqpMap() });
        message.Properties.ReplyTo = "unknown";

        Assert.IsType<Rejected>(await SendAsync($"{queue}/$management", message));
    }

    [Fact]
    public async Task Send_TopicWithoutSubscription_IsRejected()
    {
        Assert.IsType<Rejected>(await SendAsync("EmptyTopic", AmqpMessage.Create(new AmqpValue { Value = "a" })));
    }

    [Fact]
    public async Task Attach_DuplicatedReplyAddress_ClosesTheLink()
    {
        ReceivingAmqpLink CreateLink() => new(session, new AmqpLinkSettings
        {
            LinkName = Guid.NewGuid().ToString(),
            Role = true,
            Source = new Source { Address = $"{queue}/$management" },
            Target = new Target { Address = "same-address" },
            SettleType = SettleMode.SettleOnSend,
        });

        var first = CreateLink();
        await first.OpenAsync(timeout);

        var second = CreateLink();
        var closed = new TaskCompletionSource();
        second.SafeAddClosed((_, _) => closed.TrySetResult());
        try
        {
            await second.OpenAsync(timeout);
        }
        catch (AmqpException)
        {
            // it depends on the order of the attach and detach frames
        }

        await closed.Task.WaitAsync(timeout);
        Assert.Equal(AmqpObjectState.Opened, first.State);
    }
}
