using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus;
using Ev.ServiceBus.Abstractions;
using Ev.ServiceBus.Exceptions;
using Ev.ServiceBus.Reception;
using Ev.ServiceBus.TestHelpers;
using Ev.ServiceBus.UnitTests.Helpers;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Ev.ServiceBus.UnitTests.Reception;

public class ReceptionTest
{
    [Fact]
    public async Task TheProperEventHasBeenReceived()
    {
        var composer = await InitSimpleTest();
        var eventStore = composer.Provider.GetService<EventStore>();
        var @event = eventStore.Events.FirstOrDefault(o => o.HandlerType == typeof(SubscribedPayloadHandler));
        Assert.NotNull(@event);
        Assert.IsType<SubscribedEvent>(@event.Event);
        Assert.Equal("hello", ((SubscribedEvent) @event.Event).SomeString);
        Assert.Equal(36, ((SubscribedEvent) @event.Event).SomeNumber);
    }

    [Fact]
    public async Task TheProperHandlerHasReceivedTheEvent()
    {
        var composer = await InitSimpleTest();
        var eventStore = composer.Provider.GetService<EventStore>();
        var @event = eventStore.Events.FirstOrDefault(o => o.HandlerType == typeof(SubscribedPayloadHandler));
        Assert.NotNull(@event);
        Assert.Equal(typeof(SubscribedPayloadHandler), @event.HandlerType);
    }

    [Fact]
    public async Task FailsWhenHandlerThrowsException()
    {
        var composer = await InitSimpleTest();
        var client = composer.ClientFactory.GetProcessorMock("testTopic", "SubscriptionWithFailingHandler");

        var action = () => SimulateEventReception(client);

        using (new AssertionScope())
        {
           var exception = await action.Should().ThrowAsync<FailedToProcessMessageException>();
           exception.WithInnerException<ArgumentNullException>();
        }
    }

    [Fact]
    public async Task FailsWhenReceivedMessageHasNoPayloadTypeId()
    {
        var composer = new Composer();
        var eventStore = new EventStore();
        var logger = new Mock<ILogger<ReceiverWrapper>>();
        composer.WithAdditionalServices(
            services =>
            {
                services.AddSingleton(logger.Object);
                services.RegisterServiceBusReception()
                    .FromSubscription(
                        "testTopic",
                        "testSubscription",
                        builder =>
                        {
                            builder.RegisterReception<NoiseEvent, NoiseHandler>()
                                .CustomizePayloadTypeId("MyEvent");
                        });

                services.AddSingleton(eventStore);
            });

        await composer.Compose();
        var client = composer.ClientFactory.GetProcessorMock("testTopic", "testSubscription");

        var message = new ServiceBusMessage()
        {
            ApplicationProperties = { {"wrongProperty", "wrongValue"} }
        };

        var action = () => client.TriggerMessageReception(message, CancellationToken.None);

        using (new AssertionScope())
        {
            var exception = await action.Should().ThrowAsync<FailedToProcessMessageException>();
            exception.WithInnerException<MessageIsMissingPayloadTypeIdException>();
        }
    }

    [Fact]
    public async Task WontFailIfMessageIsReceivedAndNoHandlersAreSet()
    {
        var composer = new Composer();
        var eventStore = new EventStore();

        composer.WithAdditionalServices(
            services =>
            {
                services.RegisterServiceBusReception()
                    .FromSubscription(
                        "testTopic",
                        "SubscriptionWithNoHandlers",
                        builder =>
                        {
                        });

                services.AddSingleton(eventStore);
            });

        await composer.Compose();
        var client = composer.ClientFactory.GetProcessorMock("testTopic", "SubscriptionWithNoHandlers");
        await SimulateEventReception(client);
    }

    [Fact]
    public async Task CasingDoesntMatterInPayloadTypeId()
    {
        var composer = new Composer();
        var eventStore = new EventStore();

        composer.WithAdditionalServices(
            services =>
            {
                services.RegisterServiceBusReception()
                    .FromSubscription(
                        "testTopic",
                        "testSubscription",
                        builder =>
                        {
                            builder.RegisterReception<SubscribedEvent, SubscribedPayloadHandler>()
                                .CustomizePayloadTypeId("MyEvent");
                        });

                services.AddSingleton(eventStore);
            });

        await composer.Compose();
        var client = composer
            .ClientFactory
            .GetProcessorMock("testTopic", "testSubscription");

        var message = TestMessageHelper.CreateEventMessage("myevent", new
        {
            SomeString = "hello",
            SomeNumber = 36
        });

        await client.TriggerMessageReception(message, CancellationToken.None);
        var @event = eventStore.Events.FirstOrDefault(o => o.HandlerType == typeof(SubscribedPayloadHandler));
        Assert.NotNull(@event);
        Assert.IsType<SubscribedEvent>(@event.Event);
        Assert.Equal("hello", ((SubscribedEvent) @event.Event).SomeString);
        Assert.Equal(36, ((SubscribedEvent) @event.Event).SomeNumber);
    }

    [Fact]
    public async Task CancellationTokenIsPassedDownToHandlers()
    {
        var composer = new Composer();
        var eventStore = new EventStore();

        composer.WithAdditionalServices(
            services =>
            {
                services.RegisterServiceBusReception()
                    .FromSubscription(
                        "testTopic",
                        "testSubscription",
                        builder =>
                        {
                            builder.RegisterReception<SubscribedEvent, CancellingHandler>()
                                .CustomizePayloadTypeId("MyEvent");
                        });

                services.AddSingleton(eventStore);
            });

        await composer.Compose();
        var client = composer.ClientFactory.GetProcessorMock("testTopic", "testSubscription");

        var tokenSource = new CancellationTokenSource();
        tokenSource.Cancel();
        await SimulateEventReception(client, tokenSource.Token);
    }

    [Fact]
    public async Task MessageIsAbandonedAndNotHandledWhenCancellationIsRequested()
    {
        var (client, eventStore) = await ComposeSubscribedReception();
        var receiver = new Mock<ServiceBusReceiver>();
        using var tokenSource = new CancellationTokenSource();
        tokenSource.Cancel();

        await client.TriggerMessageReception(CreateSubscribedMessage(), tokenSource.Token, receiver.Object);

        using (new AssertionScope())
        {
            receiver.Verify(
                r => r.AbandonMessageAsync(
                    It.IsAny<ServiceBusReceivedMessage>(),
                    It.IsAny<IDictionary<string, object>>(),
                    CancellationToken.None),
                Times.Once);
            eventStore.Events.Should().BeEmpty();
        }
    }

    [Fact]
    public async Task MessageIsNotAbandonedWhenCancellationIsNotRequested()
    {
        var (client, eventStore) = await ComposeSubscribedReception();
        var receiver = new Mock<ServiceBusReceiver>();

        await client.TriggerMessageReception(CreateSubscribedMessage(), CancellationToken.None, receiver.Object);

        using (new AssertionScope())
        {
            receiver.Verify(
                r => r.AbandonMessageAsync(
                    It.IsAny<ServiceBusReceivedMessage>(),
                    It.IsAny<IDictionary<string, object>>(),
                    It.IsAny<CancellationToken>()),
                Times.Never);
            eventStore.Events.Should().ContainSingle(o => o.HandlerType == typeof(SubscribedPayloadHandler));
        }
    }

    [Theory]
    [InlineData(true, true, LogLevel.Warning)]
    [InlineData(true, false, LogLevel.Error)]
    [InlineData(false, true, LogLevel.Error)]
    [InlineData(false, false, LogLevel.Error)]
    public async Task InFlightCancellationKeepsDeliveryUnsettledAndOnlyShutdownCancellationWarns(
        bool hostStopping, bool cancelDelivery, LogLevel expectedLevel)
    {
        using var applicationStopping = new CancellationTokenSource();
        using var delivery = new CancellationTokenSource();
        var lifetime = new Mock<IHostApplicationLifetime>();
        lifetime.SetupGet(host => host.ApplicationStopping).Returns(applicationStopping.Token);
        var logger = new Mock<ILogger<LoggingExtensions.MessageProcessing>>();
        logger.Setup(entry => entry.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
        var handle = new Mock<IMessageReceptionHandler<SubscribedEvent>>();
        handle.Setup(handler => handler.Handle(It.IsAny<SubscribedEvent>(), delivery.Token)).Callback(() =>
        {
            if (hostStopping)
                applicationStopping.Cancel();
            if (cancelDelivery)
                delivery.Cancel();
        }).ThrowsAsync(new TaskCanceledException("In-flight cancellation"));
        handle.Setup(handler => handler.Handle(It.IsAny<SubscribedEvent>(), CancellationToken.None)).Returns(Task.CompletedTask);
        var composer = new Composer();
        composer.WithAdditionalServices(services =>
        {
            services.RegisterServiceBusReception().FromSubscription("testTopic", "testSubscription", builder =>
                builder.RegisterReception<SubscribedEvent, InFlightCancellationHandler>().CustomizePayloadTypeId("MyEvent"));
            services.AddSingleton(handle.Object);
            services.AddSingleton(lifetime.Object);
            services.AddSingleton(logger.Object);
        });
        await composer.Compose();
        var client = composer.ClientFactory.GetProcessorMock("testTopic", "testSubscription");
        var receiver = new Mock<ServiceBusReceiver>();
        var message = CreateSubscribedMessage();

        var exception = await Assert.ThrowsAsync<FailedToProcessMessageException>(() =>
            client.TriggerMessageReception(message, delivery.Token, receiver.Object));
        await client.TriggerExceptionOccured(new ProcessErrorEventArgs(exception, ServiceBusErrorSource.ProcessMessageCallback,
            "test-namespace", client.ResourceId, CancellationToken.None));

        logger.Verify(entry => entry.Log(expectedLevel, It.IsAny<EventId>(), It.IsAny<It.IsAnyType>(),
            It.IsAny<Exception?>(), It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);
        if (expectedLevel == LogLevel.Warning)
            logger.Verify(entry => entry.Log(LogLevel.Error, It.IsAny<EventId>(), It.IsAny<It.IsAnyType>(),
                It.IsAny<Exception?>(), It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Never);
        receiver.Verify(clientReceiver => clientReceiver.CompleteMessageAsync(It.IsAny<ServiceBusReceivedMessage>(),
            It.IsAny<CancellationToken>()), Times.Never);
        await client.TriggerMessageReception(message, CancellationToken.None);
        handle.Verify(handler => handler.Handle(It.IsAny<SubscribedEvent>(), CancellationToken.None), Times.Once);
    }

    [Theory]
    [InlineData(LogLevel.Warning)]
    [InlineData(LogLevel.Information)]
    [InlineData(LogLevel.Error)]
    public async Task FailedMessageIsLoggedAtResolvedLevelAndStaysUnsettled(LogLevel resolvedLevel)
    {
        var logger = CreateMessageProcessingLogger();
        var (client, _) = await ComposeFailingReception(logger, new FailureLogLevelRule((_, _) => resolvedLevel));
        var receiver = new Mock<ServiceBusReceiver>();

        var exception = await Assert.ThrowsAsync<FailedToProcessMessageException>(() =>
            client.TriggerMessageReception(CreateSubscribedMessage(), CancellationToken.None, receiver.Object));
        await TriggerProcessMessageError(client, exception);

        exception.FailureLogLevel.Should().Be(resolvedLevel);
        VerifyLogged(logger, resolvedLevel, Times.Once());
        if (resolvedLevel != LogLevel.Error)
            VerifyLogged(logger, LogLevel.Error, Times.Never());
        receiver.Verify(clientReceiver => clientReceiver.CompleteMessageAsync(It.IsAny<ServiceBusReceivedMessage>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task FailedMessageLogLevelResolverReceivesTheMessageAndTheHandlerException()
    {
        MessageContext? receivedContext = null;
        Exception? receivedException = null;
        var rule = new FailureLogLevelRule((context, exception) =>
        {
            receivedContext = context;
            receivedException = exception;
            return LogLevel.Warning;
        });
        var (client, _) = await ComposeFailingReception(CreateMessageProcessingLogger(), rule);

        await Assert.ThrowsAsync<FailedToProcessMessageException>(() =>
            client.TriggerMessageReception(CreateSubscribedMessage(), CancellationToken.None));

        receivedException.Should().BeOfType<ArgumentNullException>();
        receivedContext.Should().NotBeNull();
        receivedContext!.PayloadTypeId.Should().Be("MyEvent");
        receivedContext.Message.Should().NotBeNull();
    }

    [Fact]
    public async Task FailedMessageIsLoggedAsErrorWhenTheResolverThrows()
    {
        var logger = CreateMessageProcessingLogger();
        var rule = new FailureLogLevelRule((_, _) => throw new InvalidOperationException("Faulty resolver"));
        var (client, _) = await ComposeFailingReception(logger, rule);

        var exception = await Assert.ThrowsAsync<FailedToProcessMessageException>(() =>
            client.TriggerMessageReception(CreateSubscribedMessage(), CancellationToken.None));
        await TriggerProcessMessageError(client, exception);

        exception.FailureLogLevel.Should().Be(LogLevel.Error);
        VerifyLogged(logger, LogLevel.Error, Times.Exactly(2));
    }

    [Fact]
    public async Task FailedMessageIsLoggedAsErrorWithoutAResolver()
    {
        var logger = CreateMessageProcessingLogger();
        var (client, _) = await ComposeFailingReception(logger, rule: null);

        var exception = await Assert.ThrowsAsync<FailedToProcessMessageException>(() =>
            client.TriggerMessageReception(CreateSubscribedMessage(), CancellationToken.None));
        await TriggerProcessMessageError(client, exception);

        exception.FailureLogLevel.Should().Be(LogLevel.Error);
        VerifyLogged(logger, LogLevel.Error, Times.Once());
    }

    private static Mock<ILogger<LoggingExtensions.MessageProcessing>> CreateMessageProcessingLogger()
    {
        var logger = new Mock<ILogger<LoggingExtensions.MessageProcessing>>();
        logger.Setup(entry => entry.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
        return logger;
    }

    private static async Task<(ProcessorMock Client, Composer Composer)> ComposeFailingReception(
        Mock<ILogger<LoggingExtensions.MessageProcessing>> logger, FailureLogLevelRule? rule)
    {
        var composer = new Composer();
        composer.WithAdditionalServices(services =>
        {
            services.RegisterServiceBusReception().FromSubscription("testTopic", "testSubscription", builder =>
                builder.RegisterReception<SubscribedEvent, FailingEventHandler>().CustomizePayloadTypeId("MyEvent"));
            services.AddSingleton(logger.Object);
            if (rule != null)
                services.AddSingleton(rule);
        });
        if (rule != null)
            composer.WithAdditionalOptions(builder => builder.WithFailedMessageLogLevelResolver<RuleBasedLogLevelResolver>());

        await composer.Compose();
        return (composer.ClientFactory.GetProcessorMock("testTopic", "testSubscription"), composer);
    }

    private static Task TriggerProcessMessageError(ProcessorMock client, Exception exception)
        => client.TriggerExceptionOccured(new ProcessErrorEventArgs(exception, ServiceBusErrorSource.ProcessMessageCallback,
            "test-namespace", client.ResourceId, CancellationToken.None));

    private static void VerifyLogged(Mock<ILogger<LoggingExtensions.MessageProcessing>> logger, LogLevel level, Times times)
        => logger.Verify(entry => entry.Log(level, It.IsAny<EventId>(), It.IsAny<It.IsAnyType>(),
            It.IsAny<Exception?>(), It.IsAny<Func<It.IsAnyType, Exception?, string>>()), times);

    public sealed record FailureLogLevelRule(Func<MessageContext, Exception, LogLevel> Resolve);

    public class RuleBasedLogLevelResolver(FailureLogLevelRule rule) : IFailedMessageLogLevelResolver
    {
        public LogLevel ResolveLogLevel(MessageContext context, Exception exception) => rule.Resolve(context, exception);
    }

    private static async Task<(ProcessorMock Client, EventStore EventStore)> ComposeSubscribedReception()
    {
        var composer = new Composer();
        var eventStore = new EventStore();

        composer.WithAdditionalServices(
            services =>
            {
                services.RegisterServiceBusReception()
                    .FromSubscription(
                        "testTopic",
                        "testSubscription",
                        builder =>
                        {
                            builder.RegisterReception<SubscribedEvent, SubscribedPayloadHandler>()
                                .CustomizePayloadTypeId("MyEvent");
                        });

                services.AddSingleton(eventStore);
            });

        await composer.Compose();
        return (composer.ClientFactory.GetProcessorMock("testTopic", "testSubscription"), eventStore);
    }

    private static ServiceBusMessage CreateSubscribedMessage()
    {
        var parser = new TextJsonPayloadSerializer();
        var result = parser.SerializeBody(new { SomeString = "hello", SomeNumber = 36 });
        return new ServiceBusMessage(result.Body)
        {
            ContentType = result.ContentType,
            Subject = "An integration event of type 'MyEvent'",
            ApplicationProperties =
            {
                { UserProperties.MessageTypeProperty, "IntegrationEvent" },
                { UserProperties.PayloadTypeIdProperty, "MyEvent" }
            }
        };
    }

    [Fact]
    public async Task MaxAutoRenewDurationIsSet()
    {
        var services = new ServiceCollection();

        services.AddServiceBus(settings =>
        {
            settings.WithConnection("Endpoint=testConnectionString;", new ServiceBusClientOptions());
        });
        services.OverrideClientFactory();
        services.RegisterServiceBusReception()
            .FromSubscription(
                "testTopic",
                "testSubscription",
                builder =>
                {
                    builder.RegisterReception<SubscribedEvent, CancellingHandler>()
                        .CustomizePayloadTypeId("MyEvent");
                    builder.CustomizeMessageHandling(processorOptions =>
                    {
                        processorOptions.MaxConcurrentCalls = 3;
                        processorOptions.MaxAutoLockRenewalDuration = TimeSpan.FromMinutes(20);
                    });
                });

        var provider = services.BuildServiceProvider();

        await provider.SimulateStartHost(CancellationToken.None);
        var options = provider.GetService<IOptions<ServiceBusOptions>>();
        options.Value.Receivers.Count.Should().Be(1);
        var subOptions = options.Value.Receivers.First();
        subOptions.ServiceBusProcessorOptions.Should().NotBeNull();


        var client = provider.GetProcessorMock("testTopic", "testSubscription");
        client.Options.MaxConcurrentCalls.Should().Be(3);
        client.Options.MaxAutoLockRenewalDuration.Should().Be(TimeSpan.FromMinutes(20));
    }

    private async Task<Composer> InitSimpleTest()
    {
        var eventStore = new EventStore();
        var composer = new Composer();

        composer.WithAdditionalServices(
            services =>
            {
                services.RegisterServiceBusReception()
                    .FromSubscription(
                        "testTopic",
                        "testSubscription",
                        builder =>
                        {
                            builder.RegisterReception<SubscribedEvent, SubscribedPayloadHandler>()
                                .CustomizePayloadTypeId("MyEvent");
                        });

                services.RegisterServiceBusReception()
                    .FromSubscription(
                        "testTopic",
                        "SubscriptionWithNoHandlers",
                        builder =>
                        {
                        });

                services.RegisterServiceBusReception()
                    .FromSubscription(
                        "testTopic",
                        "SubscriptionWithFailingHandler",
                        builder =>
                        {
                            builder.RegisterReception<SubscribedEvent, FailingEventHandler>()
                                .CustomizePayloadTypeId("MyEvent");
                        });

                services.RegisterServiceBusReception()
                    .FromSubscription(
                        "testTopic2",
                        "testSubscription3",
                        builder =>
                        {
                            builder.RegisterReception<NoiseEvent, NoiseHandler>()
                                .CustomizePayloadTypeId("MyEvent2");
                        });

                services.AddSingleton(eventStore);
            });

        await composer.Compose();

        var client = composer
            .ClientFactory
            .GetProcessorMock("testTopic", "testSubscription");

        await SimulateEventReception(client);
        return composer;
    }

    private async Task SimulateEventReception(
        ProcessorMock client,
        CancellationToken? cancellationToken = null)
    {
        var parser = new TextJsonPayloadSerializer();
        var result = parser.SerializeBody(
            new
            {
                SomeString = "hello",
                SomeNumber = 36
            });
        var message = new ServiceBusMessage(result.Body)
        {
            ContentType = result.ContentType,
            Subject = "An integration event of type 'MyEvent'",
            ApplicationProperties =
            {
                { UserProperties.MessageTypeProperty, "IntegrationEvent" },
                { UserProperties.PayloadTypeIdProperty, "MyEvent" }
            }
        };

        // // Necessary to simulate the reception of the message
        // var propertyInfo = message.SystemProperties.GetType().GetProperty("SequenceNumber");
        // if (propertyInfo != null && propertyInfo.CanWrite)
        // {
        //     propertyInfo.SetValue(message.SystemProperties, 1, null);
        // }

        await client.TriggerMessageReception(message, cancellationToken ?? CancellationToken.None);
    }

    public class SubscribedPayloadHandler : StoringPayloadHandler<SubscribedEvent>
    {
        public SubscribedPayloadHandler(EventStore store) : base(store) { }
    }

    public class FailingEventHandler : IMessageReceptionHandler<SubscribedEvent>
    {
        public Task Handle(SubscribedEvent @event, CancellationToken cancellationToken)
        {
            throw new ArgumentNullException();
        }
    }

    public class CancellingHandler : IMessageReceptionHandler<SubscribedEvent>
    {
        public Task Handle(SubscribedEvent @event, CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return Task.CompletedTask;
            }

            throw new ArgumentNullException();
        }
    }

    public class InFlightCancellationHandler(IMessageReceptionHandler<SubscribedEvent> handler) : IMessageReceptionHandler<SubscribedEvent>
    {
        public Task Handle(SubscribedEvent @event, CancellationToken cancellationToken) => handler.Handle(@event, cancellationToken);
    }
}
