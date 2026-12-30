using Lazvard.Message.Amqp.Server.Constants;
using Microsoft.Azure.Amqp;
using Microsoft.Azure.Amqp.Encoding;
using Microsoft.Azure.Amqp.Framing;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;

namespace Lazvard.Message.Amqp.Server.Helpers;

static class AmqpMessageExtension
{
    public static long GetSequenceNumber(this AmqpMessage message)
    {
        message.MessageAnnotations.Map.TryGetValue(
            AmqpMessageConstants.SequenceNumber,
            out object val);

        return (long?)val ?? 0;
    }

    public static string GetTraceId(this AmqpMessage message)
    {
        return $"{GetSequenceNumber(message)}-{message.GetHashCode()}";
    }

    private static Lazy<FieldInfo> GetPayloadInitializedField(AmqpMessage message) => new(() => message
        .GetType()
        .GetField("payloadInitialized", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new ArgumentException("can't find payloadInitialized"));

    private static Lazy<Dictionary<string, PropertyInfo>> GetProperties(AmqpMessage message) => new(() => message
        .GetType()
        .GetProperties(BindingFlags.Instance | BindingFlags.Public)
        .ToDictionary(x => x.Name));

    public static AmqpMessage IncreaseDeliveryCount(this AmqpMessage message)
    {
        message.Header.DeliveryCount = (message.Header.DeliveryCount ?? 0) + 1;
        return message;
    }

    public static AmqpMessage Clone(this AmqpMessage message, bool deepClone = false)
    {
        // Microsoft.Azure.Amqp v2 don't have a suitable clone method
        AmqpMessage cloned = message.Clone();
        GetPayloadInitializedField(cloned).Value.SetValue(cloned, false);
        Dictionary<string, PropertyInfo> properties = GetProperties(cloned).Value;

        if (!deepClone)
        {
            cloned.MessageAnnotations = message.MessageAnnotations;
            cloned.ApplicationProperties = message.ApplicationProperties;

            properties[nameof(AmqpMessage.Header)].SetValue(cloned, message.Header);
            properties[nameof(AmqpMessage.DeliveryAnnotations)].SetValue(cloned, message.DeliveryAnnotations);
            properties[nameof(AmqpMessage.Properties)].SetValue(cloned, message.Properties);
            properties[nameof(AmqpMessage.Footer)].SetValue(cloned, message.Footer);
        }
        else
        {
            if (message.Header != null)
            {
                properties[nameof(AmqpMessage.Header)].SetValue(cloned, new Header());
                cloned.Header.Durable = message.Header.Durable;
                cloned.Header.Priority = message.Header.Priority;
                cloned.Header.Ttl = message.Header.Ttl;
                cloned.Header.FirstAcquirer = message.Header.FirstAcquirer;
                cloned.Header.DeliveryCount = message.Header.DeliveryCount;
            }
            else
            {
                properties[nameof(AmqpMessage.Header)].SetValue(cloned, new Header());
            }

            if (message.DeliveryAnnotations != null)
            {
                properties[nameof(AmqpMessage.DeliveryAnnotations)].SetValue(cloned, new DeliveryAnnotations());
                cloned.DeliveryAnnotations.Map.Merge(message.DeliveryAnnotations.Map);
            }
            else
            {
                properties[nameof(AmqpMessage.DeliveryAnnotations)].SetValue(cloned, new DeliveryAnnotations());
            }

            if (message.MessageAnnotations != null)
            {
                properties[nameof(AmqpMessage.MessageAnnotations)].SetValue(cloned, new MessageAnnotations());
                cloned.MessageAnnotations.Map.Merge(message.MessageAnnotations.Map);
            }
            else
            {
                properties[nameof(AmqpMessage.MessageAnnotations)].SetValue(cloned, new MessageAnnotations());
            }

            if (message.ApplicationProperties != null)
            {
                properties[nameof(AmqpMessage.ApplicationProperties)].SetValue(cloned, new ApplicationProperties());
                cloned.ApplicationProperties.Map.Merge(message.ApplicationProperties.Map);
            }

            if (message.Properties != null)
            {
                properties[nameof(AmqpMessage.Properties)].SetValue(cloned, new Properties());

                cloned.Properties.MessageId = message.Properties.MessageId;
                cloned.Properties.UserId = message.Properties.UserId;
                cloned.Properties.To = message.Properties.To;
                cloned.Properties.Subject = message.Properties.Subject;
                cloned.Properties.ReplyTo = message.Properties.ReplyTo;
                cloned.Properties.CorrelationId = message.Properties.CorrelationId;
                cloned.Properties.ContentType = message.Properties.ContentType;
                cloned.Properties.ContentEncoding = message.Properties.ContentEncoding;
                cloned.Properties.AbsoluteExpiryTime = message.Properties.AbsoluteExpiryTime;
                cloned.Properties.CreationTime = message.Properties.CreationTime;
                cloned.Properties.GroupId = message.Properties.GroupId;
                cloned.Properties.GroupSequence = message.Properties.GroupSequence;
                cloned.Properties.ReplyToGroupId = message.Properties.ReplyToGroupId;
            }
            else
            {
                properties[nameof(AmqpMessage.Properties)].SetValue(cloned, new Properties());
            }

            if (message.Footer != null)
            {
                properties[nameof(AmqpMessage.Footer)].SetValue(cloned, new Footer());
                cloned.Footer.Map.Merge(message.Footer.Map);
            }
        }


        return cloned;
    }

    public static void SetApplicationProperties(this AmqpMessage message, IEnumerable<KeyValuePair<string, object>>? properties)
    {
        foreach (var property in properties ?? [])
        {
            // it's null for a received message without any application properties
            message.ApplicationProperties ??= new ApplicationProperties();
            message.ApplicationProperties.Map[property.Key] = property.Value;
        }
    }

    public static IEnumerable<KeyValuePair<string, object>> ToProperties(this AmqpMap? map)
    {
        // AmqpMap doesn't implement the generic IEnumerable
        foreach (var item in map ?? [])
        {
            yield return new(item.Key.ToString() ?? "", item.Value);
        }
    }

    /// <summary>
    /// A batched message carries one encoded AMQP message in each of its data sections
    /// </summary>
    public static IReadOnlyList<AmqpMessage> Unbatch(this AmqpMessage message)
    {
        if (message.MessageFormat != AmqpConstants.AmqpBatchedMessageFormat)
        {
            return [message];
        }

        return message.DataBody
            .Select(data => ToByteArray(data.Value))
            .Select(bytes => AmqpMessage.CreateAmqpStreamMessage(
                new BufferListStream([new ArraySegment<byte>(bytes)]), true))
            .ToArray();
    }

    private static byte[] ToByteArray(object value) => value switch
    {
        ArraySegment<byte> segment => segment.ToArray(),
        byte[] bytes => bytes.ToArray(),
        _ => throw new ArgumentException($"unexpected data section type '{value?.GetType()}'")
    };

    public static ArraySegment<byte> GetMergedPayload(this AmqpMessage message)
    {
        byte[] data = message.GetPayload().SelectMany(x => x).ToArray();
        return new ArraySegment<byte>(data);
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
