// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Net;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MQTTnet.Exceptions;
using MQTTnet.Packets;
using MQTTnet.Protocol;
using NSubstitute;
using Shouldly;
using Silverback.Collections;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Messaging.Broker.Mqtt;
using Silverback.Messaging.Configuration.Mqtt;
using Silverback.Messaging.Producing.EndpointResolvers;
using Silverback.Messaging.Sequences;
using Silverback.Messaging.Sequences.Batch;
using Silverback.Tests.Logging;
using Xunit;

namespace Silverback.Tests.Integration.Mqtt.Diagnostics;

public sealed class MqttLoggerExtensionsTests : IDisposable
{
    private readonly LoggerSubstitute<MqttLoggerExtensionsTests> _loggerSubstitute;

    private readonly ISilverbackLogger<MqttLoggerExtensionsTests> _silverbackLogger;

    private readonly MqttClientWrapper _mqttClientWrapper;

    private readonly MqttConsumer _consumer;

    private readonly MqttProducer _producer;

    public MqttLoggerExtensionsTests()
    {
        _loggerSubstitute = new LoggerSubstitute<MqttLoggerExtensionsTests>(LogLevel.Trace);
        MappedLevelsLogger<MqttLoggerExtensionsTests> mappedLevelsLogger = new([], _loggerSubstitute);
        _silverbackLogger = new SilverbackLogger<MqttLoggerExtensionsTests>(mappedLevelsLogger);

        IServiceProvider serviceProvider = Substitute.For<IServiceProvider>();
        serviceProvider.GetService(typeof(ISequenceStore)).Returns(Substitute.For<ISequenceStore>());

        _mqttClientWrapper = new MqttClientWrapper(
            "client1",
            Substitute.For<IMqttClient>(),
            new MqttClientConfiguration
            {
                ClientId = "id1",
                Channel = new MqttClientTcpConfiguration
                {
                    RemoteEndpoint = new DnsEndPoint("test-broker", 1234)
                }
            },
            Substitute.For<IBrokerClientCallbacksInvoker>(),
            _silverbackLogger);

        _consumer = new MqttConsumer(
            "consumer1",
            _mqttClientWrapper,
            new MqttClientConfiguration(),
            Substitute.For<IBrokerBehaviorsProvider<IConsumerBehavior>>(),
            serviceProvider,
            Substitute.For<ISilverbackLogger<MqttConsumer>>());

        _producer = new MqttProducer(
            "producer1",
            _mqttClientWrapper,
            new MqttClientConfiguration
            {
                ProducerEndpoints = new ValueReadOnlyCollection<MqttProducerEndpointConfiguration>(
                [
                    new MqttProducerEndpointConfiguration
                    {
                        EndpointResolver = new MqttStaticProducerEndpointResolver("topic1")
                    }
                ])
            },
            Substitute.For<IBrokerBehaviorsProvider<IProducerBehavior>>(),
            serviceProvider,
            Substitute.For<ISilverbackLogger<MqttProducer>>());
    }

    [Fact]
    public void LogConsuming_ShouldLog()
    {
        ConsumedApplicationMessage applicationMessage = new(
            new MqttApplicationMessageReceivedEventArgs(
                "client1",
                new MqttApplicationMessage
                {
                    Topic = "some-topic"
                },
                new MqttPublishPacket(),
                (_, _) => Task.CompletedTask),
            new ConsumerChannel(1, 0, _silverbackLogger),
            1);

        _silverbackLogger.LogConsuming(applicationMessage, _consumer);

        _loggerSubstitute.Received(
            LogLevel.Debug,
            null,
            $"Consuming message {applicationMessage.Id} from topic some-topic | ConsumerName: consumer1",
            4011);
    }

    [Fact]
    public void LogAcknowledgeFailed_ShouldLog()
    {
        ConsumedApplicationMessage applicationMessage = new(
            new MqttApplicationMessageReceivedEventArgs(
                "client1",
                new MqttApplicationMessage
                {
                    Topic = "some-topic"
                },
                new MqttPublishPacket(),
                (_, _) => Task.CompletedTask),
            new ConsumerChannel(1, 0, _silverbackLogger),
            1);

        _silverbackLogger.LogAcknowledgeFailed(applicationMessage, _consumer, new TimeoutException());

        _loggerSubstitute.Received(
            LogLevel.Warning,
            typeof(TimeoutException),
            $"Failed to acknowledge message {applicationMessage.Id} from topic some-topic | ConsumerName: consumer1",
            4012);
    }

    [Fact]
    public void LogNoMatchingSubscribers_ShouldLog()
    {
        _silverbackLogger.LogNoMatchingSubscribers("my/topic");

        _loggerSubstitute.Received(
            LogLevel.Warning,
            null,
            "No matching subscribers found for the produced message | Topic: my/topic",
            4013);
    }

    [Fact]
    public void LogBatchProcessingEnabled_ShouldLog()
    {
        IServiceProvider serviceProvider = Substitute.For<IServiceProvider>();
        serviceProvider.GetService(typeof(ISequenceStore)).Returns(Substitute.For<ISequenceStore>());
        using MqttConsumer consumer = new(
            "consumer2",
            _mqttClientWrapper,
            new MqttClientConfiguration
            {
                MaxDegreeOfParallelism = 3,
                ConsumerEndpoints = new ValueReadOnlyCollection<MqttConsumerEndpointConfiguration>(
                [
                    new MqttConsumerEndpointConfiguration
                    {
                        Topics = new ValueReadOnlyCollection<string>(["topic1"]),
                        Batch = new BatchSettings { Size = 10 }
                    }
                ])
            },
            Substitute.For<IBrokerBehaviorsProvider<IConsumerBehavior>>(),
            serviceProvider,
            Substitute.For<ISilverbackLogger<MqttConsumer>>());

        _silverbackLogger.LogBatchProcessingEnabled(consumer);

        const string expectedMessage =
            "Batch processing enabled: the broker must allow at least 30 unacknowledged messages (batch size 10, max degree of parallelism 3) " +
            "| ConsumerName: consumer2";
        _loggerSubstitute.Received(LogLevel.Information, null, expectedMessage, 4014);
    }

    [Fact]
    public void LogConnectError_ShouldLog()
    {
        _silverbackLogger.LogConnectError(_mqttClientWrapper, new MqttCommunicationException("test"));

        _loggerSubstitute.Received(
            LogLevel.Warning,
            typeof(MqttCommunicationException),
            "Error occurred connecting to MQTT | ClientName: client1, ClientId: id1, Broker: Unspecified/test-broker:1234",
            4021);
    }

    [Fact]
    public async Task LogConnectError_ShouldLogEmptyBroker_WhenChannelIsNotSet()
    {
        // The public IMqttClientWrapperFactory accepts a configuration that wasn't built (and validated) by the builder
        await using MqttClientWrapper client = new(
            "client1",
            Substitute.For<IMqttClient>(),
            new MqttClientConfiguration { ClientId = "id1" },
            Substitute.For<IBrokerClientCallbacksInvoker>(),
            _silverbackLogger);

        _silverbackLogger.LogConnectError(client, new MqttCommunicationException("test"));

        _loggerSubstitute.Received(
            LogLevel.Warning,
            typeof(MqttCommunicationException),
            "Error occurred connecting to MQTT | ClientName: client1, ClientId: id1, Broker: ",
            4021);
    }

    [Fact]
    public void LogConnectRetryError_ShouldLog()
    {
        _silverbackLogger.LogConnectRetryError(_mqttClientWrapper, new MqttCommunicationException("test"));

        _loggerSubstitute.Received(
            LogLevel.Debug,
            typeof(MqttCommunicationException),
            "Error occurred retrying to connect to MQTT | ClientName: client1, ClientId: id1, Broker: Unspecified/test-broker:1234",
            4022);
    }

    [Fact]
    public void LogConnectionLost_ShouldLog()
    {
        _silverbackLogger.LogConnectionLost(_mqttClientWrapper);

        _loggerSubstitute.Received(
            LogLevel.Warning,
            null,
            "Connection to MQTT lost; the client will try to reconnect | ClientName: client1, ClientId: id1, Broker: Unspecified/test-broker:1234",
            4023);
    }

    [Theory]
    [InlineData(null, null, "-")]
    [InlineData(MqttDisconnectReasonCode.SessionTakenOver, null, "SessionTakenOver")]
    [InlineData(MqttDisconnectReasonCode.SessionTakenOver, "", "SessionTakenOver")]
    [InlineData(MqttDisconnectReasonCode.SessionTakenOver, "Another client connected", "SessionTakenOver: Another client connected")]
    public void LogConnectionLostReason_ShouldLog(MqttDisconnectReasonCode? reason, string? reasonString, string expectedReason)
    {
        _silverbackLogger.LogConnectionLostReason(_mqttClientWrapper, reason, reasonString, null);

        _loggerSubstitute.Received(
            LogLevel.Information,
            null,
            $"Cause of the lost MQTT connection | ClientName: client1, ClientId: id1, Broker: Unspecified/test-broker:1234, Reason: {expectedReason}",
            4025);
    }

    [Fact]
    public void LogConnectionLostReason_ShouldLogException()
    {
        _silverbackLogger.LogConnectionLostReason(_mqttClientWrapper, null, null, new MqttCommunicationException("Connection reset."));

        _loggerSubstitute.Received(
            LogLevel.Information,
            typeof(MqttCommunicationException),
            "Cause of the lost MQTT connection | ClientName: client1, ClientId: id1, Broker: Unspecified/test-broker:1234, Reason: -",
            4025,
            "Connection reset.");
    }

    [Fact]
    public void LogReconnected_ShouldLog()
    {
        _silverbackLogger.LogReconnected(_mqttClientWrapper);

        _loggerSubstitute.Received(
            LogLevel.Information,
            null,
            "Connection to MQTT reestablished | ClientName: client1, ClientId: id1, Broker: Unspecified/test-broker:1234",
            4024);
    }

    [Fact]
    public void LogProducerQueueProcessingCanceled_ShouldLog()
    {
        _silverbackLogger.LogProducerQueueProcessingCanceled(_mqttClientWrapper);

        _loggerSubstitute.Received(
            LogLevel.Debug,
            null,
            "Producer queue processing canceled | ClientName: client1, ClientId: id1",
            4031);
    }

    [Fact]
    public void LogProduceCallbackError_ShouldLog()
    {
        _silverbackLogger.LogProduceCallbackError(_mqttClientWrapper, new InvalidOperationException("test"));

        _loggerSubstitute.Received(
            LogLevel.Error,
            typeof(InvalidOperationException),
            "Error occurred invoking the produce callback | ClientName: client1, ClientId: id1",
            4032);
    }

    [Fact]
    public void LogConsumerSubscribed_ShouldLog()
    {
        _silverbackLogger.LogConsumerSubscribed("my/topic/#", _consumer);

        _loggerSubstitute.Received(
            LogLevel.Information,
            null,
            "Consumer subscribed to my/topic/# | ClientName: client1, ClientId: id1, ConsumerName: consumer1",
            4041);
    }

    [Fact]
    public void LogSubscriptionRejected_ShouldLog()
    {
        _silverbackLogger.LogSubscriptionRejected("my/topic/#", MqttClientSubscribeResultCode.NotAuthorized, _mqttClientWrapper);

        _loggerSubstitute.Received(
            LogLevel.Error,
            null,
            "Subscription to my/topic/# rejected by the broker with result code NotAuthorized | ClientName: client1, ClientId: id1",
            4042);
    }

    [Fact]
    public void LogUnsubscriptionRejected_ShouldLog()
    {
        _silverbackLogger.LogUnsubscriptionRejected("my/topic/#", MqttClientUnsubscribeResultCode.NotAuthorized, _mqttClientWrapper);

        _loggerSubstitute.Received(
            LogLevel.Warning,
            null,
            "Unsubscription from my/topic/# rejected by the broker with result code NotAuthorized | ClientName: client1, ClientId: id1",
            4044);
    }

    [Fact]
    public void LogUnsubscribeError_ShouldLog()
    {
        _silverbackLogger.LogUnsubscribeError(_mqttClientWrapper, new MqttCommunicationTimedOutException());

        _loggerSubstitute.Received(
            LogLevel.Warning,
            typeof(MqttCommunicationTimedOutException),
            "Error occurred unsubscribing before disconnecting from MQTT | ClientName: client1, ClientId: id1, Broker: Unspecified/test-broker:1234",
            4043);
    }

    [Fact]
    public void LogMqttClientError_ShouldLog()
    {
        _silverbackLogger.LogMqttClientError(
            "source",
            "error {0} occurred",
            [42],
            new InvalidOperationException("test"));

        _loggerSubstitute.Received(
            LogLevel.Error,
            typeof(InvalidOperationException),
            "Error from MqttClient (source): 'error 42 occurred'",
            4101);
    }

    [Fact]
    public void LogMqttClientWarning_ShouldLog()
    {
        _silverbackLogger.LogMqttClientWarning(
            "source",
            "warning {0}",
            [13],
            new InvalidOperationException("test"));

        _loggerSubstitute.Received(
            LogLevel.Warning,
            typeof(InvalidOperationException),
            "Warning from MqttClient (source): 'warning 13'",
            4102);
    }

    [Fact]
    public void LogMqttClientInformation_ShouldLog()
    {
        _silverbackLogger.LogMqttClientInformation(
            "source",
            "info {0}",
            ["whatever"],
            null);

        _loggerSubstitute.Received(
            LogLevel.Information,
            null,
            "Information from MqttClient (source): 'info whatever'",
            4103);
    }

    [Fact]
    public void LogMqttClientVerbose_ShouldLog()
    {
        _silverbackLogger.LogMqttClientVerbose(
            "source",
            "info {0}",
            ["whatever"],
            null);

        _loggerSubstitute.Received(
            LogLevel.Trace,
            null,
            "Verbose from MqttClient (source): 'info whatever'",
            4104);
    }

    [Theory]
    [InlineData(LogLevel.Error, "Error from MqttClient (-): 'message'", 4101)]
    [InlineData(LogLevel.Warning, "Warning from MqttClient (-): 'message'", 4102)]
    [InlineData(LogLevel.Information, "Information from MqttClient (-): 'message'", 4103)]
    [InlineData(LogLevel.Trace, "Verbose from MqttClient (-): 'message'", 4104)]
    public void LogMqttClient_ShouldLogDashAsSource_WhenSourceIsNull(LogLevel logLevel, string expectedMessage, int expectedEventId)
    {
        LogMqttClient(_silverbackLogger, logLevel, null, "message", null);

        _loggerSubstitute.Received(logLevel, null, expectedMessage, expectedEventId);
    }

    [Fact]
    public void LogMqttClient_ShouldLogUnformattedMessage_WhenParametersAreNull()
    {
        _silverbackLogger.LogMqttClientError("source", "escaped {{0}}", null, null);

        _loggerSubstitute.Received(LogLevel.Error, null, "Error from MqttClient (source): 'escaped {{0}}'", 4101);
    }

    [Fact]
    public void LogMqttClient_ShouldLogUnformattedMessage_WhenParametersAreEmpty()
    {
        _silverbackLogger.LogMqttClientError("source", "escaped {{0}}", [], null);

        _loggerSubstitute.Received(LogLevel.Error, null, "Error from MqttClient (source): 'escaped {{0}}'", 4101);
    }

    [Fact]
    public void LogMqttClient_ShouldLogUnformattedMessage_WhenFormatStringIsMalformed()
    {
        _silverbackLogger.LogMqttClientError("source", "malformed {0} {", [42], null);

        _loggerSubstitute.Received(LogLevel.Error, null, "Error from MqttClient (source): 'malformed {0} {'", 4101);
    }

    [Theory]
    [InlineData(LogLevel.Error)]
    [InlineData(LogLevel.Warning)]
    [InlineData(LogLevel.Information)]
    [InlineData(LogLevel.Trace)]
    public void LogMqttClient_ShouldNeitherLogNorFormat_WhenLogLevelIsDisabled(LogLevel logLevel)
    {
        LoggerSubstitute<MqttLoggerExtensionsTests> loggerSubstitute = new(LogLevel.Critical);
        SilverbackLogger<MqttLoggerExtensionsTests> silverbackLogger = new(new MappedLevelsLogger<MqttLoggerExtensionsTests>([], loggerSubstitute));
        FormattingTracker parameter = new();

        LogMqttClient(silverbackLogger, logLevel, "source", "message {0}", [parameter]);

        parameter.WasFormatted.ShouldBeFalse();
        loggerSubstitute.DidNotReceive(logLevel, null);
    }

    public void Dispose()
    {
        _mqttClientWrapper.Dispose();
        _consumer.Dispose();
        _producer.Dispose();
    }

    [Fact]
    public void LoggerMessages_ShouldMatchLogEvents() =>
        LoggerMessagesAssert.ShouldMatchLogEvents(typeof(MqttLoggerExtensions), typeof(MqttLogEvents));

    private static void LogMqttClient(
        ISilverbackLogger logger,
        LogLevel logLevel,
        string? source,
        string message,
        object[]? parameters)
    {
        switch (logLevel)
        {
            case LogLevel.Error:
                logger.LogMqttClientError(source, message, parameters, null);
                break;
            case LogLevel.Warning:
                logger.LogMqttClientWarning(source, message, parameters, null);
                break;
            case LogLevel.Information:
                logger.LogMqttClientInformation(source, message, parameters, null);
                break;
            case LogLevel.Trace:
                logger.LogMqttClientVerbose(source, message, parameters, null);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(logLevel), logLevel, null);
        }
    }

    private sealed class FormattingTracker
    {
        public bool WasFormatted { get; private set; }

        public override string ToString()
        {
            WasFormatted = true;

            return "formatted";
        }
    }
}
