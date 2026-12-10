using System;
using Ev.ServiceBus.Abstractions;
using Microsoft.Extensions.Logging;

namespace Ev.ServiceBus;

/// <summary>
/// Decides the level at which a message whose processing failed is logged.
/// Register an implementation with <see cref="ServiceBusBuilder.WithFailedMessageLogLevelResolver{TResolver}"/>.
/// </summary>
/// <remarks>
/// The level changes only how the failure is reported. The message is settled exactly as without a resolver:
/// it is left unsettled, so the broker redelivers it or moves it to the dead-letter queue.
/// When the resolved level is below <see cref="LogLevel.Error"/>, Ev.ServiceBus.Apm does not record the failure as an APM error.
/// </remarks>
public interface IFailedMessageLogLevelResolver
{
    /// <summary>
    /// Returns the level at which the failure is logged. Return <see cref="LogLevel.Error"/> to keep the default.
    /// </summary>
    /// <param name="context">The message being processed, including <c>Message.DeliveryCount</c>.</param>
    /// <param name="exception">The exception thrown while processing the message.</param>
    LogLevel ResolveLogLevel(MessageContext context, Exception exception);
}
