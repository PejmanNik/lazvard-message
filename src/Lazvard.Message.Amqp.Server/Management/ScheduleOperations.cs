using Lazvard.Message.Amqp.Server.Constants;
using Microsoft.Azure.Amqp.Encoding;
using System.Collections;

namespace Lazvard.Message.Amqp.Server.Management;

/// <summary>
/// The operations to schedule messages in a queue or a topic
/// </summary>
internal sealed class ScheduleOperations(IMessageTarget target)
{
    public ResponseMessageBuilder Schedule(ManagementRequest request)
    {
        var entries = request.Read<IEnumerable>(ManagementConstants.Properties.Messages).Value;
        if (entries is null || !TryReadMessages(entries, out var messages)) return ManagementError.MissingParameters();

        if (target.RequiresSession && messages.Any(x => x.Properties?.GroupId is null))
        {
            return ManagementError.NotAllowed(SessionConstants.SessionIdRequiredError);
        }

        return ResponseMessageBuilder.Success()
            .WithProperty(ManagementConstants.Properties.SequenceNumbers, messages.Select(target.Enqueue).ToArray());
    }

    /// <summary>
    /// Each entry is a map with an encoded message
    /// </summary>
    private static bool TryReadMessages(IEnumerable entries, out List<AmqpMessage> messages)
    {
        messages = [];
        foreach (var entry in entries)
        {
            if (entry is not AmqpMap map
                || !map.TryGetValue(ManagementConstants.Properties.Message, out ArraySegment<byte> payload)
                || payload.Count == 0)
            {
                return false;
            }

            messages.Add(AmqpMessageExtension.Decode(payload));
        }

        return messages.Count > 0;
    }

    public ResponseMessageBuilder Cancel(ManagementRequest request)
    {
        var sequenceNumbers = request.Read<long[]>(ManagementConstants.Properties.SequenceNumbers).Value;
        if (sequenceNumbers is null || sequenceNumbers.Length == 0) return ManagementError.MissingParameters();

        return target.TryCancelScheduled(sequenceNumbers)
            ? ResponseMessageBuilder.Success()
            : ManagementError.MessageNotFound(
                AmqpResponseStatusCode.NotFound, "can not find messages or messages are not scheduled");
    }
}
