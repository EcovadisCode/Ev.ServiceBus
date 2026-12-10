using System;
using Microsoft.Extensions.Logging;

namespace Ev.ServiceBus.Exceptions;

public class FailedToProcessMessageException(
    string? clientType,
    string? resourceId,
    string? messageId,
    string? payloadTypeId,
    string? sessionId,
    string? handlerName,
    string? isolationKey,
    Exception innerException)
    : Exception("Failed to process Message", innerException)
{
    public string? ClientType { get; } = clientType;
    public string? ResourceId { get; } = resourceId;
    public string? MessageId { get; } = messageId;
    public string? PayloadTypeId { get; } = payloadTypeId;
    public string? SessionId { get; } = sessionId;
    public string? HandlerName { get; } = handlerName;
    public string? IsolationKey { get; } = isolationKey;
    internal bool DeliveryCancellationRequested { get; set; }

    /// <summary>
    /// The level at which this failure is logged, as decided by the registered <see cref="IFailedMessageLogLevelResolver"/>.
    /// <see cref="LogLevel.Error"/> when no resolver is registered.
    /// </summary>
    public LogLevel FailureLogLevel { get; internal set; } = LogLevel.Error;
}
