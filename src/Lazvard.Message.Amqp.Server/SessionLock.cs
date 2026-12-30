namespace Lazvard.Message.Amqp.Server;

/// <summary>
/// The exclusive access of a link to a session
/// </summary>
public sealed class SessionLock
{
    private readonly CancellationTokenSource released = new();
    private readonly AsyncAutoResetEvent changed = new();

    internal MessageSession Session { get; }
    internal ITimer? Timer { get; set; }

    public string SessionId => Session.Id;
    public string LinkName { get; }
    public DateTime LockedUntil { get; internal set; }

    /// <summary>
    /// It's canceled when the lock is expired or released
    /// </summary>
    public CancellationToken Released => released.Token;

    internal SessionLock(MessageSession session, string linkName, DateTime lockedUntil)
    {
        Session = session;
        LinkName = linkName;
        LockedUntil = lockedUntil;
    }

    /// <summary>
    /// Wait until there is a new message in the session, or <see cref="Signal"/> is called
    /// </summary>
    public Task WaitAsync() => changed.WaitAsync(Released);

    public void Signal() => changed.Set();

    internal void MarkAsReleased() => released.Cancel();
}
