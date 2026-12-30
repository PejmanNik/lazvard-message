using Lazvard.Message.Amqp.Server.Constants;
using Lazvard.Message.Amqp.Server.Helpers;
using Microsoft.Azure.Amqp.Encoding;

namespace Lazvard.Message.Amqp.Server.UnitTests.Helpers;

public class AmqpMessageExtensionTests
{
    private static AmqpMessage AddSections(AmqpMessage message)
    {
        message.Header.Priority = 3;
        message.Properties.MessageId = "id";
        message.Properties.Subject = "subject";
        message.ApplicationProperties.Map["key"] = "value";
        message.MessageAnnotations.Map["annotation"] = 1;
        message.DeliveryAnnotations.Map["delivery"] = 2;

        return message;
    }

    private static Data CreateData(byte[] body) => new() { Value = new ArraySegment<byte>(body) };

    /// <summary>
    /// Build it from the encoded sections, like a message that is received from a client
    /// </summary>
    private static AmqpMessage CreateMessage(params byte[][] bodies)
    {
        var footer = AmqpMessage.Create();
        footer.Footer.Map["footer"] = 3;

        var payload = bodies
            .Select(x => AmqpMessage.Create(CreateData(x)))
            .Prepend(AddSections(AmqpMessage.Create()))
            .Append(footer)
            .SelectMany(x => x.GetMergedPayload())
            .ToArray();

        return AmqpMessage.CreateAmqpStreamMessage(new BufferListStream([new ArraySegment<byte>(payload)]), true);
    }

    // encode and decode it, like sending it to a client
    private static AmqpMessage Transfer(AmqpMessage message) =>
        AmqpMessage.CreateAmqpStreamMessage(new BufferListStream([message.GetMergedPayload()]), true);

    private static byte[] ReadBody(AmqpMessage message) =>
        message.DataBody.SelectMany(x => (ArraySegment<byte>)x.Value).ToArray();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Copies_KeepAllOfTheSections(bool isReceived)
    {
        var source = isReceived
            ? CreateMessage([1, 2], [], [3])
            : AddSections(AmqpMessage.Create([CreateData([1, 2]), CreateData([3])]));
        var stored = source.CreateStoredMessage();
        var lockToken = Guid.NewGuid();

        foreach (var copy in new[] { stored.CreateCopy(), stored.CreateLockedCopy(lockToken, DateTime.UnixEpoch) })
        {
            var result = Transfer(copy);

            Assert.Equal([1, 2, 3], ReadBody(result));
            Assert.Equal((byte?)3, result.Header.Priority);
            Assert.Equal("id", result.Properties.MessageId.ToString());
            Assert.Equal("subject", result.Properties.Subject);
            Assert.Equal("value", result.ApplicationProperties.Map["key"]);
            Assert.Equal(1, result.MessageAnnotations.Map["annotation"]);
            Assert.Equal(2, result.DeliveryAnnotations.Map["delivery"]);
            if (isReceived) Assert.Equal(3, result.Footer.Map["footer"]);
        }

        var readable = stored.CreateReadableCopy();
        Assert.Equal([1, 2, 3], ReadBody(readable));
        Assert.Equal("value", readable.ApplicationProperties.Map["key"]);

        var locked = Transfer(stored.CreateLockedCopy(lockToken, DateTime.UnixEpoch));
        Assert.Equal(lockToken, locked.DeliveryAnnotations.Map[AmqpMessageConstants.LockToken]);
        Assert.True(locked.MessageAnnotations.Map.TryGetValue(AmqpMessageConstants.LockedUntil, out DateTime _));
        Assert.False(stored.MessageAnnotations.Map.TryGetValue(AmqpMessageConstants.LockedUntil, out DateTime _));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1_000_000)]
    public void Copies_KeepTheBody(int size)
    {
        var body = new byte[size];
        Random.Shared.NextBytes(body);

        var stored = Transfer(AmqpMessage.Create(CreateData(body))).CreateStoredMessage();

        Assert.Equal(body, ReadBody(Transfer(stored.CreateCopy())));
        Assert.Equal(body, ReadBody(stored.CreateReadableCopy()));
    }

    [Fact]
    public void Copies_KeepAllOfTheSequences()
    {
        var source = AmqpMessage.Create([new AmqpSequence(new List<object> { 1, 2 }), new AmqpSequence(new List<object> { 3 })]);

        var result = Transfer(Transfer(source).CreateStoredMessage().CreateCopy());

        Assert.Equal([1, 2, 3], result.SequenceBody.SelectMany(x => x.List.Cast<int>()));
    }

    [Fact]
    public void TryGetLockToken_OnlyLockedCopiesHaveIt()
    {
        var stored = AmqpMessage.Create(CreateData([1])).CreateStoredMessage();
        var expected = Guid.NewGuid();

        Assert.True(stored.CreateLockedCopy(expected, DateTime.UnixEpoch).TryGetLockToken(out var lockToken));
        Assert.Equal(expected, lockToken);

        var copy = stored.CreateCopy();
        Assert.False(copy.TryGetLockToken(out _));

        copy.DeliveryTag = new ArraySegment<byte>(new byte[4]);
        Assert.False(copy.TryGetLockToken(out _));
    }

    [Fact]
    public void Copies_WithoutBody_AreValid()
    {
        var source = AmqpMessage.Create();
        source.Properties.MessageId = "id";

        var stored = Transfer(source).CreateStoredMessage();

        Assert.Equal("id", Transfer(stored.CreateCopy()).Properties.MessageId.ToString());
    }

    [Fact]
    public void StoredMessage_DoesNotUseTheReceivedBuffer()
    {
        var buffer = CreateMessage([1, 2, 3]).GetMergedPayload();
        var stored = AmqpMessage.CreateAmqpStreamMessage(new BufferListStream([buffer]), true).CreateStoredMessage();

        // the library reuses its buffers
        buffer.AsSpan().Clear();

        Assert.Equal([1, 2, 3], ReadBody(Transfer(stored.CreateCopy())));
    }

    [Fact]
    public void ModifyingTheStoredMessage_DoesNotChangeTheExistingCopies()
    {
        var stored = Transfer(CreateMessage([1])).CreateStoredMessage();
        var before = stored.CreateCopy();

        stored.IncreaseDeliveryCount();
        stored.SetMessageState(AmqpMessageConstants.DeferredState);
        stored.SetApplicationProperties(new AmqpMap { [new MapKey(new AmqpSymbol("symbol"))] = 1, [new MapKey("key")] = "new" });

        var oldMessage = Transfer(before);
        var newMessage = Transfer(stored.CreateCopy());

        Assert.Equal(0u, oldMessage.Header.DeliveryCount ?? 0);
        Assert.Equal(1u, newMessage.Header.DeliveryCount);
        Assert.False(oldMessage.MessageAnnotations.Map.TryGetValue(AmqpMessageConstants.MessageState, out int _));
        Assert.Equal((int)MessageState.Deferred, newMessage.MessageAnnotations.Map[AmqpMessageConstants.MessageState]);
        Assert.Equal("value", oldMessage.ApplicationProperties.Map["key"]);
        Assert.Equal("new", newMessage.ApplicationProperties.Map["key"]);
        Assert.Equal(1, newMessage.ApplicationProperties.Map["symbol"]);
    }
}
