using Lazvard.Message.Amqp.Server.Constants;

namespace Lazvard.Message.Amqp.Server;

/// <summary>
/// Delivers the messages of each session in order, to the only link that holds the lock of the session.
/// </summary>
public sealed class SessionMessageQueue : MessageQueue, ISessionMessageQueue
{
    private sealed record SessionWaiter(string LinkName, TaskCompletionSource<SessionLock> Source);

    private const string linkInUseError = "Another link with the same name already holds or waits for a session.";

    // all of them are guarded by syncLock
    private readonly Dictionary<string, MessageSession> sessions = [];
    private readonly Dictionary<string, SessionLock> sessionLocks = [];
    private readonly LinkedList<SessionWaiter> sessionWaiters = [];

    /// <inheritdoc/>
    public SessionMessageQueue(
        string name,
        MessageEntityConfig config,
        CancellationToken stopToken,
        IMessageQueue? deadletterQueue,
        ILoggerFactory loggerFactory,
        TimeProvider? timeProvider = null)
        : base(name, config, stopToken, deadletterQueue, loggerFactory, timeProvider)
    {
    }

    public override bool RequiresSession => true;

    private protected override long AddActive(AmqpMessage storedMessage, DateTime expiresAt)
    {
        return storedMessage.Properties.GroupId is null
            ? DeadletterWithoutSession(storedMessage)
            : base.AddActive(storedMessage, expiresAt);
    }

    private long DeadletterWithoutSession(AmqpMessage message)
    {
        if (deadletterQueue is null)
        {
            throw new InvalidOperationException($"The message doesn't have a session id, but it's required by '{name}'.");
        }

        return EnqueueToDeadletter(message, deadletterQueue, DeadLetterProperties.SessionIdIsNull,
            "Session enabled entity doesn't allow a message whose session identifier is null.");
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

    private protected override void OnAdded(BrokerMessage item) => GetOrAddSession(item.Message.Properties.GroupId).Add(item);

    private protected override void OnRemoved(BrokerMessage item)
    {
        // a scheduled message doesn't belong to its session yet
        if (item.Session is not { } session) return;

        session.Remove(item);
        RemoveIfUnused(session);
    }

    private protected override void MakeAvailable(BrokerMessage item)
    {
        var session = GetSession(item);
        if (!session.TryMakeAvailable(item)) return;

        if (session.Lock is not null) session.Lock.Signal();
        else OfferToWaiters(session);
    }

    private static MessageSession GetSession(BrokerMessage item)
    {
        return item.Session
            ?? throw new InvalidOperationException($"The message {item.SequenceNumber} doesn't belong to a session.");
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

    private protected override bool CanLock(BrokerMessage item, string linkName) =>
        GetSession(item) == GetSession(linkName);

    // the messages are locked as long as the session is
    private protected override DateTime GetLockExpiry(BrokerMessage item) =>
        GetSession(item).Lock?.LockedUntil ?? NewLockExpiry;

    private protected override void OnLocked(BrokerMessage item) => GetSession(item).AddLocked(item);

    public override bool IsLocked(Guid lockToken, string linkName)
    {
        lock (syncLock)
        {
            return GetSession(linkName)?.IsLocked(lockToken) == true;
        }
    }

    private protected override Result<BrokerMessage> TryRemoveLock(Guid lockToken, string linkName) =>
        GetSession(linkName)?.TryRemoveLocked(lockToken) ?? Result.Fail();

    // the lock of the session should be renewed instead
    public override Result<DateTime> TryRenewLocks(ReadOnlySpan<Guid> lockTokens, string linkName) => Result.Fail();

    private SessionLock LockSession(MessageSession session, string linkName)
    {
        var sessionLock = new SessionLock(session, linkName, NewLockExpiry);
        session.Lock = sessionLock;
        sessionLocks[linkName] = sessionLock;
        sessionLock.Timer = timeProvider.CreateTimer(
            _ => OnSessionLockTimer(sessionLock), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        sessionLock.Timer.FireAt(sessionLock.LockedUntil, timeProvider);

        Log.SessionLocked(logger, session.Id, sessionLock.LockedUntil, linkName, name);

        return sessionLock;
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
                    sessionLock.Timer?.FireAt(sessionLock.LockedUntil, timeProvider);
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
        foreach (var item in session.RemoveAllLocked())
        {
            ReleaseMessage(item, isDeliveryCounted);
        }

        session.Lock = null;
        if (sessionLocks.GetValueOrDefault(sessionLock.LinkName) == sessionLock)
        {
            sessionLocks.Remove(sessionLock.LinkName);
        }

        RemoveIfUnused(session);
        if (session.NextAvailable is not null) OfferToWaiters(session);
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
            var maxTimeout = timeout < TimeProviderExtension.MaxTimerDelay ? timeout : TimeProviderExtension.MaxTimerDelay;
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
                && session.NextAvailable is { } item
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
                && sessionLock.Session.NextAvailable is { } item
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
            sessionLock.LockedUntil = NewLockExpiry;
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

            if (stateUpdatedAfter is null)
            {
                foreach (var item in messages.GetFrom(0))
                {
                    if (!item.IsDeferred && !item.IsScheduled) sessionIds.Add(item.Session!.Id);
                }
            }

            // the clients read them page by page
            return sessionIds.Order(StringComparer.Ordinal).ToArray();
        }
    }
}
