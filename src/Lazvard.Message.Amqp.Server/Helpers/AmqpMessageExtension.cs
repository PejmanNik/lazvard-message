using Lazvard.Message.Amqp.Server.Constants;
using Microsoft.Azure.Amqp.Encoding;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Lazvard.Message.Amqp.Server.Helpers;

/// <summary>
/// The sections of a stored message are shared with its copies, and a copy can be encoded at any time after
/// it is created. So a stored section should never be modified, it should be replaced with a modified copy.
/// </summary>
static class AmqpMessageExtension
{
    private const int lockTokenSize = 16;
    // the queue adds the enqueued time, the state, the sequence number and the enqueue sequence number
    private const int queueAnnotationCount = 4;
    private static readonly BufferListStream emptyStream = new([]);
    private static readonly Type streamMessageType = AmqpMessage.CreateReceivedMessage().GetType();

    // Microsoft.Azure.Amqp v2 can't create a message with modified sections, or read the encoded body
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_Header")]
    private static extern void SetHeader(AmqpMessage message, Header? value);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_DeliveryAnnotations")]
    private static extern void SetDeliveryAnnotations(AmqpMessage message, DeliveryAnnotations? value);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_Properties")]
    private static extern void SetProperties(AmqpMessage message, Properties? value);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_Footer")]
    private static extern void SetFooter(AmqpMessage message, Footer? value);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "GetBodySectionStream")]
    private static extern Stream? GetBodySectionStream(AmqpMessage message);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "value")]
    private static extern ref Dictionary<MapKey, object> GetEntries(AmqpMap map);

    public static long GetSequenceNumber(this AmqpMessage message)
    {
        return message.MessageAnnotations.Map.TryGetValue(AmqpMessageConstants.SequenceNumber, out object value)
            && value is long sequenceNumber ? sequenceNumber : 0;
    }

    public static DateTime? GetScheduledEnqueueTime(this AmqpMessage message)
    {
        return message.MessageAnnotations?.Map.TryGetValue(AmqpMessageConstants.ScheduledEnqueueTime, out object value) == true
            && value is DateTime time ? time : null;
    }

    /// <summary>
    /// The delivery tag of a locked message is its lock token
    /// </summary>
    public static bool TryGetLockToken(this Delivery delivery, out Guid lockToken)
    {
        // it's false for a missing tag too
        var hasLockToken = delivery.DeliveryTag.Count == lockTokenSize;
        lockToken = hasLockToken ? new Guid(delivery.DeliveryTag.AsSpan()) : default;

        return hasLockToken;
    }

    /// <summary>
    /// Create an independent message with its own header, properties, message annotations and body.
    /// The other sections are shared with the source, and the body can only be read from a readable copy
    /// </summary>
    public static AmqpMessage CreateStoredMessage(this AmqpMessage message)
    {
        var body = EncodeBody(message);

        // the library decodes the whole message to encode it again, unless the body is in a separate stream
        var stored = AmqpMessage.CreateAmqpStreamMessage(emptyStream,
            new BufferListStream(body.Length == 0 ? [] : [new ArraySegment<byte>(body)]), false);

        var annotations = new MessageAnnotations();
        CopyTo(message.MessageAnnotations?.Map, annotations.Map, queueAnnotationCount);

        SetHeader(stored, Copy(message.Header));
        SetDeliveryAnnotations(stored, message.DeliveryAnnotations);
        stored.MessageAnnotations = annotations;
        SetProperties(stored, Copy(message.Properties));
        stored.ApplicationProperties = message.ApplicationProperties;
        SetFooter(stored, message.Footer);

        return stored;
    }

    /// <summary>
    /// Copy the encoded body, as the received buffers are bigger than the message and they go back to the pool
    /// </summary>
    private static byte[] EncodeBody(AmqpMessage message)
    {
        // only the stream messages give access to the encoded body
        if (message.GetType() != streamMessageType) message = message.Clone();

        // the encoded body of the library has only the last section
        if (message.DataBody is ICollection<Data> { Count: > 1 } data)
        {
            return Merge(data.SelectMany(x => AmqpMessage.Create(x).GetPayload()).ToArray());
        }

        if (message.SequenceBody is ICollection<AmqpSequence> { Count: > 1 } sequences)
        {
            return Merge(sequences.SelectMany(x => AmqpMessage.Create([x]).GetPayload()).ToArray());
        }

        using var bodyStream = GetBodySectionStream(message);
        var body = bodyStream is null ? [] : new byte[bodyStream.Length];
        bodyStream?.ReadExactly(body);

        return body;
    }

    /// <summary>
    /// Create a copy of a stored message that can be sent, it shares everything with the stored message.
    /// It's not possible to read the body of the copy
    /// </summary>
    public static AmqpMessage CreateCopy(this AmqpMessage stored)
    {
        var copy = AmqpMessage.CreateAmqpStreamMessage(emptyStream, GetBodySectionStream(stored), false);
        return ShareSections(stored, copy, stored.DeliveryAnnotations, stored.MessageAnnotations);
    }

    /// <summary>
    /// Create a copy of a stored message to read its body
    /// </summary>
    public static AmqpMessage CreateReadableCopy(this AmqpMessage stored)
    {
        var copy = AmqpMessage.CreateAmqpStreamMessage((BufferListStream)GetBodySectionStream(stored)!, false);
        return ShareSections(stored, copy, stored.DeliveryAnnotations, stored.MessageAnnotations);
    }

    /// <inheritdoc cref="CreateCopy(AmqpMessage)"/>
    public static AmqpMessage CreateLockedCopy(this AmqpMessage stored, Guid lockToken, DateTime lockedUntil)
    {
        var deliveryAnnotations = new DeliveryAnnotations();
        CopyTo(stored.DeliveryAnnotations?.Map, deliveryAnnotations.Map, 1);
        deliveryAnnotations.Map[AmqpMessageConstants.LockToken] = lockToken;

        var messageAnnotations = new MessageAnnotations();
        CopyTo(stored.MessageAnnotations.Map, messageAnnotations.Map, 1);
        messageAnnotations.Map[AmqpMessageConstants.LockedUntil] = lockedUntil;

        var copy = AmqpMessage.CreateAmqpStreamMessage(emptyStream, GetBodySectionStream(stored), false);
        copy.DeliveryTag = new ArraySegment<byte>(lockToken.ToByteArray());

        return ShareSections(stored, copy, deliveryAnnotations, messageAnnotations);
    }

    private static AmqpMessage ShareSections(
        AmqpMessage stored, AmqpMessage copy, DeliveryAnnotations? deliveryAnnotations, MessageAnnotations messageAnnotations)
    {
        SetHeader(copy, stored.Header);
        SetDeliveryAnnotations(copy, deliveryAnnotations);
        copy.MessageAnnotations = messageAnnotations;
        SetProperties(copy, stored.Properties);
        copy.ApplicationProperties = stored.ApplicationProperties;
        SetFooter(copy, stored.Footer);

        return copy;
    }

    private static Header Copy(Header? header) => new()
    {
        Durable = header?.Durable,
        Priority = header?.Priority,
        Ttl = header?.Ttl,
        FirstAcquirer = header?.FirstAcquirer,
        DeliveryCount = header?.DeliveryCount,
    };

    private static Properties Copy(Properties? properties) => new()
    {
        MessageId = properties?.MessageId,
        UserId = properties?.UserId ?? default,
        To = properties?.To,
        Subject = properties?.Subject,
        ReplyTo = properties?.ReplyTo,
        CorrelationId = properties?.CorrelationId,
        ContentType = properties?.ContentType ?? default,
        ContentEncoding = properties?.ContentEncoding ?? default,
        AbsoluteExpiryTime = properties?.AbsoluteExpiryTime,
        CreationTime = properties?.CreationTime,
        GroupId = properties?.GroupId,
        GroupSequence = properties?.GroupSequence,
        ReplyToGroupId = properties?.ReplyToGroupId,
    };

    /// <param name="additionalCount">The number of the items that will be added later, growing the map allocates</param>
    private static void CopyTo(AmqpMap? source, AmqpMap target, int additionalCount = 0)
    {
        GetEntries(target).EnsureCapacity((source?.Count ?? 0) + additionalCount);
        if (source is null) return;

        foreach (var item in source)
        {
            target[item.Key] = item.Value;
        }
    }

    public static void IncreaseDeliveryCount(this AmqpMessage stored)
    {
        var header = Copy(stored.Header);
        header.DeliveryCount = (header.DeliveryCount ?? 0) + 1;
        SetHeader(stored, header);
    }

    public static void SetMessageState(this AmqpMessage stored, object state)
    {
        var annotations = new MessageAnnotations();
        CopyTo(stored.MessageAnnotations.Map, annotations.Map);
        annotations.Map[AmqpMessageConstants.MessageState] = state;
        stored.MessageAnnotations = annotations;
    }

    public static void SetApplicationProperties(this AmqpMessage stored, AmqpMap? properties)
    {
        if (properties is null || properties.Count == 0) return;

        var applicationProperties = new ApplicationProperties();
        CopyTo(stored.ApplicationProperties?.Map, applicationProperties.Map, properties.Count);
        foreach (var item in properties)
        {
            // the keys can be symbol, but only string is valid for the application properties
            applicationProperties.Map[item.Key.Key as string ?? item.Key.ToString()] = item.Value;
        }

        stored.ApplicationProperties = applicationProperties;
    }

    /// <summary>
    /// A batched message carries one encoded AMQP message in each of its data sections
    /// </summary>
    public static AmqpMessage[] Unbatch(this AmqpMessage message)
    {
        return message.DataBody
            .Select(data => Decode(data.Value))
            .ToArray();
    }

    /// <summary>
    /// Read an AMQP message that is encoded in a binary value of another message
    /// </summary>
    public static AmqpMessage Decode(object value)
    {
        return AmqpMessage.CreateAmqpStreamMessage(new BufferListStream([ToSegment(value)]), false);
    }

    private static ArraySegment<byte> ToSegment(object value) => value switch
    {
        ArraySegment<byte> segment => segment,
        byte[] bytes => new ArraySegment<byte>(bytes),
        _ => throw new ArgumentException($"unexpected data section type '{value?.GetType()}'")
    };

    public static ArraySegment<byte> GetMergedPayload(this AmqpMessage message) => Merge(message.GetPayload());

    private static byte[] Merge(ArraySegment<byte>[] segments)
    {
        var length = 0;
        foreach (var segment in segments) length += segment.Count;

        var payload = new byte[length];
        var offset = 0;
        foreach (var segment in segments)
        {
            segment.AsSpan().CopyTo(payload.AsSpan(offset));
            offset += segment.Count;
        }

        return payload;
    }

    public static Result<T> ReadAsMap<T>(this AmqpMessage message, MapKey key)
    {
        if (message.ValueBody.Value is not AmqpMap map)
        {
            return Result.Fail();
        }

        if (!map.TryGetValue(key, out T value))
        {
            return Result.Fail();
        }

        return value;
    }

    public static bool GetAppProperties(this AmqpMessage message, string key, [NotNullWhen(true)] out string? value)
    {
        value = null;
        return message.ApplicationProperties?.Map.TryGetValue(key, out value) == true;
    }
}
