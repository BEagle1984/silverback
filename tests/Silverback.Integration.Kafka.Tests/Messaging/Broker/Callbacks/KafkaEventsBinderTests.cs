// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Confluent.Kafka;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.Extensions;
using Shouldly;
using Silverback.Collections;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Messaging.Broker.Kafka;
using Silverback.Messaging.Configuration.Kafka;
using Silverback.Messaging.Consuming.KafkaOffsetStore;
using Silverback.Messaging.Producing.EndpointResolvers;
using Silverback.Tests.Logging;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Messaging.Broker.Callbacks;

public class KafkaEventsBinderTests
{
    private const string StatisticsJson = """{ "name": "client1" }""";

    private static readonly LogEvent[] ProducerLogEvents =
    [
        KafkaLogEvents.ConfluentProducerLogCritical,
        KafkaLogEvents.ConfluentProducerLogError,
        KafkaLogEvents.ConfluentProducerLogWarning,
        KafkaLogEvents.ConfluentProducerLogInformation,
        KafkaLogEvents.ConfluentProducerLogDebug
    ];

    private static readonly LogEvent[] ConsumerLogEvents =
    [
        KafkaLogEvents.ConfluentConsumerLogCritical,
        KafkaLogEvents.ConfluentConsumerLogError,
        KafkaLogEvents.ConfluentConsumerLogWarning,
        KafkaLogEvents.ConfluentConsumerLogInformation,
        KafkaLogEvents.ConfluentConsumerLogDebug
    ];

    private readonly LoggerSubstitute<KafkaEventsBinderTests> _loggerSubstitute = new(LogLevel.Trace);

    private readonly ISilverbackLogger _logger;

    private readonly IBrokerClientCallbacksInvoker _callbacksInvoker = Substitute.For<IBrokerClientCallbacksInvoker>();

    public KafkaEventsBinderTests()
    {
        _logger = new SilverbackLogger<KafkaEventsBinderTests>(new MappedLevelsLogger<KafkaEventsBinderTests>([], _loggerSubstitute));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void ConsumerLogHandler_ShouldLogOnlyIfNoCallbackHandledTheLog(bool firstHandled, bool secondHandled)
    {
        IKafkaConsumerLogCallback firstCallback = Substitute.For<IKafkaConsumerLogCallback>();
        IKafkaConsumerLogCallback secondCallback = Substitute.For<IKafkaConsumerLogCallback>();
        firstCallback.When(callback => callback.OnConsumerLog(Arg.Any<KafkaConsumerLogCallbackContext>()))
            .Do(call => call.Arg<KafkaConsumerLogCallbackContext>().Handled |= firstHandled);
        secondCallback.When(callback => callback.OnConsumerLog(Arg.Any<KafkaConsumerLogCallbackContext>()))
            .Do(call => call.Arg<KafkaConsumerLogCallbackContext>().Handled |= secondHandled);
        SetupCallbacks(firstCallback, secondCallback);

        IConfluentConsumerWrapper consumerWrapper = GetConsumerWrapper();
        IConfluentConsumerBuilder builder = GetConsumerBuilder();
        Action<IConsumer<byte[]?, byte[]?>, LogMessage>? logHandler = null;
        builder.When(consumerBuilder => consumerBuilder.SetLogHandler(Arg.Any<Action<IConsumer<byte[]?, byte[]?>, LogMessage>>()))
            .Do(call => logHandler = call.Arg<Action<IConsumer<byte[]?, byte[]?>, LogMessage>>());

        builder.SetEventsHandlers(consumerWrapper, _callbacksInvoker, _logger);

        LogMessage logMessage = GetLogMessage();
        logHandler.ShouldNotBeNull().Invoke(Substitute.For<IConsumer<byte[]?, byte[]?>>(), logMessage);

        firstCallback.Received(1).OnConsumerLog(Arg.Is<KafkaConsumerLogCallbackContext>(context =>
            context.LogMessage == logMessage && context.Consumer == consumerWrapper.Consumer));
        secondCallback.Received(1).OnConsumerLog(Arg.Is<KafkaConsumerLogCallbackContext>(context =>
            context.LogMessage == logMessage && context.Consumer == consumerWrapper.Consumer));
        AssertLogged(firstHandled || secondHandled, KafkaLogEvents.ConfluentConsumerLogWarning);
    }

    [Theory]
    [InlineData(SyslogLevel.Emergency, nameof(KafkaLogEvents.ConfluentConsumerLogCritical))]
    [InlineData(SyslogLevel.Alert, nameof(KafkaLogEvents.ConfluentConsumerLogCritical))]
    [InlineData(SyslogLevel.Critical, nameof(KafkaLogEvents.ConfluentConsumerLogCritical))]
    [InlineData(SyslogLevel.Error, nameof(KafkaLogEvents.ConfluentConsumerLogError))]
    [InlineData(SyslogLevel.Warning, nameof(KafkaLogEvents.ConfluentConsumerLogWarning))]
    [InlineData(SyslogLevel.Notice, nameof(KafkaLogEvents.ConfluentConsumerLogInformation))]
    [InlineData(SyslogLevel.Info, nameof(KafkaLogEvents.ConfluentConsumerLogInformation))]
    [InlineData(SyslogLevel.Debug, nameof(KafkaLogEvents.ConfluentConsumerLogDebug))]
    public void ConsumerLogHandler_ShouldLogWithMappedLevel(SyslogLevel syslogLevel, string expectedLogEventName)
    {
        IConfluentConsumerBuilder builder = GetConsumerBuilder();
        builder.SetEventsHandlers(GetConsumerWrapper(), _callbacksInvoker, _logger);
        Action<IConsumer<byte[]?, byte[]?>, LogMessage> logHandler = GetRegisteredHandler<Action<IConsumer<byte[]?, byte[]?>, LogMessage>>(builder);

        logHandler.Invoke(Substitute.For<IConsumer<byte[]?, byte[]?>>(), new LogMessage("rdkafka", syslogLevel, "TEST", "test message"));

        AssertLoggedOnly(GetLogEvent(expectedLogEventName), ConsumerLogEvents);
        _loggerSubstitute.Received(
            GetLogEvent(expectedLogEventName).Level,
            null,
            $"{syslogLevel} from Confluent.Kafka consumer: 'test message' | ConsumerName: consumer1");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void ConsumerErrorHandler_ShouldLogOnlyIfNoCallbackHandledTheError(bool firstHandled, bool secondHandled)
    {
        IKafkaConsumerErrorCallback firstCallback = Substitute.For<IKafkaConsumerErrorCallback>();
        IKafkaConsumerErrorCallback secondCallback = Substitute.For<IKafkaConsumerErrorCallback>();
        firstCallback.When(callback => callback.OnConsumerError(Arg.Any<KafkaConsumerErrorCallbackContext>()))
            .Do(call => call.Arg<KafkaConsumerErrorCallbackContext>().Handled |= firstHandled);
        secondCallback.When(callback => callback.OnConsumerError(Arg.Any<KafkaConsumerErrorCallbackContext>()))
            .Do(call => call.Arg<KafkaConsumerErrorCallbackContext>().Handled |= secondHandled);
        SetupCallbacks(firstCallback, secondCallback);

        IConfluentConsumerWrapper consumerWrapper = GetConsumerWrapper();
        IConfluentConsumerBuilder builder = GetConsumerBuilder();
        Action<IConsumer<byte[]?, byte[]?>, Error>? errorHandler = null;
        builder.When(consumerBuilder => consumerBuilder.SetErrorHandler(Arg.Any<Action<IConsumer<byte[]?, byte[]?>, Error>>()))
            .Do(call => errorHandler = call.Arg<Action<IConsumer<byte[]?, byte[]?>, Error>>());

        builder.SetEventsHandlers(consumerWrapper, _callbacksInvoker, _logger);

        Error error = new(ErrorCode.Local_Transport);
        errorHandler.ShouldNotBeNull().Invoke(Substitute.For<IConsumer<byte[]?, byte[]?>>(), error);

        firstCallback.Received(1).OnConsumerError(Arg.Is<KafkaConsumerErrorCallbackContext>(context =>
            context.Error == error && context.Consumer == consumerWrapper.Consumer));
        secondCallback.Received(1).OnConsumerError(Arg.Is<KafkaConsumerErrorCallbackContext>(context =>
            context.Error == error && context.Consumer == consumerWrapper.Consumer));
        AssertLogged(firstHandled || secondHandled, KafkaLogEvents.ConfluentConsumerError);
    }

    [Theory]
    [InlineData(ClientStatus.Initialized)]
    [InlineData(ClientStatus.Initializing)]
    public void ConsumerErrorHandler_ShouldLogFatalError_WhenErrorIsFatal(ClientStatus status)
    {
        IConfluentConsumerBuilder builder = GetConsumerBuilder();
        builder.SetEventsHandlers(GetConsumerWrapper(status: status), _callbacksInvoker, _logger);
        Action<IConsumer<byte[]?, byte[]?>, Error> errorHandler = GetRegisteredHandler<Action<IConsumer<byte[]?, byte[]?>, Error>>(builder);

        errorHandler.Invoke(Substitute.For<IConsumer<byte[]?, byte[]?>>(), new Error(ErrorCode.Local_Fatal, "fatal", true));

        AssertLoggedOnly(KafkaLogEvents.ConfluentConsumerFatalError, KafkaLogEvents.ConfluentConsumerError);
        _loggerSubstitute.Received(
            KafkaLogEvents.ConfluentConsumerFatalError.Level,
            null,
            $"Fatal error in Kafka consumer: 'fatal' ({(int)ErrorCode.Local_Fatal}) | ConsumerName: consumer1");
    }

    [Theory]
    [InlineData(ClientStatus.Disconnected)]
    [InlineData(ClientStatus.Disconnecting)]
    public void ConsumerErrorHandler_ShouldIgnoreError_WhenConsumerNotInitialized(ClientStatus status)
    {
        IKafkaConsumerErrorCallback callback = Substitute.For<IKafkaConsumerErrorCallback>();
        SetupCallbacks(callback);

        IConfluentConsumerBuilder builder = GetConsumerBuilder();
        builder.SetEventsHandlers(GetConsumerWrapper(status: status), _callbacksInvoker, _logger);
        Action<IConsumer<byte[]?, byte[]?>, Error> errorHandler = GetRegisteredHandler<Action<IConsumer<byte[]?, byte[]?>, Error>>(builder);

        errorHandler.Invoke(Substitute.For<IConsumer<byte[]?, byte[]?>>(), new Error(ErrorCode.Local_Fatal, "fatal", true));

        callback.DidNotReceive().OnConsumerError(Arg.Any<KafkaConsumerErrorCallbackContext>());
        AssertNotLogged(KafkaLogEvents.ConfluentConsumerFatalError, KafkaLogEvents.ConfluentConsumerError);
    }

    [Fact]
    public void ConsumerStatisticsHandler_ShouldLogAndInvokeCallbacks()
    {
        IKafkaConsumerStatisticsCallback callback = Substitute.For<IKafkaConsumerStatisticsCallback>();
        SetupCallbacks(callback);

        IConfluentConsumerWrapper consumerWrapper = GetConsumerWrapper();
        IConfluentConsumerBuilder builder = GetConsumerBuilder();
        builder.SetEventsHandlers(consumerWrapper, _callbacksInvoker, _logger);
        Action<IConsumer<byte[]?, byte[]?>, string> statisticsHandler = GetRegisteredHandler<Action<IConsumer<byte[]?, byte[]?>, string>>(builder);

        statisticsHandler.Invoke(Substitute.For<IConsumer<byte[]?, byte[]?>>(), StatisticsJson);

        callback.Received(1).OnConsumerStatistics(
            Arg.Is<KafkaConsumerStatisticsCallbackContext>(context =>
                context.Statistics != null &&
                context.Statistics.Name == "client1" &&
                context.RawStatistics == StatisticsJson &&
                context.Consumer == consumerWrapper.Consumer));
        _callbacksInvoker.Received(1).Invoke(Arg.Any<Action<IKafkaConsumerStatisticsCallback>>(), Arg.Any<IServiceProvider?>(), false);
        _loggerSubstitute.Received(
            KafkaLogEvents.ConsumerStatisticsReceived.Level,
            null,
            $"Kafka consumer statistics received: {StatisticsJson} | ConsumerName: consumer1",
            KafkaLogEvents.ConsumerStatisticsReceived.EventId.Id);
    }

    [Fact]
    public void PartitionsAssignedHandler_ShouldLogAndAssignWithUnsetOffsets_WhenNoCallbackSetsOffsets()
    {
        IKafkaPartitionsAssignedCallback callback = Substitute.For<IKafkaPartitionsAssignedCallback>();
        SetupCallbacks(callback);

        IConfluentConsumerWrapper consumerWrapper = GetConsumerWrapper();
        IConfluentConsumerBuilder builder = GetConsumerBuilder();
        builder.SetEventsHandlers(consumerWrapper, _callbacksInvoker, _logger);
        Func<IConsumer<byte[]?, byte[]?>, List<TopicPartition>, IEnumerable<TopicPartitionOffset>> assignedHandler =
            GetRegisteredHandler<Func<IConsumer<byte[]?, byte[]?>, List<TopicPartition>, IEnumerable<TopicPartitionOffset>>>(builder);
        List<TopicPartition> topicPartitions = [new("topic1", 0), new("topic1", 1)];

        IEnumerable<TopicPartitionOffset> result = assignedHandler.Invoke(Substitute.For<IConsumer<byte[]?, byte[]?>>(), topicPartitions);

        result.ShouldBe(
        [
            new TopicPartitionOffset("topic1", 0, Offset.Unset),
            new TopicPartitionOffset("topic1", 1, Offset.Unset)
        ]);
        callback.Received(1).OnPartitionsAssigned(
            Arg.Is<KafkaPartitionsAssignedCallbackContext>(context =>
                context.Partitions == topicPartitions && context.Consumer == consumerWrapper.Consumer));
        _loggerSubstitute.Received(LogLevel.Information, null, "Assigned partition topic1[0] | ConsumerName: consumer1");
        _loggerSubstitute.Received(LogLevel.Information, null, "Assigned partition topic1[1] | ConsumerName: consumer1");
        AssertNotLogged(KafkaLogEvents.PartitionOffsetReset);
    }

    [Fact]
    public void PartitionsAssignedHandler_ShouldAssignAndLogOffsetsSetByCallback()
    {
        IKafkaPartitionsAssignedCallback callback = Substitute.For<IKafkaPartitionsAssignedCallback>();
        callback.When(substitute => substitute.OnPartitionsAssigned(Arg.Any<KafkaPartitionsAssignedCallbackContext>()))
            .Do(call => call.Arg<KafkaPartitionsAssignedCallbackContext>().Offsets =
            [
                new TopicPartitionOffset("topic1", 0, 42),
                new TopicPartitionOffset("topic1", 1, Offset.Unset)
            ]);
        SetupCallbacks(callback);

        IConfluentConsumerBuilder builder = GetConsumerBuilder();
        builder.SetEventsHandlers(GetConsumerWrapper(), _callbacksInvoker, _logger);
        Func<IConsumer<byte[]?, byte[]?>, List<TopicPartition>, IEnumerable<TopicPartitionOffset>> assignedHandler =
            GetRegisteredHandler<Func<IConsumer<byte[]?, byte[]?>, List<TopicPartition>, IEnumerable<TopicPartitionOffset>>>(builder);

        IEnumerable<TopicPartitionOffset> result = assignedHandler.Invoke(
            Substitute.For<IConsumer<byte[]?, byte[]?>>(),
            [new TopicPartition("topic1", 0), new TopicPartition("topic1", 1)]);

        result.ShouldBe(
        [
            new TopicPartitionOffset("topic1", 0, 42),
            new TopicPartitionOffset("topic1", 1, Offset.Unset)
        ]);
        _loggerSubstitute.Received(
            KafkaLogEvents.PartitionOffsetReset.Level,
            null,
            "topic1[0] offset will be reset to 42 | ConsumerName: consumer1",
            KafkaLogEvents.PartitionOffsetReset.EventId.Id);
        _loggerSubstitute.DidNotReceive(
            KafkaLogEvents.PartitionOffsetReset.Level,
            null,
            $"topic1[1] offset will be reset to {Offset.Unset.Value} | ConsumerName: consumer1",
            KafkaLogEvents.PartitionOffsetReset.EventId.Id);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(PartitionAssignmentStrategy.CooperativeSticky)]
    public void PartitionsAssignedHandler_ShouldIgnoreOffsetsSetAfterCallbackReturned(PartitionAssignmentStrategy? strategy)
    {
        KafkaPartitionsAssignedCallbackContext? callbackContext = null;
        IKafkaPartitionsAssignedCallback callback = Substitute.For<IKafkaPartitionsAssignedCallback>();
        callback.When(substitute => substitute.OnPartitionsAssigned(Arg.Any<KafkaPartitionsAssignedCallbackContext>()))
            .Do(call =>
            {
                callbackContext = call.Arg<KafkaPartitionsAssignedCallbackContext>();
                callbackContext.Offsets = [new TopicPartitionOffset("topic1", 0, 42)];
            });
        SetupCallbacks(callback);

        // The consumer is read at each step that follows the callback
        IConfluentConsumerWrapper consumerWrapper = GetConsumerWrapper(
            new KafkaConsumerConfiguration { PartitionAssignmentStrategy = strategy });
        KafkaConsumer consumer = consumerWrapper.Consumer;
        consumerWrapper.Consumer.Returns(_ =>
        {
            callbackContext?.Offsets = [new TopicPartitionOffset("topic1", 7, 999)];

            return consumer;
        });

        IConfluentConsumerBuilder builder = GetConsumerBuilder();
        builder.SetEventsHandlers(consumerWrapper, _callbacksInvoker, _logger);
        Func<IConsumer<byte[]?, byte[]?>, List<TopicPartition>, IEnumerable<TopicPartitionOffset>> assignedHandler =
            GetRegisteredHandler<Func<IConsumer<byte[]?, byte[]?>, List<TopicPartition>, IEnumerable<TopicPartitionOffset>>>(builder);

        IEnumerable<TopicPartitionOffset> result = assignedHandler.Invoke(
            Substitute.For<IConsumer<byte[]?, byte[]?>>(),
            [new TopicPartition("topic1", 0)]);

        result.ShouldBe([new TopicPartitionOffset("topic1", 0, 42)]);
        callbackContext.ShouldNotBeNull().Offsets.ShouldBe([new TopicPartitionOffset("topic1", 7, 999)]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(PartitionAssignmentStrategy.Range)]
    [InlineData(PartitionAssignmentStrategy.CooperativeSticky)]
    public async Task PartitionsRevokedHandler_ShouldRevokeFromConsumerAndLogAndInvokeCallbacks(PartitionAssignmentStrategy? strategy)
    {
        IKafkaPartitionsRevokedCallback callback = Substitute.For<IKafkaPartitionsRevokedCallback>();
        SetupCallbacks(callback);

        IConfluentConsumerWrapper consumerWrapper = GetConsumerWrapper(
            new KafkaConsumerConfiguration
            {
                EnableAutoCommit = false,
                PartitionAssignmentStrategy = strategy
            });
        KafkaConsumer consumer = consumerWrapper.Consumer;
        consumer.ResetAssignment([new TopicPartitionOffset("topic1", 0, 42), new TopicPartitionOffset("topic1", 1, 13)]);
        await StartAndWaitForFirstPollAsync(consumerWrapper);
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Connected);
        IConfluentConsumerBuilder builder = GetConsumerBuilder();
        builder.SetEventsHandlers(consumerWrapper, _callbacksInvoker, _logger);

        // The Action overload is registered with any strategy: a Func result makes Confluent.Kafka throw under the cooperative protocol
        builder.DidNotReceiveWithAnyArgs().SetPartitionsRevokedHandler(
            Arg.Any<Func<IConsumer<byte[]?, byte[]?>, List<TopicPartitionOffset>, IEnumerable<TopicPartitionOffset>>>());
        Action<IConsumer<byte[]?, byte[]?>, List<TopicPartitionOffset>> revokedHandler =
            GetRegisteredHandler<Action<IConsumer<byte[]?, byte[]?>, List<TopicPartitionOffset>>>(
                builder,
                nameof(IConfluentConsumerBuilder.SetPartitionsRevokedHandler));
        List<TopicPartitionOffset> topicPartitionOffsets =
        [
            new("topic1", 0, 42),
            new("topic1", 1, 13)
        ];

        revokedHandler.Invoke(Substitute.For<IConsumer<byte[]?, byte[]?>>(), topicPartitionOffsets);

        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Started);
        callback.Received(1).OnPartitionsRevoked(
            new KafkaPartitionsRevokedCallbackContext(topicPartitionOffsets, consumerWrapper.Consumer));
        _loggerSubstitute.Received(LogLevel.Information, null, "Revoked partition topic1[0]@42 | ConsumerName: consumer1");
        _loggerSubstitute.Received(LogLevel.Information, null, "Revoked partition topic1[1]@13 | ConsumerName: consumer1");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("ReSharper", "AccessToModifiedClosure", Justification = "The callback must see the change")]
    public async Task PartitionsAssignedHandler_ShouldInvalidateAssignmentAndRethrow_WhenCallbackFails(bool fail)
    {
        InvalidOperationException exception = new("test");
        bool isFailing = false;
        IKafkaPartitionsAssignedCallback callback = Substitute.For<IKafkaPartitionsAssignedCallback>();
        callback.When(substitute => substitute.OnPartitionsAssigned(Arg.Any<KafkaPartitionsAssignedCallbackContext>()))
            .Do(_ =>
            {
                if (isFailing)
                    throw exception;
            });
        SetupCallbacks(callback);

        IConfluentConsumerWrapper consumerWrapper = GetConsumerWrapper();
        using KafkaConsumer consumer = consumerWrapper.Consumer;
        IConfluentConsumerBuilder builder = GetConsumerBuilder();
        builder.SetEventsHandlers(consumerWrapper, _callbacksInvoker, _logger);
        Func<IConsumer<byte[]?, byte[]?>, List<TopicPartition>, IEnumerable<TopicPartitionOffset>> assignedHandler =
            GetRegisteredHandler<Func<IConsumer<byte[]?, byte[]?>, List<TopicPartition>, IEnumerable<TopicPartitionOffset>>>(builder);

        assignedHandler.Invoke(Substitute.For<IConsumer<byte[]?, byte[]?>>(), [new TopicPartition("topic1", 0)]);
        isFailing = fail;
        Action act = () => assignedHandler.Invoke(Substitute.For<IConsumer<byte[]?, byte[]?>>(), [new TopicPartition("topic1", 1)]);

        if (fail)
            act.ShouldThrow<InvalidOperationException>().ShouldBeSameAs(exception);
        else
            act.ShouldNotThrow();

        // The consumer is connected only if it finds some assigned partitions when starting
        if (fail)
        {
            await StartAndWaitForReconnectAsync(consumerWrapper);
        }
        else
        {
            await StartAndWaitForFirstPollAsync(consumerWrapper);
            consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Connected);
        }
    }

    // The client couldn't be closed anymore, if the callback threw
    [Theory]
    [InlineData(PartitionAssignmentStrategy.CooperativeSticky, null)]
    [InlineData(null, GroupProtocol.Consumer)]
    public async Task PartitionsAssignedHandler_ShouldReturnPartitionsAndReconnect_WhenCallbackFailsWithCooperativeRebalance(
        PartitionAssignmentStrategy? partitionAssignmentStrategy,
        GroupProtocol? groupProtocol)
    {
        IKafkaPartitionsAssignedCallback callback = Substitute.For<IKafkaPartitionsAssignedCallback>();
        callback.When(substitute => substitute.OnPartitionsAssigned(Arg.Any<KafkaPartitionsAssignedCallbackContext>()))
            .Do(_ => throw new InvalidOperationException("test"));
        SetupCallbacks(callback);
        IConfluentConsumerWrapper consumerWrapper = GetConsumerWrapper(
            new KafkaConsumerConfiguration
            {
                PartitionAssignmentStrategy = partitionAssignmentStrategy,
                GroupProtocol = groupProtocol
            });
        using KafkaConsumer consumer = consumerWrapper.Consumer;
        IConfluentConsumerBuilder builder = GetConsumerBuilder();
        builder.SetEventsHandlers(consumerWrapper, _callbacksInvoker, _logger);

        IEnumerable<TopicPartitionOffset> result =
            GetRegisteredHandler<Func<IConsumer<byte[]?, byte[]?>, List<TopicPartition>, IEnumerable<TopicPartitionOffset>>>(builder)
                .Invoke(Substitute.For<IConsumer<byte[]?, byte[]?>>(), [new TopicPartition("topic1", 0), new TopicPartition("topic1", 1)]);

        result.ShouldBe([new TopicPartitionOffset("topic1", 0, Offset.Unset), new TopicPartitionOffset("topic1", 1, Offset.Unset)]);
        await StartAndWaitForReconnectAsync(consumerWrapper);
    }

    [Theory]
    [InlineData(PartitionAssignmentStrategy.CooperativeSticky, null, new[] { 0 })]
    [InlineData(PartitionAssignmentStrategy.CooperativeSticky, null, new[] { 0, 2 })]
    [InlineData(PartitionAssignmentStrategy.CooperativeSticky, null, new[] { 0, 0 })]
    [InlineData(PartitionAssignmentStrategy.CooperativeSticky, null, new[] { 0, 1, 2 })]
    [InlineData(PartitionAssignmentStrategy.CooperativeSticky, null, new[] { 0, 1, 1 })]
    [InlineData(null, GroupProtocol.Consumer, new[] { 0 })]
    public async Task PartitionsAssignedHandler_ShouldReturnProvidedPartitionsAndReconnect_WhenCallbackSetsOthersWithCooperativeRebalance(
        PartitionAssignmentStrategy? partitionAssignmentStrategy,
        GroupProtocol? groupProtocol,
        int[] partitions)
    {
        IConfluentConsumerWrapper consumerWrapper = GetConsumerWrapper(
            new KafkaConsumerConfiguration
            {
                PartitionAssignmentStrategy = partitionAssignmentStrategy,
                GroupProtocol = groupProtocol
            });
        using KafkaConsumer consumer = consumerWrapper.Consumer;

        IEnumerable<TopicPartitionOffset> result = InvokeAssignedHandler(consumerWrapper, partitions);

        result.ShouldBe([new TopicPartitionOffset("topic1", 0, Offset.Unset), new TopicPartitionOffset("topic1", 1, Offset.Unset)]);
        await StartAndWaitForReconnectAsync(consumerWrapper);

        // Connected as soon as it reads some partitions
        consumer.StatusInfo.Status.ShouldNotBe(ConsumerStatus.Connected);
    }

    [Theory]
    [InlineData(PartitionAssignmentStrategy.CooperativeSticky, new[] { 1, 0 })]
    [InlineData(PartitionAssignmentStrategy.Range, new[] { 0 })]
    [InlineData(null, new[] { 0, 1, 2 })]
    public async Task PartitionsAssignedHandler_ShouldAssignPartitionsSetByCallback(
        PartitionAssignmentStrategy? partitionAssignmentStrategy,
        int[] partitions)
    {
        IConfluentConsumerWrapper consumerWrapper = GetConsumerWrapper(
            new KafkaConsumerConfiguration
            {
                PartitionAssignmentStrategy = partitionAssignmentStrategy
            });
        using KafkaConsumer consumer = consumerWrapper.Consumer;

        IEnumerable<TopicPartitionOffset> result = InvokeAssignedHandler(consumerWrapper, partitions);

        result.ShouldBe(partitions.Select(partition => new TopicPartitionOffset("topic1", partition, 42)));

        await StartAndWaitForFirstPollAsync(consumerWrapper);

        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Connected);
    }

    [Fact]
    public async Task PartitionsLostHandler_ShouldForgetAssignmentThenLogAndInvokeCallbacks()
    {
        IKafkaPartitionsRevokedCallback callback = Substitute.For<IKafkaPartitionsRevokedCallback>();
        SetupCallbacks(callback);

        IConfluentConsumerWrapper consumerWrapper = GetConsumerWrapper(
            new KafkaConsumerConfiguration
            {
                EnableAutoCommit = false
            });
        KafkaConsumer consumer = consumerWrapper.Consumer;
        consumer.ResetAssignment([new TopicPartitionOffset("topic1", 0, Offset.Unset), new TopicPartitionOffset("topic1", 1, Offset.Unset)]);
        await StartAndWaitForFirstPollAsync(consumerWrapper);
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Connected);
        ConsumerStatus? statusInCallback = null;
        callback.When(revokedCallback => revokedCallback.OnPartitionsRevoked(Arg.Any<KafkaPartitionsRevokedCallbackContext>()))
            .Do(_ => statusInCallback = consumer.StatusInfo.Status);
        IConfluentConsumerBuilder builder = GetConsumerBuilder();
        builder.SetEventsHandlers(consumerWrapper, _callbacksInvoker, _logger);
        Action<IConsumer<byte[]?, byte[]?>, List<TopicPartitionOffset>> lostHandler =
            GetRegisteredHandler<Action<IConsumer<byte[]?, byte[]?>, List<TopicPartitionOffset>>>(
                builder,
                nameof(IConfluentConsumerBuilder.SetPartitionsLostHandler));
        List<TopicPartitionOffset> topicPartitionOffsets =
        [
            new("topic1", 0, 42),
            new("topic1", 1, 13)
        ];

        lostHandler.Invoke(Substitute.For<IConsumer<byte[]?, byte[]?>>(), topicPartitionOffsets);

        callback.Received(1).OnPartitionsRevoked(
            new KafkaPartitionsRevokedCallbackContext(topicPartitionOffsets, consumerWrapper.Consumer));

        // The assignment is already forgotten when the callback is invoked
        statusInCallback.ShouldBe(ConsumerStatus.Started);

        _loggerSubstitute.Received(LogLevel.Warning, null, "Lost partition topic1[0]@42 | ConsumerName: consumer1");
        _loggerSubstitute.Received(LogLevel.Warning, null, "Lost partition topic1[1]@13 | ConsumerName: consumer1");
    }

    [Theory]
    [InlineData(nameof(IConfluentConsumerBuilder.SetPartitionsRevokedHandler), false, PartitionAssignmentStrategy.CooperativeSticky)]
    [InlineData(nameof(IConfluentConsumerBuilder.SetPartitionsRevokedHandler), true, PartitionAssignmentStrategy.CooperativeSticky)]
    [InlineData(nameof(IConfluentConsumerBuilder.SetPartitionsRevokedHandler), true, PartitionAssignmentStrategy.Range)]
    [InlineData(nameof(IConfluentConsumerBuilder.SetPartitionsLostHandler), false, PartitionAssignmentStrategy.CooperativeSticky)]
    [InlineData(nameof(IConfluentConsumerBuilder.SetPartitionsLostHandler), true, PartitionAssignmentStrategy.CooperativeSticky)]
    [InlineData(nameof(IConfluentConsumerBuilder.SetPartitionsLostHandler), true, PartitionAssignmentStrategy.Range)]
    public async Task PartitionsRevokedOrLostHandler_ShouldReconnectAndRethrowIfNotCooperative_WhenCallbackFails(
        string registrationMethodName,
        bool fail,
        PartitionAssignmentStrategy partitionAssignmentStrategy)
    {
        InvalidOperationException exception = new("test");
        IKafkaPartitionsRevokedCallback callback = Substitute.For<IKafkaPartitionsRevokedCallback>();
        callback
            .When(substitute => substitute.OnPartitionsRevoked(Arg.Any<KafkaPartitionsRevokedCallbackContext>()))
            .Do(_ =>
            {
                if (fail)
                    throw exception;
            });
        SetupCallbacks(callback);

        IConfluentConsumerWrapper consumerWrapper = GetConsumerWrapper(
            new KafkaConsumerConfiguration
            {
                PartitionAssignmentStrategy = partitionAssignmentStrategy
            });
        using KafkaConsumer consumer = consumerWrapper.Consumer;
        consumer.ResetAssignment([new TopicPartitionOffset("topic1", 0, Offset.Unset), new TopicPartitionOffset("topic1", 1, Offset.Unset)]);
        IConfluentConsumerBuilder builder = GetConsumerBuilder();
        builder.SetEventsHandlers(consumerWrapper, _callbacksInvoker, _logger);
        Action<IConsumer<byte[]?, byte[]?>, List<TopicPartitionOffset>> handler =
            GetRegisteredHandler<Action<IConsumer<byte[]?, byte[]?>, List<TopicPartitionOffset>>>(builder, registrationMethodName);

        Action act = () => handler.Invoke(Substitute.For<IConsumer<byte[]?, byte[]?>>(), [new TopicPartitionOffset("topic1", 0, 42)]);

        if (fail && partitionAssignmentStrategy != PartitionAssignmentStrategy.CooperativeSticky)
            act.ShouldThrow<InvalidOperationException>().ShouldBeSameAs(exception);
        else
            act.ShouldNotThrow();

        // The consumer is connected only if it finds some assigned partitions when starting
        if (fail)
        {
            await StartAndWaitForReconnectAsync(consumerWrapper);
        }
        else
        {
            await StartAndWaitForFirstPollAsync(consumerWrapper);
            consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Connected);
        }
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callbacks are awaited before the disposal")]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    public async Task OffsetsCommittedHandler_ShouldLogCommittedOffsetsAndErrorsAndInvokeCallbacksInBackground()
    {
        IKafkaOffsetCommittedCallback callback = Substitute.For<IKafkaOffsetCommittedCallback>();
        _callbacksInvoker.InvokeAsync(Arg.Any<Func<IKafkaOffsetCommittedCallback, Task>>())
            .Returns(call => new ValueTask(call.Arg<Func<IKafkaOffsetCommittedCallback, Task>>().Invoke(callback)));

        IConfluentConsumerWrapper consumerWrapper = GetConsumerWrapper();
        IConfluentConsumerBuilder builder = GetConsumerBuilder();
        builder.SetEventsHandlers(consumerWrapper, _callbacksInvoker, _logger);
        Action<IConsumer<byte[]?, byte[]?>, CommittedOffsets> committedHandler =
            GetRegisteredHandler<Action<IConsumer<byte[]?, byte[]?>, CommittedOffsets>>(builder);
        CommittedOffsets committedOffsets = new(
            [
                new TopicPartitionOffsetError("topic1", 0, Offset.Unset, new Error(ErrorCode.NoError)),
                new TopicPartitionOffsetError("topic1", 1, 10, null),
                new TopicPartitionOffsetError("topic1", 2, 20, new Error(ErrorCode.NoError)),
                new TopicPartitionOffsetError("topic1", 3, 30, new Error(ErrorCode.Local_Transport, "test error"))
            ],
            new Error(ErrorCode.NoError));

        using SemaphoreSlim handlerReturned = new(0);
        bool isCallbackBlocking = true;
        CommittedOffsets? notifiedOffsets = null;
        callback.When(substitute => substitute.OnOffsetsCommittedAsync(Arg.Any<KafkaOffsetCommittedCallbackContext>()))
            .Do(call =>
            {
                notifiedOffsets = call.Arg<KafkaOffsetCommittedCallbackContext>().CommittedOffsets;
                isCallbackBlocking = !handlerReturned.Wait(TimeSpan.FromSeconds(10));
            });

        committedHandler.Invoke(Substitute.For<IConsumer<byte[]?, byte[]?>>(), committedOffsets);
        handlerReturned.Release();
        await consumerWrapper.Consumer.WaitForCommitNotificationsAsync().WaitAsync(TimeSpan.FromSeconds(10));

        isCallbackBlocking.ShouldBeFalse();
        notifiedOffsets.ShouldNotBeNull();
        notifiedOffsets.Error.IsError.ShouldBeFalse();
        notifiedOffsets.Offsets.Select(offset => (offset.Partition.Value, offset.Offset.Value, offset.Error.Code)).ShouldBe(
        [
            (1, 10, ErrorCode.NoError),
            (2, 20, ErrorCode.NoError),
            (3, 30, ErrorCode.Local_Transport)
        ]);
        _loggerSubstitute.DidNotReceive(
            KafkaLogEvents.OffsetCommitted.Level,
            null,
            $"Successfully committed offset topic1[0]@{Offset.Unset.Value} | ConsumerName: consumer1");
        _loggerSubstitute.Received(
            KafkaLogEvents.OffsetCommitted.Level,
            null,
            "Successfully committed offset topic1[1]@10 | ConsumerName: consumer1",
            KafkaLogEvents.OffsetCommitted.EventId.Id);
        _loggerSubstitute.Received(
            KafkaLogEvents.OffsetCommitted.Level,
            null,
            "Successfully committed offset topic1[2]@20 | ConsumerName: consumer1",
            KafkaLogEvents.OffsetCommitted.EventId.Id);
        _loggerSubstitute.Received(
            KafkaLogEvents.OffsetCommitError.Level,
            null,
            $"Error occurred committing offset topic1[3]@30: 'test error' ({(int)ErrorCode.Local_Transport}) | ConsumerName: consumer1",
            KafkaLogEvents.OffsetCommitError.EventId.Id);
        _loggerSubstitute.DidNotReceive(
            KafkaLogEvents.OffsetCommitted.Level,
            null,
            "Successfully committed offset topic1[3]@30 | ConsumerName: consumer1");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void ProducerLogHandler_ShouldLogOnlyIfNoCallbackHandledTheLog(bool firstHandled, bool secondHandled)
    {
        IKafkaProducerLogCallback firstCallback = Substitute.For<IKafkaProducerLogCallback>();
        IKafkaProducerLogCallback secondCallback = Substitute.For<IKafkaProducerLogCallback>();
        firstCallback.When(callback => callback.OnProducerLog(Arg.Any<KafkaProducerLogCallbackContext>()))
            .Do(call => call.Arg<KafkaProducerLogCallbackContext>().Handled |= firstHandled);
        secondCallback.When(callback => callback.OnProducerLog(Arg.Any<KafkaProducerLogCallbackContext>()))
            .Do(call => call.Arg<KafkaProducerLogCallbackContext>().Handled |= secondHandled);
        SetupCallbacks(firstCallback, secondCallback);

        KafkaProducerConfiguration configuration = new();
        IConfluentProducerWrapper producerWrapper = Substitute.For<IConfluentProducerWrapper>();
        producerWrapper.Name.Returns("client1");
        producerWrapper.Configuration.Returns(configuration);
        IConfluentProducerBuilder builder = GetProducerBuilder();
        Action<IProducer<byte[]?, byte[]?>, LogMessage>? logHandler = null;
        builder.When(producerBuilder => producerBuilder.SetLogHandler(Arg.Any<Action<IProducer<byte[]?, byte[]?>, LogMessage>>()))
            .Do(call => logHandler = call.Arg<Action<IProducer<byte[]?, byte[]?>, LogMessage>>());

        builder.SetEventsHandlers(producerWrapper, _callbacksInvoker, _logger);

        LogMessage logMessage = GetLogMessage();
        logHandler.ShouldNotBeNull().Invoke(Substitute.For<IProducer<byte[]?, byte[]?>>(), logMessage);

        firstCallback.Received(1).OnProducerLog(Arg.Is<KafkaProducerLogCallbackContext>(context =>
            context.LogMessage == logMessage && context.Client == new KafkaProducerClientInfo("client1", configuration)));
        secondCallback.Received(1).OnProducerLog(Arg.Is<KafkaProducerLogCallbackContext>(context =>
            context.LogMessage == logMessage && context.Client == new KafkaProducerClientInfo("client1", configuration)));
        AssertLogged(firstHandled || secondHandled, KafkaLogEvents.ConfluentProducerLogWarning);
    }

    [Theory]
    [InlineData(SyslogLevel.Emergency, nameof(KafkaLogEvents.ConfluentProducerLogCritical))]
    [InlineData(SyslogLevel.Alert, nameof(KafkaLogEvents.ConfluentProducerLogCritical))]
    [InlineData(SyslogLevel.Critical, nameof(KafkaLogEvents.ConfluentProducerLogCritical))]
    [InlineData(SyslogLevel.Error, nameof(KafkaLogEvents.ConfluentProducerLogError))]
    [InlineData(SyslogLevel.Warning, nameof(KafkaLogEvents.ConfluentProducerLogWarning))]
    [InlineData(SyslogLevel.Notice, nameof(KafkaLogEvents.ConfluentProducerLogInformation))]
    [InlineData(SyslogLevel.Info, nameof(KafkaLogEvents.ConfluentProducerLogInformation))]
    [InlineData(SyslogLevel.Debug, nameof(KafkaLogEvents.ConfluentProducerLogDebug))]
    public void ProducerLogHandler_ShouldLogWithMappedLevel(SyslogLevel syslogLevel, string expectedLogEventName)
    {
        IConfluentProducerBuilder builder = GetProducerBuilder();
        builder.SetEventsHandlers(GetProducerWrapper(), _callbacksInvoker, _logger);
        Action<IProducer<byte[]?, byte[]?>, LogMessage> logHandler = GetRegisteredHandler<Action<IProducer<byte[]?, byte[]?>, LogMessage>>(builder);

        logHandler.Invoke(Substitute.For<IProducer<byte[]?, byte[]?>>(), new LogMessage("rdkafka", syslogLevel, "TEST", "test message"));

        AssertLoggedOnly(GetLogEvent(expectedLogEventName), ProducerLogEvents);
        _loggerSubstitute.Received(
            GetLogEvent(expectedLogEventName).Level,
            null,
            $"{syslogLevel} from Confluent.Kafka producer: 'test message' | ProducerName: producer1");
    }

    [Theory]
    [InlineData(ClientStatus.Initialized, false, nameof(KafkaLogEvents.ConfluentProducerError))]
    [InlineData(ClientStatus.Initializing, false, nameof(KafkaLogEvents.ConfluentProducerError))]
    [InlineData(ClientStatus.Initialized, true, nameof(KafkaLogEvents.ConfluentProducerFatalError))]
    [InlineData(ClientStatus.Initializing, true, nameof(KafkaLogEvents.ConfluentProducerFatalError))]
    public void ProducerErrorHandler_ShouldLogError(ClientStatus status, bool isFatal, string expectedLogEventName)
    {
        IConfluentProducerBuilder builder = GetProducerBuilder();
        builder.SetEventsHandlers(GetProducerWrapper(status), _callbacksInvoker, _logger);
        Action<IProducer<byte[]?, byte[]?>, Error> errorHandler = GetRegisteredHandler<Action<IProducer<byte[]?, byte[]?>, Error>>(builder);

        errorHandler.Invoke(Substitute.For<IProducer<byte[]?, byte[]?>>(), new Error(ErrorCode.Local_Transport, "test error", isFatal));

        AssertLoggedOnly(
            GetLogEvent(expectedLogEventName),
            KafkaLogEvents.ConfluentProducerError,
            KafkaLogEvents.ConfluentProducerFatalError);
        _loggerSubstitute.Received(
            GetLogEvent(expectedLogEventName).Level,
            null,
            $"{(isFatal ? "Fatal error" : "Error")} in Kafka producer: 'test error' ({(int)ErrorCode.Local_Transport}) | ProducerName: producer1");
    }

    [Theory]
    [InlineData(ClientStatus.Disconnected)]
    [InlineData(ClientStatus.Disconnecting)]
    public void ProducerErrorHandler_ShouldIgnoreError_WhenProducerNotInitialized(ClientStatus status)
    {
        IConfluentProducerBuilder builder = GetProducerBuilder();
        builder.SetEventsHandlers(GetProducerWrapper(status), _callbacksInvoker, _logger);
        Action<IProducer<byte[]?, byte[]?>, Error> errorHandler = GetRegisteredHandler<Action<IProducer<byte[]?, byte[]?>, Error>>(builder);

        errorHandler.Invoke(Substitute.For<IProducer<byte[]?, byte[]?>>(), new Error(ErrorCode.Local_Fatal, "fatal", true));

        AssertNotLogged(KafkaLogEvents.ConfluentProducerError, KafkaLogEvents.ConfluentProducerFatalError);
    }

    [Fact]
    public void ProducerStatisticsHandler_ShouldLogAndInvokeCallbacks()
    {
        IKafkaProducerStatisticsCallback callback = Substitute.For<IKafkaProducerStatisticsCallback>();
        SetupCallbacks(callback);

        IConfluentProducerWrapper producerWrapper = GetProducerWrapper();
        IConfluentProducerBuilder builder = GetProducerBuilder();
        builder.SetEventsHandlers(producerWrapper, _callbacksInvoker, _logger);
        Action<IProducer<byte[]?, byte[]?>, string> statisticsHandler = GetRegisteredHandler<Action<IProducer<byte[]?, byte[]?>, string>>(builder);

        statisticsHandler.Invoke(Substitute.For<IProducer<byte[]?, byte[]?>>(), StatisticsJson);

        callback.Received(1).OnProducerStatistics(
            Arg.Is<KafkaProducerStatisticsCallbackContext>(context =>
                context.Statistics != null &&
                context.Statistics.Name == "client1" &&
                context.RawStatistics == StatisticsJson &&
                context.Client == new KafkaProducerClientInfo(producerWrapper.Name, producerWrapper.Configuration)));
        _callbacksInvoker.Received(1).Invoke(Arg.Any<Action<IKafkaProducerStatisticsCallback>>(), Arg.Any<IServiceProvider?>(), false);
        _loggerSubstitute.Received(
            KafkaLogEvents.ProducerStatisticsReceived.Level,
            null,
            $"Kafka producer statistics received: {StatisticsJson} | ProducerName: producer1",
            KafkaLogEvents.ProducerStatisticsReceived.EventId.Id);
    }

    [Fact]
    public void ProducerStatisticsHandler_ShouldPassNullStatistics_WhenJsonNotValid()
    {
        IKafkaProducerStatisticsCallback callback = Substitute.For<IKafkaProducerStatisticsCallback>();
        SetupCallbacks(callback);

        IConfluentProducerWrapper producerWrapper = GetProducerWrapper();
        IConfluentProducerBuilder builder = GetProducerBuilder();
        builder.SetEventsHandlers(producerWrapper, _callbacksInvoker, _logger);
        Action<IProducer<byte[]?, byte[]?>, string> statisticsHandler = GetRegisteredHandler<Action<IProducer<byte[]?, byte[]?>, string>>(builder);

        statisticsHandler.Invoke(Substitute.For<IProducer<byte[]?, byte[]?>>(), "{ WTF?! }");

        callback.Received(1).OnProducerStatistics(
            Arg.Is<KafkaProducerStatisticsCallbackContext>(context =>
                context.Statistics == null && context.RawStatistics == "{ WTF?! }"));
        _loggerSubstitute.Received(
            KafkaLogEvents.StatisticsDeserializationError.Level,
            typeof(System.Text.Json.JsonException),
            eventId: KafkaLogEvents.StatisticsDeserializationError.EventId.Id);
    }

    private static IConfluentConsumerBuilder GetConsumerBuilder()
    {
        IConfluentConsumerBuilder builder = Substitute.For<IConfluentConsumerBuilder>();
        builder.ReturnsForAll(builder);

        return builder;
    }

    private static IConfluentProducerBuilder GetProducerBuilder()
    {
        IConfluentProducerBuilder builder = Substitute.For<IConfluentProducerBuilder>();
        builder.ReturnsForAll(builder);

        return builder;
    }

    // The method is needed only for the handlers with the same signature
    private static THandler GetRegisteredHandler<THandler>(object builder, string? registrationMethodName = null)
        where THandler : Delegate =>
        builder.ReceivedCalls()
            .Where(call => registrationMethodName == null || call.GetMethodInfo().Name == registrationMethodName)
            .SelectMany(call => call.GetArguments())
            .OfType<THandler>()
            .ShouldHaveSingleItem();

    // The consumer reads the assigned partitions, and is therefore connected, right before the first poll
    private static async Task StartAndWaitForFirstPollAsync(IConfluentConsumerWrapper consumerWrapper)
    {
        TimeSpan timeout = TimeSpan.FromSeconds(10);
        await consumerWrapper.Consumer.StartAsync().AsTask().WaitAsync(timeout);
        await AsyncTestingUtil.WaitAsync(IsPolled, timeout);
        IsPolled().ShouldBeTrue();

        bool IsPolled() => consumerWrapper.ReceivedCalls().Any(call => call.GetMethodInfo().Name == nameof(IConfluentConsumerWrapper.Consume));
    }

    // The client dropped the assignment: no partition would be read until the next rebalance
    private static async Task StartAndWaitForReconnectAsync(IConfluentConsumerWrapper consumerWrapper)
    {
        TimeSpan timeout = TimeSpan.FromSeconds(10);
        await consumerWrapper.Consumer.StartAsync().AsTask().WaitAsync(timeout);
        await AsyncTestingUtil.WaitAsync(IsReconnected, timeout);
        IsReconnected().ShouldBeTrue();

        bool IsReconnected() =>
            consumerWrapper.ReceivedCalls().Any(call => call.GetMethodInfo().Name == nameof(IBrokerClient.ReconnectAsync));
    }

    private static IConfluentProducerWrapper GetProducerWrapper(ClientStatus status = ClientStatus.Initialized)
    {
        IConfluentProducerWrapper producerWrapper = Substitute.For<IConfluentProducerWrapper>();
        producerWrapper.Status.Returns(status);
        producerWrapper.DisplayName.Returns("producer1");

        KafkaProducer producer = new(
            "producer1",
            producerWrapper,
            new KafkaProducerConfiguration
            {
                Endpoints = new ValueReadOnlyCollection<KafkaProducerEndpointConfiguration>(
                [
                    new KafkaProducerEndpointConfiguration
                    {
                        EndpointResolver = new KafkaStaticProducerEndpointResolver("topic1")
                    }
                ])
            },
            Substitute.For<IBrokerBehaviorsProvider<IProducerBehavior>>(),
            ServiceProviderHelper.GetSubstitute(),
            Substitute.For<ISilverbackLogger<KafkaProducer>>());
        producerWrapper.Producer.Returns(producer);

        return producerWrapper;
    }

    private static LogMessage GetLogMessage() => new("rdkafka", SyslogLevel.Warning, "TEST", "test message");

    private static LogEvent GetLogEvent(string name) =>
        typeof(KafkaLogEvents).GetProperty(name).ShouldNotBeNull().GetValue(null).ShouldBeOfType<LogEvent>();

    private void SetupCallbacks<TCallback>(params TCallback[] callbacks) =>
        _callbacksInvoker
            .When(invoker => invoker.Invoke(Arg.Any<Action<TCallback>>(), Arg.Any<IServiceProvider?>(), Arg.Any<bool>()))
            .Do(call =>
            {
                foreach (TCallback callback in callbacks)
                {
                    call.Arg<Action<TCallback>>().Invoke(callback);
                }
            });

    // Assigns the first two partitions
    private IEnumerable<TopicPartitionOffset> InvokeAssignedHandler(IConfluentConsumerWrapper consumerWrapper, int[] partitions)
    {
        IKafkaPartitionsAssignedCallback callback = Substitute.For<IKafkaPartitionsAssignedCallback>();
        callback.When(substitute => substitute.OnPartitionsAssigned(Arg.Any<KafkaPartitionsAssignedCallbackContext>()))
            .Do(call => call.Arg<KafkaPartitionsAssignedCallbackContext>().Offsets =
                [.. partitions.Select(partition => new TopicPartitionOffset("topic1", partition, 42))]);
        SetupCallbacks(callback);

        IConfluentConsumerBuilder builder = GetConsumerBuilder();
        builder.SetEventsHandlers(consumerWrapper, _callbacksInvoker, _logger);

        return GetRegisteredHandler<Func<IConsumer<byte[]?, byte[]?>, List<TopicPartition>, IEnumerable<TopicPartitionOffset>>>(builder)
            .Invoke(Substitute.For<IConsumer<byte[]?, byte[]?>>(), [new TopicPartition("topic1", 0), new TopicPartition("topic1", 1)]);
    }

    private IConfluentConsumerWrapper GetConsumerWrapper(
        KafkaConsumerConfiguration? consumerConfiguration = null,
        ClientStatus status = ClientStatus.Initialized)
    {
        IConfluentConsumerWrapper consumerWrapper = Substitute.For<IConfluentConsumerWrapper>();
        consumerWrapper.Status.Returns(status);
        consumerWrapper.Initializing.Returns(new AsyncEvent<BrokerClient>());
        consumerWrapper.Initialized.Returns(new AsyncEvent<BrokerClient>());
        consumerWrapper.Disconnecting.Returns(new AsyncEvent<BrokerClient>());
        consumerWrapper.Consume(Arg.Any<TimeSpan>()).Returns(_ =>
        {
            // Bounds the polls of a started consumer
            Thread.Sleep(10);

            return null;
        });

        KafkaConsumer consumer = new(
            "consumer1",
            consumerWrapper,
            consumerConfiguration ?? new KafkaConsumerConfiguration(),
            Substitute.For<IBrokerBehaviorsProvider<IConsumerBehavior>>(),
            _callbacksInvoker,
            Substitute.For<IKafkaOffsetStoreFactory>(),
            ServiceProviderHelper.GetSubstitute(),
            Substitute.For<ISilverbackLogger<KafkaConsumer>>());
        consumerWrapper.Consumer.Returns(consumer);

        return consumerWrapper;
    }

    private void AssertLogged(bool handled, LogEvent logEvent)
    {
        if (handled)
            _loggerSubstitute.DidNotReceive(logEvent.Level, null, eventId: logEvent.EventId.Id);
        else
            _loggerSubstitute.Received(logEvent.Level, null, eventId: logEvent.EventId.Id);
    }

    private void AssertLoggedOnly(LogEvent expectedLogEvent, params LogEvent[] logEvents)
    {
        _loggerSubstitute.Received(expectedLogEvent.Level, null, eventId: expectedLogEvent.EventId.Id);

        AssertNotLogged([.. logEvents.Where(logEvent => logEvent.EventId.Id != expectedLogEvent.EventId.Id)]);
    }

    private void AssertNotLogged(params LogEvent[] logEvents)
    {
        foreach (LogEvent logEvent in logEvents)
        {
            _loggerSubstitute.DidNotReceive(logEvent.Level, null, eventId: logEvent.EventId.Id);
        }
    }
}
