namespace Lazvard.Message.Amqp.Server.Constants;

internal static class DeadLetterProperties
{
    public const string Reason = "DeadLetterReason";
    public const string ErrorDescription = "DeadLetterErrorDescription";
    public const string MaxDeliveryCountExceeded = "MaxDeliveryCountExceeded";

    public static IEnumerable<KeyValuePair<string, object>> Create(string? reason, string? description)
    {
        if (reason is not null) yield return new(Reason, reason);
        if (description is not null) yield return new(ErrorDescription, description);
    }
}
