namespace Lazvard.Message.Amqp.Server.Helpers;

internal static class TimeProviderExtension
{
    /// <summary>
    /// The timers don't support longer delays than 49 days, so they should check the due time again when they fire
    /// </summary>
    public static readonly TimeSpan MaxTimerDelay = TimeSpan.FromDays(1);

    public static DateTime GetUtcDateTime(this TimeProvider timeProvider) => timeProvider.GetUtcNow().UtcDateTime;

    /// <summary>
    /// Fire the timer once at the due time, or earlier if it's too far
    /// </summary>
    public static void FireAt(this ITimer timer, DateTime dueTime, TimeProvider timeProvider)
    {
        var delay = Math.Ceiling((dueTime - timeProvider.GetUtcDateTime()).TotalMilliseconds);
        timer.Change(
            TimeSpan.FromMilliseconds(Math.Clamp(delay, 1, MaxTimerDelay.TotalMilliseconds)),
            Timeout.InfiniteTimeSpan);
    }
}
