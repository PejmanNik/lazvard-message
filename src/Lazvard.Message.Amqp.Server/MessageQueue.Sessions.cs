using Lazvard.Message.Amqp.Server.Constants;

namespace Lazvard.Message.Amqp.Server;

/// <summary>
/// A queue that delivers the messages of each session in order, to the only link that holds the lock of the session.
/// The link names should be unique among all of the connections, a link can only hold or wait for one session
/// </summary>
public interface ISessionMessageQueue : IMessageQueue
{
    /// <summary>
    /// The session operations are only valid when it's true
    /// </summary>
    bool RequiresSession { get; }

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

public sealed partial class MessageQueue
{
    private sealed record SessionWaiter(string LinkName, TaskCompletionSource<SessionLock> Source);

    private static readonly TimeSpan maxTimerDelay = TimeSpan.FromDays(1);

    private const string linkInUseError = "Another link with the same name already holds or waits for a session.";

    // all of them are guarded by syncLock
    private readonly Dictionary<string, MessageSession> sessions = [];
    private readonly Dictionary<string, SessionLock> sessionLocks = [];
    private readonly LinkedList<SessionWaiter> sessionWaiters = [];

    public bool RequiresSession { get; }

    private long DeadletterWithoutSession(AmqpMessage message)
    {
        if (deadletterQueue is null)
        {
            throw new InvalidOperationException($"The message doesn't have a session id, but it's required by '{name}'.");
        }

        message.SetApplicationProperties(DeadLetterProperties.AddTo(
            null,
            DeadLetterProperties.SessionIdIsNull,
            "Session enabled entity doesn't allow a message whose session identifier is null."));

        return deadletterQueue.Enqueue(message);
    }

    private MessageSession GetOrAddSession(string sessionId)
    {
        if (!sessions.TryGetValue(sessionId, out var session))
        {
            session = new MessageSession(sessionId);
            sessions.Add(sessionId, session);
        }

        return session;
    }

    private void RemoveIfUnused(MessageSession session)
    {
        if (session.IsUnused) sessions.Remove(session.Id);
    }

    private void AddToSession(BrokerMessage item)
    {
        item.Session = GetOrAddSession(item.Message.Properties.GroupId);
        item.Session.MessageCount++;
    }

    private void RemoveFromSession(BrokerMessage item)
    {
        var session = item.Session!;
        session.MessageCount--;
        RemoveIfUnused(session);
    }

    private void MakeAvailableInSession(BrokerMessage item, MessageSession session)
    {
        session.AddAvailable(item);

        if (session.Lock is not null) session.Lock.Signal();
        else OfferToWaiters(session);
    }

    /// <summary>
    /// The session that is held by the link, an expired lock is ignored even if it's not released yet
    /// </summary>
    private MessageSession? GetSession(string linkName)
    {
        return sessionLocks.TryGetValue(linkName, out var sessionLock) && sessionLock.LockedUntil > UtcNow
            ? sessionLock.Session
            : null;
    }

    private MessageSession? GetSession(string sessionId, string linkName)
    {
        return GetSession(linkName) is { } session && session.Id == sessionId ? session : null;
    }

    private bool CanLock(BrokerMessage item, string linkName)
    {
        return item.Session is null || item.Session == GetSession(linkName);
    }

    private SessionLock LockSession(MessageSession session, string linkName)
    {
        var sessionLock = new SessionLock(session, linkName, UtcNow + lockDuration);
        session.Lock = sessionLock;
        sessionLocks[linkName] = sessionLock;
        sessionLock.Timer = timeProvider.CreateTimer(
            _ => OnSessionLockTimer(sessionLock), null, GetTimerDelay(sessionLock.LockedUntil), Timeout.InfiniteTimeSpan);

        Log.SessionLocked(logger, session.Id, sessionLock.LockedUntil, linkName, name);

        return sessionLock;
    }

    private TimeSpan GetTimerDelay(DateTime dueTime)
    {
        var delay = Math.Ceiling((dueTime - UtcNow).TotalMilliseconds);
        return TimeSpan.FromMilliseconds(Math.Clamp(delay, 1, maxTimerDelay.TotalMilliseconds));
    }

    private void OnSessionLockTimer(SessionLock sessionLock)
    {
        try
        {
            lock (syncLock)
            {
                if (sessionLock.Session.Lock != sessionLock) return;

                // it's renewed in the meantime
                if (sessionLock.LockedUntil > UtcNow)
                {
                    sessionLock.Timer?.Change(GetTimerDelay(sessionLock.LockedUntil), Timeout.InfiniteTimeSpan);
                    return;
                }

                Log.SessionLockExpired(logger, sessionLock.SessionId, sessionLock.LinkName, name);
                ReleaseSession(sessionLock, true);
            }

            sessionLock.MarkAsReleased();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "can not release the expired session {SessionId} in subscription {Subscription}",
                sessionLock.SessionId, name);
        }
    }

    public void ReleaseSession(SessionLock sessionLock)
    {
        lock (syncLock)
        {
            if (sessionLock.Session.Lock != sessionLock) return;

            ReleaseSession(sessionLock, false);
        }

        // the callbacks should not run while holding the lock
        sessionLock.MarkAsReleased();
    }

    private void ReleaseSession(SessionLock sessionLock, bool isDeliveryCounted)
    {
        var session = sessionLock.Session;
        sessionLock.Timer?.Dispose();

        // release all of the messages before the session, otherwise the next holder can receive them out of order
        var lockedItems = session.LockedItems.Values.ToArray();
        session.LockedItems.Clear();
        foreach (var item in lockedItems)
        {
            ReleaseMessage(item, isDeliveryCounted);
        }

        session.Lock = null;
        if (sessionLocks.GetValueOrDefault(sessionLock.LinkName) == sessionLock)
        {
            sessionLocks.Remove(sessionLock.LinkName);
        }

        RemoveIfUnused(session);
        if (session.PeekAvailable() is not null) OfferToWaiters(session);
    }

    private void OfferToWaiters(MessageSession session)
    {
        if (sessionWaiters.First is not { } waiter) return;

        sessionWaiters.Remove(waiter);
        waiter.Value.Source.SetResult(LockSession(session, waiter.Value.LinkName));
    }

    private bool IsLinkInUse(string linkName)
    {
        return sessionLocks.ContainsKey(linkName) || sessionWaiters.Any(x => x.LinkName == linkName);
    }

    public Result<SessionLock> TryAcceptSession(string sessionId, string linkName)
    {
        lock (syncLock)
        {
            if (IsLinkInUse(linkName)) return Result.Fail(linkInUseError);

            var session = GetOrAddSession(sessionId);
            return session.Lock is null ? LockSession(session, linkName) : Result.Fail();
        }
    }

    public async Task<Result<SessionLock>> AcceptNextSessionAsync(
        string linkName, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        LinkedListNode<SessionWaiter> waiter;

        lock (syncLock)
        {
            if (IsLinkInUse(linkName)) return Result.Fail(linkInUseError);
            if (FindNextSession() is { } session) return LockSession(session, linkName);

            waiter = sessionWaiters.AddLast(new SessionWaiter(
                linkName, new TaskCompletionSource<SessionLock>(TaskCreationOptions.RunContinuationsAsynchronously)));
        }

        try
        {
            var maxTimeout = timeout < maxTimerDelay ? timeout : maxTimerDelay;
            return await waiter.Value.Source.Task.WaitAsync(maxTimeout, timeProvider, cancellationToken);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            lock (syncLock)
            {
                if (waiter.List is not null)
                {
                    sessionWaiters.Remove(waiter);
                    return Result.Fail();
                }
            }

            // it got a session in the meantime
            return await waiter.Value.Source.Task;
        }
    }

    /// <summary>
    /// Find the session with the oldest message
    /// </summary>
    private MessageSession? FindNextSession()
    {
        MessageSession? next = null;
        var nextSequenceNumber = long.MaxValue;

        foreach (var session in sessions.Values)
        {
            if (session.Lock is null
                && session.PeekAvailable() is { } item
                && item.SequenceNumber < nextSequenceNumber)
            {
                next = session;
                nextSequenceNumber = item.SequenceNumber;
            }
        }

        return next;
    }

    public Result<AmqpMessage> TryGetNext(SessionLock sessionLock)
    {
        lock (syncLock)
        {
            return sessionLock.Session.Lock == sessionLock
                && sessionLock.LockedUntil > UtcNow
                && sessionLock.Session.PeekAvailable() is { } item
                    ? item.Message
                    : Result.Fail();
        }
    }

    public bool IsSessionLocked(string linkName)
    {
        lock (syncLock)
        {
            return GetSession(linkName) is not null;
        }
    }

    public Result<DateTime> TryRenewSessionLock(string sessionId, string linkName)
    {
        lock (syncLock)
        {
            if (GetSession(sessionId, linkName)?.Lock is not { } sessionLock) return Result.Fail();

            // the timer checks it again when it's due
            sessionLock.LockedUntil = UtcNow + lockDuration;
            return sessionLock.LockedUntil;
        }
    }

    public Result<SessionState> TryGetSessionState(string sessionId, string linkName)
    {
        lock (syncLock)
        {
            return GetSession(sessionId, linkName) is { } session ? session.State : Result.Fail();
        }
    }

    public bool TrySetSessionState(string sessionId, string linkName, SessionState state)
    {
        lock (syncLock)
        {
            if (GetSession(sessionId, linkName) is not { } session) return false;

            session.SetState(state, UtcNow);
            return true;
        }
    }

    public IReadOnlyList<string> GetSessionIds(DateTime? stateUpdatedAfter = null)
    {
        lock (syncLock)
        {
            var sessionIds = sessions.Values
                .Where(x => stateUpdatedAfter is null ? x.State.Data is not null : x.StateUpdatedTime > stateUpdatedAfter)
                .Select(x => x.Id)
                .ToHashSet();

            for (var item = stateUpdatedAfter is null ? firstItem : null; item is not null; item = item.Next)
            {
                if (!item.IsDeferred && !item.IsScheduled) sessionIds.Add(item.Session!.Id);
            }

            // the clients read them page by page
            return sessionIds.Order(StringComparer.Ordinal).ToArray();
        }
    }
}
