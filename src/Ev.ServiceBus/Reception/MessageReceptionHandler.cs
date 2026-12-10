using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Ev.ServiceBus.Abstractions;
using Ev.ServiceBus.Abstractions.MessageReception;
using Ev.ServiceBus.Diagnostics;
using Ev.ServiceBus.Exceptions;
using Ev.ServiceBus.Isolation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Ev.ServiceBus.Reception;

public class MessageReceptionHandler
{
    private readonly MethodInfo _callHandlerInfo;
    private readonly IMessagePayloadSerializer _messagePayloadSerializer;
    private readonly ILogger<LoggingExtensions.MessageProcessing> _logger;
    private readonly IMessageMetadataAccessor _messageMetadataAccessor;
    private readonly IEnumerable<IServiceBusEventListener> _eventListeners;
    private readonly IServiceProvider _provider;
    private readonly IsolationService _isolationService;

    public MessageReceptionHandler(
        IServiceProvider provider,
        IMessagePayloadSerializer messagePayloadSerializer,
        ILogger<LoggingExtensions.MessageProcessing> logger,
        IMessageMetadataAccessor messageMetadataAccessor,
        IEnumerable<IServiceBusEventListener> eventListeners,
        IsolationService isolationService)
    {
        _provider = provider;
        _messagePayloadSerializer = messagePayloadSerializer;
        _logger = logger;
        _messageMetadataAccessor = messageMetadataAccessor;
        _eventListeners = eventListeners;
        _callHandlerInfo = GetType().GetMethod(nameof(CallHandler), BindingFlags.NonPublic | BindingFlags.Instance)!;
        _isolationService = isolationService;
    }

    public async Task HandleMessageAsync(MessageContext context)
    {
        using (AddLoggingContext(context))
        {
            _messageMetadataAccessor.SetData(context);

            var shouldHandleMessage = await _isolationService.HandleIsolation(context);
            if (!shouldHandleMessage)
            {
                return;
            }

            var executionStartedArgs = new ExecutionStartedArgs(context);
            foreach (var listener in _eventListeners)
            {
                await listener.OnExecutionStart(executionStartedArgs);
            }

            var sw = new Stopwatch();
            sw.Start();
            try
            {
                if (context.PayloadTypeId == null)
                    throw new MessageIsMissingPayloadTypeIdException(context);

                if (context.ReceptionRegistration == null)
                    return;

                if (context.CancellationToken.IsCancellationRequested)
                {
                    // Returning normally would let the SDK auto-complete (delete) a message that was never processed.
                    await AbandonMessageAsync(context);
                    return;
                }

                var @event = _messagePayloadSerializer.DeSerializeBody(context.Message.Body.ToArray(), context.ReceptionRegistration!.PayloadType);
                var methodInfo = _callHandlerInfo.MakeGenericMethod(context.ReceptionRegistration.PayloadType);
                var executionContext = context.ReadExecutionContext();

                ServiceBusMeter.RecordDeliveryCount(
                   context.Message.DeliveryCount,
                        executionContext.ClientType,
                        executionContext.ResourceId,
                        executionContext.PayloadTypeId);

                ServiceBusMeter.RecordMessageQueueLatency(
                        context.Message.GetQueueLatency().TotalMilliseconds,
                        executionContext.ClientType,
                        executionContext.ResourceId,
                        executionContext.PayloadTypeId);

                ServiceBusMeter.IncrementReceivedCounter(1,
                    executionContext.ClientType,
                    executionContext.ResourceId,
                    executionContext.PayloadTypeId);

                await ((Task) methodInfo.Invoke(this, new[] { context.ReceptionRegistration, @event, context.CancellationToken })!);
            }
            catch (Exception ex)
            {
                var deliveryCancellationRequested = context.CancellationToken.IsCancellationRequested;
                var executionFailedArgs = new ExecutionFailedArgs(context, ex);
                foreach (var listener in _eventListeners)
                {
                    await listener.OnExecutionFailed(executionFailedArgs);
                }

                var executionContext = context.ReadExecutionContext();

                throw new FailedToProcessMessageException(
                    clientType: executionContext.ClientType,
                    resourceId: executionContext.ResourceId,
                    messageId: executionContext.MessageId,
                    payloadTypeId: executionContext.PayloadTypeId,
                    sessionId: executionContext.SessionId,
                    handlerName: executionContext.HandlerName,
                    isolationKey: executionContext.IsolationKey,
                    ex)
                {
                    DeliveryCancellationRequested = deliveryCancellationRequested,
                    FailureLogLevel = ResolveFailureLogLevel(context, ex),
                };
            }
            finally
            {
                sw.Stop();
            }

            var executionSucceededArgs = new ExecutionSucceededArgs(context, sw.ElapsedMilliseconds);
            foreach (var listener in _eventListeners)
            {
                await listener.OnExecutionSuccess(executionSucceededArgs);
            }
            _logger.MessageExecutionCompleted(sw.ElapsedMilliseconds);
        }
    }

    private LogLevel ResolveFailureLogLevel(MessageContext context, Exception exception)
    {
        var resolver = _provider.GetService<IFailedMessageLogLevelResolver>();
        if (resolver == null)
        {
            return LogLevel.Error;
        }

        try
        {
            return resolver.ResolveLogLevel(context, exception);
        }
        catch (Exception resolverException)
        {
            // The message failure itself is still logged as an Error, so a faulty resolver cannot hide it.
            _logger.FailedToResolveFailureLogLevel(resolver.GetType().Name, resolverException);
            return LogLevel.Error;
        }
    }

    private static async Task AbandonMessageAsync(MessageContext context)
    {
        // CancellationToken.None: the context token is already cancelled and would make the abandon itself fail.
        if (context.SessionArgs != null)
        {
            await context.SessionArgs.AbandonMessageAsync(context.Message, cancellationToken: CancellationToken.None);
        }
        else if (context.Args != null)
        {
            await context.Args.AbandonMessageAsync(context.Message, cancellationToken: CancellationToken.None);
        }
    }

    private IDisposable? AddLoggingContext(MessageContext context)
    {
        var executionContext = context.ReadExecutionContext();

        return _logger.ProcessingInProgress(
            clientType: executionContext.ClientType,
            resourceId: executionContext.ResourceId,
            messageId: executionContext.MessageId,
            payloadTypeId: executionContext.PayloadTypeId,
            sessionId: executionContext.SessionId,
            handlerName: executionContext.HandlerName,
            isolationKey: executionContext.IsolationKey
        );
    }

    private async Task CallHandler<TMessagePayload>(
        MessageReceptionRegistration messageReceptionRegistration,
        TMessagePayload @event,
        CancellationToken token)
    {
        var handler = (IMessageReceptionHandler<TMessagePayload>) _provider.GetRequiredService(messageReceptionRegistration.HandlerType);

        await handler.Handle(@event, token);
    }
}
