using Lazvard.Message.Amqp.Server.Constants;
using Microsoft.Azure.Amqp.Encoding;

namespace Lazvard.Message.Amqp.Server.Management;

/// <summary>
/// The error responses of the management operations
/// </summary>
internal static class ManagementError
{
    public static ResponseMessageBuilder MissingParameters() => InvalidArgument("required parameters are missing");

    public static ResponseMessageBuilder InvalidArgument(string description) =>
        ResponseMessageBuilder.Failed(AmqpResponseStatusCode.BadRequest)
            .WithError(ManagementConstants.Errors.ArgumentError, description);

    public static ResponseMessageBuilder NotAllowed(string description) => Rejected(AmqpErrorCode.NotAllowed, description);

    public static ResponseMessageBuilder Rejected(AmqpSymbol condition, string description) =>
        ResponseMessageBuilder.Failed(AmqpResponseStatusCode.BadRequest)
            .WithError(condition, description);

    public static ResponseMessageBuilder Internal(string description) =>
        ResponseMessageBuilder.Failed(AmqpResponseStatusCode.InternalServerError)
            .WithError(AmqpErrorCode.InternalError, description);

    public static ResponseMessageBuilder MessageNotFound(AmqpResponseStatusCode statusCode, string description) =>
        ResponseMessageBuilder.Failed(statusCode)
            .WithError(ManagementConstants.Errors.MessageNotFoundError, description);

    public static ResponseMessageBuilder MessageLockLost() =>
        ResponseMessageBuilder.Failed(AmqpResponseStatusCode.Gone)
            .WithError(ManagementConstants.Errors.MessageLockLostError,
                "The lock supplied is invalid. Either the lock expired, or the message has already been removed from the queue, or was received by a different receiver instance.");

    public static ResponseMessageBuilder SessionLockLost() =>
        ResponseMessageBuilder.Failed(AmqpResponseStatusCode.Gone)
            .WithError(ManagementConstants.Errors.SessionLockLostError,
                "The session lock has expired on the session, or the session is locked by a different receiver instance. Accept the session again.");
}
