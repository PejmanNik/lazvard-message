using Lazvard.Message.Amqp.Server.Constants;
using Microsoft.Azure.Amqp.Encoding;

namespace Lazvard.Message.Amqp.Server.Management;

/// <summary>
/// The operations on the messages of a queue or a subscription
/// </summary>
/// <param name="sessionQueue">The same queue, or null if it doesn't require sessions</param>
internal sealed class MessageOperations(IMessageQueue queue, ISessionMessageQueue? sessionQueue)
{
    // the messages of a session don't have their own lock, the holder of the session holds them
    private string? GetLockHolder(ManagementRequest request) =>
        sessionQueue is null ? request.LinkName : request.SessionHolderName;

    private ResponseMessageBuilder LockLost() =>
        sessionQueue is null ? ManagementError.MessageLockLost() : ManagementError.SessionLockLost();

    public ResponseMessageBuilder RenewLocks(ManagementRequest request)
    {
        var lockTokens = request.Read<Guid[]>(ManagementConstants.Properties.LockTokens);

        if (GetLockHolder(request) is not { } lockHolder || !lockTokens.IsSuccess || lockTokens.Value.Length == 0)
        {
            return ManagementError.MissingParameters();
        }

        var lockedUntil = queue.TryRenewLocks(lockTokens.Value, lockHolder);
        if (!lockedUntil.IsSuccess) return LockLost();

        // one expiration for each lock
        return ResponseMessageBuilder.Success()
            .WithProperty(ManagementConstants.Properties.Expirations,
                Enumerable.Repeat(lockedUntil.Value, lockTokens.Value.Length).ToArray());
    }

    public ResponseMessageBuilder UpdateDisposition(ManagementRequest request)
    {
        var lockTokens = request.Read<Guid[]>(ManagementConstants.Properties.LockTokens);
        var status = request.Read<string>(ManagementConstants.Properties.DispositionStatus);

        if (GetLockHolder(request) is not { } lockHolder || !lockTokens.IsSuccess || !status.IsSuccess)
        {
            return ManagementError.MissingParameters();
        }

        var properties = DeadLetterProperties.AddTo(
            request.Read<AmqpMap>(ManagementConstants.Properties.PropertiesToModify).Value,
            request.Read<string>(ManagementConstants.Properties.DeadLetterReason).Value,
            request.Read<string>(ManagementConstants.Properties.DeadLetterDescription).Value);

        // don't settle any of the messages if one of the locks is lost
        var isSettled = true;
        foreach (var lockToken in lockTokens.Value)
        {
            isSettled &= queue.IsLocked(lockToken, lockHolder);
        }

        foreach (var lockToken in isSettled ? lockTokens.Value : [])
        {
            isSettled &= TrySettle(status.Value, lockToken, lockHolder, properties);
        }

        return isSettled ? ResponseMessageBuilder.Success() : LockLost();
    }

    private bool TrySettle(string status, Guid lockToken, string lockHolder, AmqpMap? properties) => status switch
    {
        ManagementConstants.DispositionStatus.Completed => queue.TryRemove(lockToken, lockHolder),
        ManagementConstants.DispositionStatus.Suspended => queue.TryDeadletter(lockToken, lockHolder, properties),
        ManagementConstants.DispositionStatus.Abandoned => queue.TryRelease(lockToken, lockHolder, properties),
        ManagementConstants.DispositionStatus.Defered => queue.TryDefer(lockToken, lockHolder, properties),
        _ => throw new ArgumentException($"The disposition status `{status}` is invalid.")
    };

    public ResponseMessageBuilder ReceiveBySequenceNumber(ManagementRequest request)
    {
        var sequenceNumbers = request.Read<long[]>(ManagementConstants.Properties.SequenceNumbers);
        var settleMode = request.Read<uint>(ManagementConstants.Properties.ReceiverSettleMode);
        var lockHolder = GetLockHolder(request);

        var isReceiveAndDelete = (SettleMode)settleMode.Value == SettleMode.SettleOnSend;
        if (!sequenceNumbers.IsSuccess || !settleMode.IsSuccess || (lockHolder is null && !isReceiveAndDelete))
        {
            return ManagementError.MissingParameters();
        }

        // the deferred messages of a session are only available to the receiver that holds it
        if (sessionQueue is not null && !sessionQueue.IsSessionLocked(lockHolder ?? "")) return LockLost();

        var messages = isReceiveAndDelete
            ? queue.TryRemoveDeferred(sequenceNumbers.Value, lockHolder ?? "")
            : queue.TryLockDeferred(sequenceNumbers.Value, lockHolder!);

        return messages.IsSuccess
            ? ResponseMessageBuilder.Success().WithMessages(messages.Value)
            : ManagementError.MessageNotFound(
                AmqpResponseStatusCode.BadRequest, "can not find messages or messages are not deferred");
    }

    public ResponseMessageBuilder Peek(ManagementRequest request)
    {
        var fromSequenceNumber = request.Read<long>(ManagementConstants.Properties.FromSequenceNumber);
        var messageCount = request.Read<int>(ManagementConstants.Properties.MessageCount);

        if (!fromSequenceNumber.IsSuccess || !messageCount.IsSuccess) return ManagementError.MissingParameters();

        // it's only set by the session receivers
        var sessionId = request.Read<string>(ManagementConstants.Properties.SessionId).Value;

        return ResponseMessageBuilder.Success()
            .WithMessages(queue.Peek(messageCount.Value, fromSequenceNumber.Value, sessionId));
    }
}
