// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Authentication;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using Silverback.Configuration;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Producing.TransactionalOutbox;
using Silverback.Messaging.Sequences;
using Silverback.Tests.Logging;
using Silverback.Tests.Types;
using Xunit;

namespace Silverback.Tests.Integration.Diagnostics;

public class IntegrationLoggerExtensionsTests
{
    private static readonly Dictionary<string, Action<ISilverbackLogger, LogArguments>> GuardedLogCalls = new()
    {
        [nameof(IntegrationLoggerExtensions.LogProcessing)] =
            (logger, arguments) => logger.LogProcessing(arguments.InboundEnvelope),
        [nameof(IntegrationLoggerExtensions.LogProcessingError)] =
            (logger, arguments) => logger.LogProcessingError(arguments.InboundEnvelope, new InvalidDataException()),
        [nameof(IntegrationLoggerExtensions.LogProcessingFatalError)] =
            (logger, arguments) => logger.LogProcessingFatalError(arguments.InboundEnvelope, new InvalidDataException()),
        [nameof(IntegrationLoggerExtensions.LogProduced)] =
            (logger, arguments) => logger.LogProduced(arguments.OutboundEnvelope),
        [nameof(IntegrationLoggerExtensions.LogInboundMessageFiltered)] =
            (logger, arguments) => logger.LogInboundMessageFiltered(arguments.InboundEnvelope),
        [nameof(IntegrationLoggerExtensions.LogMessageAddedToSequence)] =
            (logger, arguments) => logger.LogMessageAddedToSequence(arguments.InboundEnvelope, arguments.Sequence),
        [nameof(IntegrationLoggerExtensions.LogSequenceStarted)] =
            (logger, arguments) => logger.LogSequenceStarted(arguments.Sequence),
        [nameof(IntegrationLoggerExtensions.LogSequenceCompleted)] =
            (logger, arguments) => logger.LogSequenceCompleted(arguments.Sequence),
        [nameof(IntegrationLoggerExtensions.LogSequenceAborted)] =
            (logger, arguments) => logger.LogSequenceAborted(arguments.Sequence, SequenceAbortReason.ConsumerAborted),
        [nameof(IntegrationLoggerExtensions.LogSequenceProcessingError)] =
            (logger, arguments) => logger.LogSequenceProcessingError(arguments.Sequence, new InvalidDataException()),
        [nameof(IntegrationLoggerExtensions.LogIncompleteSequenceAborted)] =
            (logger, arguments) => logger.LogIncompleteSequenceAborted(arguments.Sequence),
        [nameof(IntegrationLoggerExtensions.LogSequenceTimeoutError)] =
            (logger, arguments) => logger.LogSequenceTimeoutError(arguments.Sequence, new TimeoutException()),
        [nameof(IntegrationLoggerExtensions.LogSequenceDisposeError)] =
            (logger, arguments) => logger.LogSequenceDisposeError(arguments.Sequence, new InvalidOperationException()),
        [nameof(IntegrationLoggerExtensions.LogConsumerCommitError)] =
            (logger, arguments) => logger.LogConsumerCommitError(arguments.Consumer, arguments.Identifiers, new TimeoutException()),
        [nameof(IntegrationLoggerExtensions.LogConsumerRollbackError)] =
            (logger, arguments) => logger.LogConsumerRollbackError(arguments.Consumer, arguments.Identifiers, new TimeoutException()),
        [nameof(IntegrationLoggerExtensions.LogRetryProcessing)] =
            (logger, arguments) => logger.LogRetryProcessing(arguments.InboundEnvelope),
        [nameof(IntegrationLoggerExtensions.LogMessageMoved)] =
            (logger, arguments) => logger.LogMessageMoved(arguments.InboundEnvelope, TestProducerEndpointConfiguration.GetDefault()),
        [nameof(IntegrationLoggerExtensions.LogMessageSkipped)] =
            (logger, arguments) => logger.LogMessageSkipped(arguments.InboundEnvelope),
        [nameof(IntegrationLoggerExtensions.LogCannotMoveSequence)] =
            (logger, arguments) => logger.LogCannotMoveSequence(arguments.InboundEnvelope, arguments.Sequence),
        [nameof(IntegrationLoggerExtensions.LogRollbackToRetryFailed)] =
            (logger, arguments) => logger.LogRollbackToRetryFailed(arguments.InboundEnvelope, new InvalidOperationException()),
        [nameof(IntegrationLoggerExtensions.LogRollbackToSkipFailed)] =
            (logger, arguments) => logger.LogRollbackToSkipFailed(arguments.InboundEnvelope, new InvalidOperationException()),
        [nameof(IntegrationLoggerExtensions.LogRollbackAfterFailureFailed)] =
            (logger, arguments) => logger.LogRollbackAfterFailureFailed(arguments.InboundEnvelope, new InvalidOperationException()),
        [nameof(IntegrationLoggerExtensions.LogInvalidMessageConsumed)] =
            (logger, arguments) => logger.LogInvalidMessageConsumed(arguments.InboundEnvelope, "[error messages]"),
        [nameof(IntegrationLoggerExtensions.LogIncompleteChunkedMessageSkipped)] =
            (logger, arguments) => logger.LogIncompleteChunkedMessageSkipped(arguments.InboundEnvelope, 1),
        [nameof(IntegrationLoggerExtensions.LogStrayChunkSkipped)] =
            (logger, arguments) => logger.LogStrayChunkSkipped(arguments.InboundEnvelope, 1),
        [nameof(IntegrationLoggerExtensions.LogDroppedMessageSkipped)] =
            (logger, arguments) => logger.LogDroppedMessageSkipped(arguments.Consumer, Substitute.For<IBrokerMessageIdentifier>()),
        [nameof(IntegrationLoggerExtensions.LogIncompleteChunkedMessageDiscardError)] =
            (logger, arguments) => logger.LogIncompleteChunkedMessageDiscardError(arguments.InboundEnvelope, new InvalidOperationException())
    };

    private readonly LoggerSubstitute<IntegrationLoggerExtensionsTests> _loggerSubstitute;

    private readonly ISilverbackLogger<IntegrationLoggerExtensionsTests> _silverbackLogger;

    public IntegrationLoggerExtensionsTests()
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services => services
            .AddLoggerSubstitute(LogLevel.Trace)
            .AddSilverback()
            .WithConnectionToMessageBroker());

        _loggerSubstitute =
            (LoggerSubstitute<IntegrationLoggerExtensionsTests>)serviceProvider
                .GetRequiredService<ILogger<IntegrationLoggerExtensionsTests>>();

        _silverbackLogger = serviceProvider
            .GetRequiredService<ISilverbackLogger<IntegrationLoggerExtensionsTests>>();
    }

    public static TheoryData<string> GuardedLogMethods => [.. GuardedLogCalls.Keys];

    [Fact]
    public void LogProcessing_ShouldLog()
    {
        InboundEnvelope envelope = new(
            Stream.Null,
            null,
            TestConsumerEndpoint.GetDefault(),
            Substitute.For<IConsumer>(),
            new TestOffset("a", "42"));

        _silverbackLogger.LogProcessing(envelope);

        _loggerSubstitute.Received(
            LogLevel.Information,
            null,
            "Processing consumed message | EndpointName: test, BrokerMessageId: 42",
            1001);
    }

    [Fact]
    public void LogProcessingError_ShouldLog()
    {
        InboundEnvelope envelope = new(
            Stream.Null,
            null,
            TestConsumerEndpoint.GetDefault(),
            Substitute.For<IConsumer>(),
            new TestOffset("a", "42"));

        _silverbackLogger.LogProcessingError(envelope, new InvalidDataException());

        _loggerSubstitute.Received(
            LogLevel.Error,
            typeof(InvalidDataException),
            "Error occurred processing consumed message | EndpointName: test, BrokerMessageId: 42",
            1002);
    }

    [Fact]
    public void LogProcessingFatalError_ShouldLog()
    {
        InboundEnvelope envelope = new(
            Stream.Null,
            null,
            TestConsumerEndpoint.GetDefault(),
            Substitute.For<IConsumer>(),
            new TestOffset("a", "42"));

        _silverbackLogger.LogProcessingFatalError(envelope, new InvalidCastException());

        _loggerSubstitute.Received(
            LogLevel.Critical,
            typeof(InvalidCastException),
            "Fatal error occurred processing consumed message; the client will be disconnected, unless the consumer was already stopped | EndpointName: test, BrokerMessageId: 42",
            1003);
    }

    [Fact]
    public void LogConsumerFatalError_ShouldLog()
    {
        _silverbackLogger.LogConsumerFatalError(new TestConsumer(), new InvalidCastException());

        _loggerSubstitute.Received(
            LogLevel.Critical,
            typeof(InvalidCastException),
            "Fatal error occurred processing consumed message; the client will be disconnected, unless the consumer was already stopped | ConsumerName: consumer1",
            1004);
    }

    [Fact]
    public void LogProduced_ShouldLog()
    {
        OutboundEnvelope envelope = new(
            null,
            null,
            new TestProducerEndpointConfiguration("test1"),
            Substitute.For<IProducer>(),
            null,
            new TestOffset("a", "42"));

        _silverbackLogger.LogProduced(envelope);

        _loggerSubstitute.Received(
            LogLevel.Information,
            null,
            "Message produced | EndpointName: test1, BrokerMessageId: 42",
            1005);
    }

    [Fact]
    public void LogProduceError_ShouldLogEnvelope()
    {
        OutboundEnvelope envelope = new(
            null,
            null,
            new TestProducerEndpointConfiguration("test1"),
            Substitute.For<IProducer>());

        _silverbackLogger.LogProduceError(envelope, new InvalidDataException());

        _loggerSubstitute.Received(
            LogLevel.Warning,
            typeof(InvalidDataException),
            "Error occurred producing message | EndpointName: test1",
            1006);
    }

    [Fact]
    public void LogOutboundMessageFiltered_ShouldLog()
    {
        OutboundEnvelope envelope = new(
            null,
            null,
            new TestProducerEndpointConfiguration("test1"),
            Substitute.For<IProducer>());

        _silverbackLogger.LogOutboundMessageFiltered(envelope);

        _loggerSubstitute.Received(
            LogLevel.Debug,
            null,
            "Message filtered | EndpointName: test1",
            1007);
    }

    [Fact]
    public void LogInboundMessageFiltered_ShouldLog()
    {
        InboundEnvelope envelope = new(
            Stream.Null,
            null,
            TestConsumerEndpoint.GetDefault(),
            Substitute.For<IConsumer>(),
            new TestOffset("a", "42"));

        _silverbackLogger.LogInboundMessageFiltered(envelope);

        _loggerSubstitute.Received(
            LogLevel.Information,
            null,
            "Message filtered | EndpointName: test, BrokerMessageId: 42",
            1008);
    }

    [Fact]
    public void LogMessageAddedToSequence_ShouldLog()
    {
        InboundEnvelope envelope = new(
            Stream.Null,
            null,
            TestConsumerEndpoint.GetDefault(),
            Substitute.For<IConsumer>(),
            new TestOffset("a", "42"));

        _silverbackLogger.LogMessageAddedToSequence(envelope, new FakeSequence());

        _loggerSubstitute.Received(
            LogLevel.Debug,
            null,
            "Message 42 added to FakeSequence fake1 | Length: 3",
            1011);
    }

    [Fact]
    public void LogSequenceStarted_ShouldLog()
    {
        _silverbackLogger.LogSequenceStarted(new FakeSequence());

        _loggerSubstitute.Received(LogLevel.Debug, null, "Started new FakeSequence fake1", 1012);
    }

    [Fact]
    public void LogSequenceCompleted_ShouldLog()
    {
        _silverbackLogger.LogSequenceCompleted(new FakeSequence());

        _loggerSubstitute.Received(LogLevel.Debug, null, "FakeSequence fake1 completed | Length: 3", 1013);
    }

    [Fact]
    public void LogSequenceAborted_ShouldLog()
    {
        _silverbackLogger.LogSequenceAborted(new FakeSequence(), SequenceAbortReason.ConsumerAborted);

        _loggerSubstitute.Received(
            LogLevel.Debug,
            null,
            "FakeSequence fake1 processing has been aborted | Length: 3, Reason: ConsumerAborted",
            1014);
    }

    [Fact]
    public void LogSequenceProcessingError_ShouldLog()
    {
        _silverbackLogger.LogSequenceProcessingError(new FakeSequence(), new InvalidDataException());

        _loggerSubstitute.Received(
            LogLevel.Error,
            typeof(InvalidDataException),
            "Error occurred processing FakeSequence fake1 | Length: 3",
            1015);
    }

    [Fact]
    public void LogIncompleteSequenceAborted_ShouldLog()
    {
        _silverbackLogger.LogIncompleteSequenceAborted(new FakeSequence());

        _loggerSubstitute.Received(
            LogLevel.Warning,
            null,
            "Aborted incomplete FakeSequence fake1 | Length: 3",
            1016);
    }

    [Fact]
    public void LogIncompleteSequenceSkipped_ShouldLog()
    {
        _silverbackLogger.LogIncompleteSequenceSkipped(new IncompleteSequence("fake1", ConsumerPipelineContextHelper.CreateSubstitute()));

        _loggerSubstitute.Received(
            LogLevel.Warning,
            null,
            "Skipped incomplete sequence fake1 (missing first message)",
            1017);
    }

    [Fact]
    public void LogSequenceTimeoutError_ShouldLog()
    {
        _silverbackLogger.LogSequenceTimeoutError(new FakeSequence(), new TimeoutException());

        _loggerSubstitute.Received(
            LogLevel.Warning,
            typeof(TimeoutException),
            "Error occurred executing timeout for FakeSequence fake1",
            1018);
    }

    [Fact]
    public void LogSequenceDisposeError_ShouldLog()
    {
        _silverbackLogger.LogSequenceDisposeError(new FakeSequence(), new InvalidOperationException());

        _loggerSubstitute.Received(
            LogLevel.Error,
            typeof(InvalidOperationException),
            "Error occurred disposing FakeSequence fake1",
            1019);
    }

    [Fact]
    public void LogBrokerClientsInitializationError_ShouldLog()
    {
        _silverbackLogger.LogBrokerClientsInitializationError(new AuthenticationException());

        _loggerSubstitute.Received(
            LogLevel.Error,
            typeof(AuthenticationException),
            "Error occurred initializing broker clients",
            1021);
    }

    [Fact]
    public void LogBrokerClientInitializing_ShouldLog()
    {
        _silverbackLogger.LogBrokerClientInitializing(new TestClient());

        _loggerSubstitute.Received(LogLevel.Debug, null, "TestClient initializing | ClientName: client1", 1022);
    }

    [Fact]
    public void LogBrokerClientInitialized_ShouldLog()
    {
        _silverbackLogger.LogBrokerClientInitialized(new TestClient());

        _loggerSubstitute.Received(LogLevel.Debug, null, "TestClient initialized | ClientName: client1", 1023);
    }

    [Fact]
    public void LogBrokerClientDisconnecting_ShouldLog()
    {
        _silverbackLogger.LogBrokerClientDisconnecting(new TestClient());

        _loggerSubstitute.Received(LogLevel.Debug, null, "TestClient disconnecting | ClientName: client1", 1024);
    }

    [Fact]
    public void LogBrokerClientDisconnected_ShouldLog()
    {
        _silverbackLogger.LogBrokerClientDisconnected(new TestClient());

        _loggerSubstitute.Received(LogLevel.Information, null, "TestClient disconnected | ClientName: client1", 1025);
    }

    [Fact]
    public void LogBrokerClientInitializeError_ShouldLog()
    {
        _silverbackLogger.LogBrokerClientInitializeError(new TestClient(), new ArgumentNullException());

        _loggerSubstitute.Received(
            LogLevel.Error,
            typeof(ArgumentNullException),
            "Error occurred initializing TestClient | ClientName: client1",
            1026);
    }

    [Fact]
    public void LogBrokerClientDisconnectError_ShouldLog()
    {
        _silverbackLogger.LogBrokerClientDisconnectError(new TestClient(), new ArgumentNullException());

        _loggerSubstitute.Received(
            LogLevel.Error,
            typeof(ArgumentNullException),
            "Error occurred disconnecting TestClient | ClientName: client1",
            1027);
    }

    [Fact]
    public void LogBrokerClientReconnectError_ShouldLog()
    {
        _silverbackLogger.LogBrokerClientReconnectError(new TestClient(), TimeSpan.FromMilliseconds(42), new ArgumentNullException());

        _loggerSubstitute.Received(
            LogLevel.Warning,
            typeof(ArgumentNullException),
            "Failed to reconnect TestClient; retry in 42 ms | ClientName: client1",
            1028);
    }

    [Fact]
    public void LogConsumerStartError_ShouldLog()
    {
        _silverbackLogger.LogConsumerStartError(new TestConsumer(), new InvalidCastException());

        _loggerSubstitute.Received(
            LogLevel.Error,
            typeof(InvalidCastException),
            "Error occurred (re)starting TestConsumer | ConsumerName: consumer1",
            1031);
    }

    [Fact]
    public void LogConsumerStopError_ShouldLog()
    {
        _silverbackLogger.LogConsumerStopError(new TestConsumer(), new InvalidCastException());

        _loggerSubstitute.Received(
            LogLevel.Error,
            typeof(InvalidCastException),
            "Error occurred stopping TestConsumer | ConsumerName: consumer1",
            1032);
    }

    [Fact]
    public void LogConsumerCommitError_ShouldLog()
    {
        _silverbackLogger.LogConsumerCommitError(
            new TestConsumer(),
            [
                new TestOffset("a", "42"),
                new TestOffset("b", "13")
            ],
            new TimeoutException());

        _loggerSubstitute.Received(
            LogLevel.Error,
            typeof(TimeoutException),
            "TestConsumer commit failed | ConsumerName: consumer1, BrokerMessageId: a@42, b@13",
            1033);
    }

    [Fact]
    public void LogConsumerRollbackError_ShouldLog()
    {
        _silverbackLogger.LogConsumerRollbackError(
            new TestConsumer(),
            [
                new TestOffset("a", "42"),
                new TestOffset("b", "13")
            ],
            new TimeoutException());

        _loggerSubstitute.Received(
            LogLevel.Error,
            typeof(TimeoutException),
            "TestConsumer rollback failed | ConsumerName: consumer1, BrokerMessageId: a@42, b@13",
            1034);
    }

    [Fact]
    public void LogBrokerClientCreated_ShouldLog()
    {
        _silverbackLogger.LogBrokerClientCreated(new TestClient());

        _loggerSubstitute.Received(
            LogLevel.Debug,
            null,
            "Created TestClient | ClientName: client1",
            1041);
    }

    [Fact]
    public void LogConsumerCreated_ShouldLog()
    {
        _silverbackLogger.LogConsumerCreated(new TestConsumer());

        _loggerSubstitute.Received(
            LogLevel.Debug,
            null,
            "Created TestConsumer | ConsumerName: consumer1",
            1042);
    }

    [Fact]
    public void LogProducerCreated_ShouldLog()
    {
        _silverbackLogger.LogProducerCreated(new TestProducer());

        _loggerSubstitute.Received(
            LogLevel.Debug,
            null,
            "Created TestProducer | ProducerName: producer1",
            1043);
    }

    [Fact]
    public void LogRetryProcessing_ShouldLog()
    {
        InboundEnvelope envelope = new(
            Stream.Null,
            null,
            TestConsumerEndpoint.GetDefault(),
            Substitute.For<IConsumer>(),
            new TestOffset("a", "42"));

        _silverbackLogger.LogRetryProcessing(envelope);

        _loggerSubstitute.Received(
            LogLevel.Information,
            null,
            "The message(s) will be processed again | EndpointName: test, BrokerMessageId: 42",
            1051);
    }

    [Fact]
    public void LogMessageMoved_ShouldLog()
    {
        InboundEnvelope envelope = new(
            Stream.Null,
            null,
            TestConsumerEndpoint.GetDefault(),
            Substitute.For<IConsumer>(),
            new TestOffset("a", "42"));

        TestProducerEndpointConfiguration destinationEndpointConfiguration = new("dest");

        _silverbackLogger.LogMessageMoved(envelope, destinationEndpointConfiguration);

        _loggerSubstitute.Received(
            LogLevel.Information,
            null,
            "The message will be moved to dest | EndpointName: test, BrokerMessageId: 42",
            1052);
    }

    [Fact]
    public void LogMessageSkipped_ShouldLog()
    {
        InboundEnvelope envelope = new(
            Stream.Null,
            null,
            TestConsumerEndpoint.GetDefault(),
            Substitute.For<IConsumer>(),
            new TestOffset("a", "42"));

        _silverbackLogger.LogMessageSkipped(envelope);

        _loggerSubstitute.Received(
            LogLevel.Information,
            null,
            "The message(s) will be skipped | EndpointName: test, BrokerMessageId: 42",
            1053);
    }

    [Fact]
    public void LogCannotMoveSequence_ShouldLog()
    {
        InboundEnvelope envelope = new(
            Stream.Null,
            null,
            TestConsumerEndpoint.GetDefault(),
            Substitute.For<IConsumer>(),
            new TestOffset("a", "42"));

        _silverbackLogger.LogCannotMoveSequence(envelope, new FakeSequence());

        _loggerSubstitute.Received(
            LogLevel.Warning,
            null,
            "The message belongs to a FakeSequence and cannot be moved | EndpointName: test, BrokerMessageId: 42",
            1054);
    }

    [Fact]
    public void LogRollbackToRetryFailed_ShouldLog()
    {
        InboundEnvelope envelope = new(
            Stream.Null,
            null,
            TestConsumerEndpoint.GetDefault(),
            Substitute.For<IConsumer>(),
            new TestOffset("a", "42"));

        _silverbackLogger.LogRollbackToRetryFailed(envelope, new InvalidOperationException());

        _loggerSubstitute.Received(
            LogLevel.Warning,
            typeof(InvalidOperationException),
            "Error occurred rolling back, retry error policy cannot be applied; the consumer will be reconnected | EndpointName: test, BrokerMessageId: 42",
            1061);
    }

    [Fact]
    public void LogRollbackToSkipFailed_ShouldLog()
    {
        InboundEnvelope envelope = new(
            Stream.Null,
            null,
            TestConsumerEndpoint.GetDefault(),
            Substitute.For<IConsumer>(),
            new TestOffset("a", "42"));

        _silverbackLogger.LogRollbackToSkipFailed(envelope, new InvalidOperationException());

        _loggerSubstitute.Received(
            LogLevel.Warning,
            typeof(InvalidOperationException),
            "Error occurred rolling back transaction or committing offset, skip error policy cannot be applied; the consumer will be reconnected | EndpointName: test, BrokerMessageId: 42",
            1062);
    }

    [Fact]
    public void LogRollbackAfterFailureFailed_ShouldLog()
    {
        InboundEnvelope envelope = new(
            Stream.Null,
            null,
            TestConsumerEndpoint.GetDefault(),
            Substitute.For<IConsumer>(),
            new TestOffset("a", "42"));

        _silverbackLogger.LogRollbackAfterFailureFailed(envelope, new InvalidOperationException());

        _loggerSubstitute.Received(
            LogLevel.Warning,
            typeof(InvalidOperationException),
            "Error occurred rolling back the transaction after the processing failed; the consumer will be stopped | EndpointName: test, BrokerMessageId: 42",
            1063);
    }

    [Fact]
    public void LogStoringIntoOutbox_ShouldLog()
    {
        OutboundEnvelope envelope = new(
            null,
            null,
            new TestProducerEndpointConfiguration("test1"),
            Substitute.For<IProducer>());

        _silverbackLogger.LogStoringIntoOutbox(envelope);

        _loggerSubstitute.Received(
            LogLevel.Debug,
            null,
            "Storing message into outbox | EndpointName: test1",
            1071);
    }

    [Fact]
    public void LogReadingMessagesFromOutbox_ShouldLog()
    {
        _silverbackLogger.LogReadingMessagesFromOutbox(42);

        _loggerSubstitute.Received(
            LogLevel.Trace,
            null,
            "Reading batch of 42 messages from outbox",
            1072);
    }

    [Fact]
    public void LogOutboxEmpty_ShouldLog()
    {
        _silverbackLogger.LogOutboxEmpty();

        _loggerSubstitute.Received(LogLevel.Trace, null, "Outbox empty", 1073);
    }

    [Fact]
    public void LogProcessingOutboxStoredMessage_ShouldLog()
    {
        _silverbackLogger.LogProcessingOutboxStoredMessage(13);

        _loggerSubstitute.Received(LogLevel.Debug, null, "Processing outbox message 13", 1074);
    }

    [Fact]
    public void LogErrorProducingOutboxStoredMessage_ShouldLog()
    {
        _silverbackLogger.LogErrorProducingOutboxStoredMessage(
            new OutboxMessage(null, null, "test"),
            new ArithmeticException());

        _loggerSubstitute.Received(
            LogLevel.Error,
            typeof(ArithmeticException),
            "Failed to produce message from outbox | EndpointName: test",
            1075);
    }

    [Fact]
    public void LogErrorProcessingOutbox_ShouldLog()
    {
        _silverbackLogger.LogErrorProcessingOutbox(new InvalidCredentialException());

        _loggerSubstitute.Received(
            LogLevel.Error,
            typeof(InvalidCredentialException),
            "Error occurred processing outbox",
            1076);
    }

    [Fact]
    public void LogInvalidMessageProduced_ShouldLog()
    {
        OutboundEnvelope envelope = new(
            null,
            null,
            new TestProducerEndpointConfiguration("test1"),
            Substitute.For<IProducer>());

        _silverbackLogger.LogInvalidMessageProduced(envelope, "[error messages]");

        _loggerSubstitute.Received(
            LogLevel.Warning,
            null,
            "Invalid message produced: [error messages] | EndpointName: test1",
            1081);
    }

    [Fact]
    public void LogInvalidMessageConsumed_ShouldLog()
    {
        InboundEnvelope envelope = new(
            Stream.Null,
            null,
            TestConsumerEndpoint.GetDefault(),
            Substitute.For<IConsumer>(),
            new TestOffset("a", "42"));

        _silverbackLogger.LogInvalidMessageConsumed(envelope, "[error messages]");

        _loggerSubstitute.Received(
            LogLevel.Warning,
            null,
            "Invalid message consumed: [error messages] | EndpointName: test, BrokerMessageId: 42",
            1082);
    }

    [Fact]
    public void LogIncompleteChunkedMessageSkipped_ShouldLog()
    {
        InboundEnvelope envelope = new(
            Stream.Null,
            null,
            TestConsumerEndpoint.GetDefault(),
            Substitute.For<IConsumer>(),
            new TestOffset("a", "42"));

        _silverbackLogger.LogIncompleteChunkedMessageSkipped(envelope, 3);

        _loggerSubstitute.Received(
            LogLevel.Warning,
            null,
            "Skipped incomplete chunked message | LastChunkIndex: 3, EndpointName: test, BrokerMessageId: 42",
            1083);
    }

    [Fact]
    public void LogDroppedMessageSkipped_ShouldLog()
    {
        IConsumer consumer = Substitute.For<IConsumer>();
        consumer.DisplayName.Returns("consumer1");

        _silverbackLogger.LogDroppedMessageSkipped(consumer, new TestOffset("a", "42"));

        _loggerSubstitute.Received(
            LogLevel.Warning,
            null,
            "Skipped message dropped by a behavior | ConsumerName: consumer1, BrokerMessageId: 42",
            1086);
    }

    [Fact]
    public void LogStrayChunkSkipped_ShouldLog()
    {
        InboundEnvelope envelope = new(
            Stream.Null,
            null,
            TestConsumerEndpoint.GetDefault(),
            Substitute.For<IConsumer>(),
            new TestOffset("a", "42"));

        _silverbackLogger.LogStrayChunkSkipped(envelope, 3);

        _loggerSubstitute.Received(
            LogLevel.Warning,
            null,
            "Skipped chunk not belonging to any message being received | ChunkIndex: 3, EndpointName: test, BrokerMessageId: 42",
            1084);
    }

    [Fact]
    public void LogIncompleteChunkedMessageDiscardError_ShouldLog()
    {
        InboundEnvelope envelope = new(
            Stream.Null,
            null,
            TestConsumerEndpoint.GetDefault(),
            Substitute.For<IConsumer>(),
            new TestOffset("a", "42"));

        _silverbackLogger.LogIncompleteChunkedMessageDiscardError(envelope, new InvalidOperationException());

        _loggerSubstitute.Received(
            LogLevel.Error,
            typeof(InvalidOperationException),
            "Error occurred discarding incomplete chunked message | EndpointName: test, BrokerMessageId: 42",
            1085);
    }

    [Fact]
    public void LogInvalidEndpointConfiguration_ShouldLog()
    {
        _silverbackLogger.LogInvalidEndpointConfiguration(TestProducerEndpointConfiguration.GetDefault(), new BrokerConfigurationException());

        _loggerSubstitute.Received(
            LogLevel.Critical,
            typeof(BrokerConfigurationException),
            "Invalid configuration for endpoint test",
            1101);
    }

    [Fact]
    public void LogEndpointConfiguratorError_ShouldLog()
    {
        _silverbackLogger.LogEndpointConfiguratorError(
            new TestBrokerClientsConfigurator(),
            new BrokerConfigurationException());

        _loggerSubstitute.Received(
            LogLevel.Critical,
            typeof(BrokerConfigurationException),
            "Error occurred configuring endpoints | Configurator: TestBrokerClientsConfigurator",
            1102);
    }

    [Fact]
    public void LogCallbackError_ShouldLog()
    {
        _silverbackLogger.LogCallbackError(new InvalidCredentialException());

        _loggerSubstitute.Received(
            LogLevel.Error,
            typeof(InvalidCredentialException),
            "Error occurred invoking callback handlers",
            1103);
    }

    [Fact]
    public void LogClientsConnectedCallbackCanceled_ShouldLog()
    {
        _silverbackLogger.LogClientsConnectedCallbackCanceled(new OperationCanceledException());

        _loggerSubstitute.Received(
            LogLevel.Information,
            typeof(OperationCanceledException),
            "Clients connected callback canceled because the application is stopping",
            1105);
    }

    [Fact]
    public void LogEndpointBuilderError_ShouldLog()
    {
        _silverbackLogger.LogEndpointBuilderError("test", new BrokerConfigurationException());

        _loggerSubstitute.Received(
            LogLevel.Critical,
            typeof(BrokerConfigurationException),
            "Failed to configure endpoint test",
            1104);
    }

    [Theory]
    [MemberData(nameof(GuardedLogMethods))]
    public void GuardedLogMethod_ShouldNotEvaluateArguments_WhenLogEventIsDisabled(string methodName)
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services => services
            .AddLoggerSubstitute(LogLevel.None)
            .AddSilverback()
            .WithConnectionToMessageBroker());
        ISilverbackLogger silverbackLogger = serviceProvider.GetRequiredService<ISilverbackLogger<IntegrationLoggerExtensionsTests>>();
        LogArguments arguments = new();

        GuardedLogCalls[methodName].Invoke(silverbackLogger, arguments);

        arguments.InboundEnvelope.ReceivedCalls().ShouldBeEmpty();
        arguments.OutboundEnvelope.ReceivedCalls().ShouldBeEmpty();
        arguments.Sequence.ReceivedCalls().ShouldBeEmpty();
        arguments.Consumer.ReceivedCalls().ShouldBeEmpty();
        arguments.Identifiers.ReceivedCalls().ShouldBeEmpty();
    }

    [Fact]
    public void LoggerMessages_ShouldMatchLogEvents() =>
        LoggerMessagesAssert.ShouldMatchLogEvents(typeof(IntegrationLoggerExtensions), typeof(IntegrationLogEvents), IntegrationLogEvents.Tracing);

    private sealed class LogArguments
    {
        public IInboundEnvelope InboundEnvelope { get; } = Substitute.For<IInboundEnvelope>();

        public IOutboundEnvelope OutboundEnvelope { get; } = Substitute.For<IOutboundEnvelope>();

        public ISequence Sequence { get; } = Substitute.For<ISequence>();

        public IConsumer Consumer { get; } = Substitute.For<IConsumer>();

        public IReadOnlyCollection<IBrokerMessageIdentifier> Identifiers { get; } = Substitute.For<IReadOnlyCollection<IBrokerMessageIdentifier>>();
    }

    private class TestBrokerClientsConfigurator : IBrokerClientsConfigurator
    {
        public void Configure(BrokerClientsConfigurationBuilder builder) => throw new NotSupportedException();
    }

    private class TestClient : IBrokerClient
    {
        public string Name => "client1-name";

        public string DisplayName => "client1";

        public AsyncEvent<BrokerClient> Initializing { get; } = new();

        public AsyncEvent<BrokerClient> Initialized { get; } = new();

        public AsyncEvent<BrokerClient> Disconnecting { get; } = new();

        public AsyncEvent<BrokerClient> Disconnected { get; } = new();

        public ClientStatus Status => ClientStatus.Initializing;

        public void Dispose() => throw new NotSupportedException();

        public ValueTask DisposeAsync() => throw new NotSupportedException();

        public ValueTask ConnectAsync() => throw new NotSupportedException();

        public ValueTask DisconnectAsync() => throw new NotSupportedException();

        public ValueTask ReconnectAsync() => throw new NotSupportedException();
    }

    private class TestConsumer : IConsumer
    {
        public string Name => "consumer1-name";

        public string DisplayName => "consumer1";

        public IBrokerClient Client { get; } = new TestClient();

        public IReadOnlyCollection<ConsumerEndpointConfiguration> EndpointsConfiguration { get; } = [];

        public IConsumerStatusInfo StatusInfo { get; } = new ConsumerStatusInfo(TimeProvider.System);

        public ValueTask TriggerReconnectAsync() => throw new NotSupportedException();

        public ValueTask StartAsync() => throw new NotSupportedException();

        public ValueTask StopAsync(bool waitUntilStopped = true) => throw new NotSupportedException();

        public ValueTask CommitAsync(IBrokerMessageIdentifier brokerMessageIdentifier) => throw new NotSupportedException();

        public ValueTask CommitAsync(IReadOnlyCollection<IBrokerMessageIdentifier> brokerMessageIdentifiers) => throw new NotSupportedException();

        public ValueTask RollbackAsync(IBrokerMessageIdentifier brokerMessageIdentifier) => throw new NotSupportedException();

        public ValueTask RollbackAsync(IReadOnlyCollection<IBrokerMessageIdentifier> brokerMessageIdentifiers) => throw new NotSupportedException();

        public int IncrementFailedAttempts(IInboundEnvelope envelope) => throw new NotSupportedException();
    }

    private class TestProducer : IProducer
    {
        public string Name => "producer1-name";

        public string DisplayName => "producer1";

        public ProducerEndpointConfiguration EndpointConfiguration { get; } = TestProducerEndpointConfiguration.GetDefault();

        public IBrokerMessageIdentifier Produce(object? message, IReadOnlyCollection<MessageHeader>? headers = null) => throw new NotSupportedException();

        public IBrokerMessageIdentifier Produce(IOutboundEnvelope envelope) => throw new NotSupportedException();

        public void Produce(object? message, IReadOnlyCollection<MessageHeader>? headers, Action<IBrokerMessageIdentifier?> onSuccess, Action<Exception> onError) => throw new NotSupportedException();

        public void Produce<TState>(object? message, IReadOnlyCollection<MessageHeader>? headers, Action<IBrokerMessageIdentifier?, TState> onSuccess, Action<Exception, TState> onError, TState state) => throw new NotSupportedException();

        public void Produce(IOutboundEnvelope envelope, Action<IBrokerMessageIdentifier?> onSuccess, Action<Exception> onError) => throw new NotSupportedException();

        public void Produce<TState>(IOutboundEnvelope envelope, Action<IBrokerMessageIdentifier?, TState> onSuccess, Action<Exception, TState> onError, TState state) => throw new NotSupportedException();

        public IBrokerMessageIdentifier RawProduce(byte[]? messageContent, IReadOnlyCollection<MessageHeader>? headers = null) => throw new NotSupportedException();

        public IBrokerMessageIdentifier RawProduce(Stream? messageStream, IReadOnlyCollection<MessageHeader>? headers = null) => throw new NotSupportedException();

        public void RawProduce(byte[]? messageContent, IReadOnlyCollection<MessageHeader>? headers, Action<IBrokerMessageIdentifier?> onSuccess, Action<Exception> onError) => throw new NotSupportedException();

        public void RawProduce<TState>(byte[]? messageContent, IReadOnlyCollection<MessageHeader>? headers, Action<IBrokerMessageIdentifier?, TState> onSuccess, Action<Exception, TState> onError, TState state) => throw new NotSupportedException();

        public void RawProduce(Stream? messageStream, IReadOnlyCollection<MessageHeader>? headers, Action<IBrokerMessageIdentifier?> onSuccess, Action<Exception> onError) => throw new NotSupportedException();

        public void RawProduce<TState>(Stream? messageStream, IReadOnlyCollection<MessageHeader>? headers, Action<IBrokerMessageIdentifier?, TState> onSuccess, Action<Exception, TState> onError, TState state) => throw new NotSupportedException();

        public ValueTask<IBrokerMessageIdentifier?> ProduceAsync(object? message, IReadOnlyCollection<MessageHeader>? headers = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public ValueTask<IBrokerMessageIdentifier?> ProduceAsync(IOutboundEnvelope envelope, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public ValueTask<IBrokerMessageIdentifier?> RawProduceAsync(byte[]? messageContent, IReadOnlyCollection<MessageHeader>? headers = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public ValueTask<IBrokerMessageIdentifier?> RawProduceAsync(Stream? messageStream, IReadOnlyCollection<MessageHeader>? headers = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
