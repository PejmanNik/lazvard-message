namespace Lazvard.Message.Amqp.Server;

/// <summary>
/// A queue that delivers the messages of each session in order, to the only link that holds the lock of the session.
/// The link names should be unique among all of the connections, a link can only hold or wait for one session
/// </summary>
public interface ISessionMessageQueue : IMessageQueue
{
    /// <summary>
    /// Lock the session, even if it doesn't have any messages yet
    /// </summary>
    Result<SessionLock> TryAcceptSession(string sessionId, string linkName);

    /// <summary>
    /// Wait for a session that is not locked and has an available message
    /// </summary>
    Task<Result<SessionLock>> AcceptNextSessionAsync(string linkName, TimeSpan timeout, CancellationToken cancellationToken = default);

    /// <summary>
    /// Release the session and its messages, it doesn't count as a delivery for the messages that are not settled
    /// </summary>
    void ReleaseSession(SessionLock sessionLock);

    /// <summary>
    /// Get the available message of the session with the lowest sequence number, it stays available until it's locked
    /// </summary>
    Result<AmqpMessage> TryGetNext(SessionLock sessionLock);

    bool IsSessionLocked(string linkName);

    Result<DateTime> TryRenewSessionLock(string sessionId, string linkName);

    Result<SessionState> TryGetSessionState(string sessionId, string linkName);

    bool TrySetSessionState(string sessionId, string linkName, SessionState state);

    /// <param name="stateUpdatedAfter">
    /// Only return the sessions that their state is updated after this time,
    /// otherwise return all of the sessions with a state or an active message
    /// </param>
    IReadOnlyList<string> GetSessionIds(DateTime? stateUpdatedAfter = null);
}
