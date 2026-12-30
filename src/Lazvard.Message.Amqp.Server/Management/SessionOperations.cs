using Lazvard.Message.Amqp.Server.Constants;
using System.Diagnostics.CodeAnalysis;

namespace Lazvard.Message.Amqp.Server.Management;

/// <summary>
/// The operations on the sessions of an entity that requires them
/// </summary>
internal sealed class SessionOperations(ISessionMessageQueue queue)
{
    /// <summary>
    /// Read the session and the link that should hold it
    /// </summary>
    private static bool TryReadSession(
        ManagementRequest request,
        [NotNullWhen(true)] out string? sessionId,
        [NotNullWhen(true)] out string? lockHolder)
    {
        sessionId = request.Read<string>(ManagementConstants.Properties.SessionId).Value;
        lockHolder = request.SessionHolderName;

        return sessionId is not null && lockHolder is not null;
    }

    public ResponseMessageBuilder RenewLock(ManagementRequest request)
    {
        if (!TryReadSession(request, out var sessionId, out var lockHolder)) return ManagementError.MissingParameters();

        var lockedUntil = queue.TryRenewSessionLock(sessionId, lockHolder);

        return lockedUntil.IsSuccess
            ? ResponseMessageBuilder.Success().WithProperty(ManagementConstants.Properties.Expiration, lockedUntil.Value)
            : ManagementError.SessionLockLost();
    }

    public ResponseMessageBuilder GetState(ManagementRequest request)
    {
        if (!TryReadSession(request, out var sessionId, out var lockHolder)) return ManagementError.MissingParameters();

        var state = queue.TryGetSessionState(sessionId, lockHolder);
        if (!state.IsSuccess) return ManagementError.SessionLockLost();

        // the clients expect the state even if it's null
        return ResponseMessageBuilder.Success()
            .WithProperty(ManagementConstants.Properties.SessionState,
                state.Value.Data is { } data ? new ArraySegment<byte>(data) : (object?)null);
    }

    public ResponseMessageBuilder SetState(ManagementRequest request)
    {
        if (!TryReadSession(request, out var sessionId, out var lockHolder)) return ManagementError.MissingParameters();

        var state = request.Read<ArraySegment<byte>>(ManagementConstants.Properties.SessionState);
        if (!state.IsSuccess) return ManagementError.MissingParameters();

        var data = state.Value.Array is null ? null : state.Value.ToArray();

        return queue.TrySetSessionState(sessionId, lockHolder, new SessionState(data))
            ? ResponseMessageBuilder.Success()
            : ManagementError.SessionLockLost();
    }

    public ResponseMessageBuilder GetSessions(ManagementRequest request)
    {
        var lastUpdatedTime = request.Read<DateTime>(ManagementConstants.Properties.LastUpdatedTime);
        var skip = request.Read<int>(ManagementConstants.Properties.Skip);
        var top = request.Read<int>(ManagementConstants.Properties.Top);

        if (!lastUpdatedTime.IsSuccess || !skip.IsSuccess || !top.IsSuccess) return ManagementError.MissingParameters();

        // the maximum value means every session, it loses its precision in the AMQP encoding
        var isEverySession = lastUpdatedTime.Value >= DateTime.MaxValue.AddSeconds(-1);
        var sessionIds = queue.GetSessionIds(isEverySession ? null : lastUpdatedTime.Value)
            .Skip(skip.Value)
            .Take(top.Value)
            .ToArray();

        // there is no content after the last page
        return sessionIds.Length == 0
            ? ResponseMessageBuilder.Failed(AmqpResponseStatusCode.NoContent)
            : ResponseMessageBuilder.Success().WithProperty(ManagementConstants.Properties.SessionIds, sessionIds);
    }
}
