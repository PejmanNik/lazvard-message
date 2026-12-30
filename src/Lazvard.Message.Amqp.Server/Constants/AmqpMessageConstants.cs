using Microsoft.Azure.Amqp.Encoding;

namespace Lazvard.Message.Amqp.Server.Constants;

/// <summary>
/// The annotation keys, they are already boxed to avoid boxing them for every message
/// </summary>
internal static class AmqpMessageConstants
{
    public static readonly MapKey LockedUntil = new(new AmqpSymbol("x-opt-locked-until"));
    public static readonly MapKey LockToken = new(new AmqpSymbol("x-opt-lock-token"));
    public static readonly MapKey SequenceNumber = new(new AmqpSymbol("x-opt-sequence-number"));
    public static readonly MapKey EnqueueSequenceNumber = new(new AmqpSymbol("x-opt-enqueue-sequence-number"));
    public static readonly MapKey EnqueuedTime = new(new AmqpSymbol("x-opt-enqueued-time"));
    public static readonly MapKey ScheduledEnqueueTime = new(new AmqpSymbol("x-opt-scheduled-enqueue-time"));
    public static readonly MapKey MessageState = new(new AmqpSymbol("x-opt-message-state"));

    public static readonly object ActiveState = (int)Constants.MessageState.Active;
    public static readonly object DeferredState = (int)Constants.MessageState.Deferred;
    public static readonly object ScheduledState = (int)Constants.MessageState.Scheduled;
}
