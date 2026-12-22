// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using Silverback.Configuration;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Sequences;
using Silverback.Tests.Logging;
using Silverback.Tests.Types;
using Xunit;

namespace Silverback.Tests.Integration.Diagnostics;

public class IntegrationTraceExtensionsTests
{
    private static readonly Dictionary<string, Action<ISilverbackLogger, IInboundEnvelope, ISequence>> GuardedLogCalls = new()
    {
        [nameof(IntegrationTraceExtensions.LogConsumerTransactionCommitting)] =
            (logger, envelope, _) => logger.LogConsumerTransactionCommitting(envelope),
        [nameof(IntegrationTraceExtensions.LogConsumerTransactionCommitted)] =
            (logger, envelope, _) => logger.LogConsumerTransactionCommitted(envelope),
        [nameof(IntegrationTraceExtensions.LogConsumerTransactionAlreadyCommitted)] =
            (logger, envelope, _) => logger.LogConsumerTransactionAlreadyCommitted(envelope),
        [nameof(IntegrationTraceExtensions.LogConsumerTransactionAborting)] =
            (logger, envelope, _) => logger.LogConsumerTransactionAborting(envelope, null),
        [nameof(IntegrationTraceExtensions.LogConsumerTransactionAborted)] =
            (logger, envelope, _) => logger.LogConsumerTransactionAborted(envelope),
        [nameof(IntegrationTraceExtensions.LogConsumerTransactionAlreadyAborted)] =
            (logger, envelope, _) => logger.LogConsumerTransactionAlreadyAborted(envelope),
        [nameof(IntegrationTraceExtensions.LogProcessingCanceledByConsumerStop)] =
            (logger, envelope, _) => logger.LogProcessingCanceledByConsumerStop(envelope, new OperationCanceledException()),
        [nameof(IntegrationTraceExtensions.LogAllErrorPoliciesApplied)] =
            (logger, envelope, _) => logger.LogAllErrorPoliciesApplied(envelope),
        [nameof(IntegrationTraceExtensions.LogErrorPolicySkippedMaxFailedAttempts)] =
            (logger, envelope, _) => logger.LogErrorPolicySkippedMaxFailedAttempts(envelope, "RetryErrorPolicy", 3, 2),
        [nameof(IntegrationTraceExtensions.LogErrorPolicySkippedExceptionNotIncluded)] =
            (logger, envelope, _) => logger.LogErrorPolicySkippedExceptionNotIncluded(envelope, "RetryErrorPolicy", "TimeoutException"),
        [nameof(IntegrationTraceExtensions.LogErrorPolicySkippedExceptionExcluded)] =
            (logger, envelope, _) => logger.LogErrorPolicySkippedExceptionExcluded(envelope, "RetryErrorPolicy", "TimeoutException"),
        [nameof(IntegrationTraceExtensions.LogErrorPolicySkippedApplyRule)] =
            (logger, envelope, _) => logger.LogErrorPolicySkippedApplyRule(envelope, "RetryErrorPolicy"),
        [nameof(IntegrationTraceExtensions.LogRetryDelayWaiting)] =
            (logger, envelope, _) => logger.LogRetryDelayWaiting(envelope, TimeSpan.FromSeconds(1)),
        [nameof(IntegrationTraceExtensions.LogSequencePublishing)] =
            (logger, envelope, sequence) => logger.LogSequencePublishing(envelope, sequence),
        [nameof(IntegrationTraceExtensions.LogSequencePublished)] =
            (logger, envelope, sequence) => logger.LogSequencePublished(envelope, sequence, 13),
        [nameof(IntegrationTraceExtensions.LogSequenceNoSubscribers)] =
            (logger, envelope, sequence) => logger.LogSequenceNoSubscribers(envelope, sequence),
        [nameof(IntegrationTraceExtensions.LogSequenceSubscribersCompleted)] =
            (logger, _, sequence) => logger.LogSequenceSubscribersCompleted(sequence, [Task.CompletedTask]),
        [nameof(IntegrationTraceExtensions.LogSequenceProcessingCompleted)] =
            (logger, envelope, sequence) => logger.LogSequenceProcessingCompleted(envelope, sequence),
        [nameof(IntegrationTraceExtensions.LogSequenceProcessingCompletedNotOuterStart)] =
            (logger, envelope, sequence) => logger.LogSequenceProcessingCompletedNotOuterStart(envelope, sequence),
        [nameof(IntegrationTraceExtensions.LogSequenceStillPending)] =
            (logger, envelope, sequence) => logger.LogSequenceStillPending(envelope, sequence, Task.CompletedTask),
        [nameof(IntegrationTraceExtensions.LogSequenceEndedAwaitingProcessingTask)] =
            (logger, envelope, _) => logger.LogSequenceEndedAwaitingProcessingTask(envelope),
        [nameof(IntegrationTraceExtensions.LogSequenceEndedProcessingTaskCompleted)] =
            (logger, envelope, _) => logger.LogSequenceEndedProcessingTaskCompleted(envelope),
        [nameof(IntegrationTraceExtensions.LogSequenceProcessingTaskAwaiting)] =
            (logger, envelope, sequence) => logger.LogSequenceProcessingTaskAwaiting(envelope, sequence),
        [nameof(IntegrationTraceExtensions.LogSequenceProcessingTaskAwaited)] =
            (logger, envelope, sequence) => logger.LogSequenceProcessingTaskAwaited(envelope, sequence),
        [nameof(IntegrationTraceExtensions.LogSequenceProcessingAwaitingBeforeRethrow)] =
            (logger, envelope, _) => logger.LogSequenceProcessingAwaitingBeforeRethrow(envelope)
    };

    public static TheoryData<string> GuardedLogMethods => [.. GuardedLogCalls.Keys];

    [Fact]
    public void LogSemaphoreAcquired_ShouldLog()
    {
        (LoggerSubstitute<IntegrationTraceExtensionsTests> logger, ISilverbackLogger silverbackLogger) = CreateLogger(LogLevel.Trace);

        silverbackLogger.LogSemaphoreAcquired();

        logger.Received(LogLevel.Trace, null, "Semaphore acquired", 1999);
    }

    [Fact]
    public void LogSequenceRemovedFromStore_ShouldLog()
    {
        (LoggerSubstitute<IntegrationTraceExtensionsTests> logger, ISilverbackLogger silverbackLogger) = CreateLogger(LogLevel.Trace);
        Guid storeId = Guid.NewGuid();

        silverbackLogger.LogSequenceRemovedFromStore("sequence1", storeId);

        logger.Received(LogLevel.Trace, null, $"Removing sequence 'sequence1' from store '{storeId}'.", 1999);
    }

    [Fact]
    public void LogConsumerStarting_ShouldLog()
    {
        (LoggerSubstitute<IntegrationTraceExtensionsTests> logger, ISilverbackLogger silverbackLogger) = CreateLogger(LogLevel.Trace);
        IConsumer consumer = Substitute.For<IConsumer>();
        consumer.DisplayName.Returns("consumer1");

        silverbackLogger.LogConsumerStarting(consumer);

        logger.Received(LogLevel.Trace, null, "Starting consumer... | ConsumerName: consumer1", 1999);
    }

    [Fact]
    public void LogConsumerTransactionCommitting_ShouldLog()
    {
        (LoggerSubstitute<IntegrationTraceExtensionsTests> logger, ISilverbackLogger silverbackLogger) = CreateLogger(LogLevel.Trace);

        silverbackLogger.LogConsumerTransactionCommitting(CreateEnvelope());

        logger.Received(
            LogLevel.Trace,
            null,
            "Committing consumer transaction... | EndpointName: test, BrokerMessageId: 42",
            1999);
    }

    [Fact]
    public void LogConsumerTransactionAborting_ShouldLog()
    {
        (LoggerSubstitute<IntegrationTraceExtensionsTests> logger, ISilverbackLogger silverbackLogger) = CreateLogger(LogLevel.Trace);

        silverbackLogger.LogConsumerTransactionAborting(CreateEnvelope(), new InvalidOperationException());

        logger.Received(
            LogLevel.Trace,
            typeof(InvalidOperationException),
            "Aborting consumer transaction... | EndpointName: test, BrokerMessageId: 42",
            1999);
    }

    [Fact]
    public void LogRetryDelayWaiting_ShouldLogMilliseconds()
    {
        (LoggerSubstitute<IntegrationTraceExtensionsTests> logger, ISilverbackLogger silverbackLogger) = CreateLogger(LogLevel.Trace);

        silverbackLogger.LogRetryDelayWaiting(CreateEnvelope(), TimeSpan.FromSeconds(1.5));

        logger.Received(
            LogLevel.Trace,
            null,
            "Waiting 1500 milliseconds before retrying to process the message(s). | EndpointName: test, BrokerMessageId: 42",
            1999);
    }

    [Fact]
    public void LogConsumerTransactionAlreadyCommitted_ShouldLog()
    {
        (LoggerSubstitute<IntegrationTraceExtensionsTests> logger, ISilverbackLogger silverbackLogger) = CreateLogger(LogLevel.Trace);

        silverbackLogger.LogConsumerTransactionAlreadyCommitted(CreateEnvelope());

        logger.Received(
            LogLevel.Trace,
            null,
            "Not committing consumer transaction because it was already committed. | EndpointName: test, BrokerMessageId: 42",
            1999);
    }

    [Fact]
    public void LogConsumerTransactionAlreadyAborted_ShouldLog()
    {
        (LoggerSubstitute<IntegrationTraceExtensionsTests> logger, ISilverbackLogger silverbackLogger) = CreateLogger(LogLevel.Trace);

        silverbackLogger.LogConsumerTransactionAlreadyAborted(CreateEnvelope());

        logger.Received(
            LogLevel.Trace,
            null,
            "Not aborting consumer transaction because it was already aborted. | EndpointName: test, BrokerMessageId: 42",
            1999);
    }

    [Fact]
    public void LogProcessingCanceledByConsumerStop_ShouldLog()
    {
        (LoggerSubstitute<IntegrationTraceExtensionsTests> logger, ISilverbackLogger silverbackLogger) = CreateLogger(LogLevel.Trace);

        silverbackLogger.LogProcessingCanceledByConsumerStop(CreateEnvelope(), new OperationCanceledException());

        logger.Received(
            LogLevel.Trace,
            typeof(OperationCanceledException),
            "Processing canceled by the consumer stop or by the end of the reading: rolling back the transaction. | EndpointName: test, BrokerMessageId: 42",
            1999);
    }

    [Fact]
    public void LogAllErrorPoliciesApplied_ShouldLog()
    {
        (LoggerSubstitute<IntegrationTraceExtensionsTests> logger, ISilverbackLogger silverbackLogger) = CreateLogger(LogLevel.Trace);

        silverbackLogger.LogAllErrorPoliciesApplied(CreateEnvelope());

        logger.Received(
            LogLevel.Trace,
            null,
            "All policies have been applied but the message(s) couldn't be successfully processed. The client will be disconnected, unless the consumer was already stopped. | EndpointName: test, BrokerMessageId: 42",
            1999);
    }

    [Fact]
    public void LogErrorPolicySkippedMaxFailedAttempts_ShouldLog()
    {
        (LoggerSubstitute<IntegrationTraceExtensionsTests> logger, ISilverbackLogger silverbackLogger) = CreateLogger(LogLevel.Trace);

        silverbackLogger.LogErrorPolicySkippedMaxFailedAttempts(CreateEnvelope(), "RetryErrorPolicy", 3, 2);

        logger.Received(
            LogLevel.Trace,
            null,
            "The RetryErrorPolicy will be skipped because the current failed attempts (3) exceeds the configured maximum attempts (2). | EndpointName: test, BrokerMessageId: 42",
            1999);
    }

    [Fact]
    public void LogErrorPolicySkippedExceptionNotIncluded_ShouldLog()
    {
        (LoggerSubstitute<IntegrationTraceExtensionsTests> logger, ISilverbackLogger silverbackLogger) = CreateLogger(LogLevel.Trace);

        silverbackLogger.LogErrorPolicySkippedExceptionNotIncluded(CreateEnvelope(), "RetryErrorPolicy", "TimeoutException");

        logger.Received(
            LogLevel.Trace,
            null,
            "The RetryErrorPolicy will be skipped because the TimeoutException is not in the list of handled exceptions. | EndpointName: test, BrokerMessageId: 42",
            1999);
    }

    [Fact]
    public void LogErrorPolicySkippedExceptionExcluded_ShouldLog()
    {
        (LoggerSubstitute<IntegrationTraceExtensionsTests> logger, ISilverbackLogger silverbackLogger) = CreateLogger(LogLevel.Trace);

        silverbackLogger.LogErrorPolicySkippedExceptionExcluded(CreateEnvelope(), "RetryErrorPolicy", "TimeoutException");

        logger.Received(
            LogLevel.Trace,
            null,
            "The RetryErrorPolicy will be skipped because the TimeoutException is in the list of excluded exceptions. | EndpointName: test, BrokerMessageId: 42",
            1999);
    }

    [Fact]
    public void LogErrorPolicySkippedApplyRule_ShouldLog()
    {
        (LoggerSubstitute<IntegrationTraceExtensionsTests> logger, ISilverbackLogger silverbackLogger) = CreateLogger(LogLevel.Trace);

        silverbackLogger.LogErrorPolicySkippedApplyRule(CreateEnvelope(), "RetryErrorPolicy");

        logger.Received(
            LogLevel.Trace,
            null,
            "The RetryErrorPolicy will be skipped because the apply rule evaluated to false. | EndpointName: test, BrokerMessageId: 42",
            1999);
    }

    [Fact]
    public void LogSequenceNoSubscribers_ShouldLog()
    {
        (LoggerSubstitute<IntegrationTraceExtensionsTests> logger, ISilverbackLogger silverbackLogger) = CreateLogger(LogLevel.Trace);

        silverbackLogger.LogSequenceNoSubscribers(CreateEnvelope(), new FakeSequence());

        logger.Received(
            LogLevel.Trace,
            null,
            "No subscribers for FakeSequence 'fake1'. | EndpointName: test, BrokerMessageId: 42",
            1999);
    }

    [Fact]
    public void LogSequenceSubscribersCompleted_ShouldLogFaultedTasksCount()
    {
        (LoggerSubstitute<IntegrationTraceExtensionsTests> logger, ISilverbackLogger silverbackLogger) = CreateLogger(LogLevel.Trace);
        Task faultedTask = Task.FromException(new InvalidOperationException());

        silverbackLogger.LogSequenceSubscribersCompleted(new FakeSequence(), [Task.CompletedTask, faultedTask, Task.CompletedTask]);

        logger.Received(
            LogLevel.Trace,
            null,
            "All FakeSequence 'fake1' subscribers completed. (sequence.IsCompleted=False, faultedTasks=1/3).",
            1999);
    }

    [Fact]
    public void LogSequenceProcessingCompletedNotOuterStart_ShouldLog()
    {
        (LoggerSubstitute<IntegrationTraceExtensionsTests> logger, ISilverbackLogger silverbackLogger) = CreateLogger(LogLevel.Trace);

        silverbackLogger.LogSequenceProcessingCompletedNotOuterStart(CreateEnvelope(), new FakeSequence());

        logger.Received(
            LogLevel.Trace,
            null,
            "FakeSequence 'fake1' processing has completed but it's not the beginning of the outer sequence. No action will be performed. | EndpointName: test, BrokerMessageId: 42",
            1999);
    }

    [Fact]
    public void LogSequenceStillPending_ShouldLogProcessingTask()
    {
        (LoggerSubstitute<IntegrationTraceExtensionsTests> logger, ISilverbackLogger silverbackLogger) = CreateLogger(LogLevel.Trace);
        Task processingTask = Task.CompletedTask;

        silverbackLogger.LogSequenceStillPending(CreateEnvelope(), new FakeSequence(), processingTask);

        logger.Received(
            LogLevel.Trace,
            null,
            $"FakeSequence 'fake1' processing seems completed but the sequence is still pending: ProcessingTask.Status=RanToCompletion, ProcessingTask.Id={processingTask.Id}) | EndpointName: test, BrokerMessageId: 42",
            1999);
    }

    [Fact]
    public void LogSequenceStillPending_ShouldLogNull_WhenProcessingTaskIsNull()
    {
        (LoggerSubstitute<IntegrationTraceExtensionsTests> logger, ISilverbackLogger silverbackLogger) = CreateLogger(LogLevel.Trace);

        silverbackLogger.LogSequenceStillPending(CreateEnvelope(), new FakeSequence(), null);

        logger.Received(
            LogLevel.Trace,
            null,
            "FakeSequence 'fake1' processing seems completed but the sequence is still pending: ProcessingTask.Status=(null), ProcessingTask.Id=(null)) | EndpointName: test, BrokerMessageId: 42",
            1999);
    }

    [Fact]
    public void LogSequenceEndedAwaitingProcessingTask_ShouldLog()
    {
        (LoggerSubstitute<IntegrationTraceExtensionsTests> logger, ISilverbackLogger silverbackLogger) = CreateLogger(LogLevel.Trace);

        silverbackLogger.LogSequenceEndedAwaitingProcessingTask(CreateEnvelope());

        logger.Received(
            LogLevel.Trace,
            null,
            "Sequence ended or aborted: awaiting processing task. | EndpointName: test, BrokerMessageId: 42",
            1999);
    }

    [Fact]
    public void LogSequenceEndedProcessingTaskCompleted_ShouldLog()
    {
        (LoggerSubstitute<IntegrationTraceExtensionsTests> logger, ISilverbackLogger silverbackLogger) = CreateLogger(LogLevel.Trace);

        silverbackLogger.LogSequenceEndedProcessingTaskCompleted(CreateEnvelope());

        logger.Received(
            LogLevel.Trace,
            null,
            "Sequence ended or aborted: processing task completed. | EndpointName: test, BrokerMessageId: 42",
            1999);
    }

    [Fact]
    public void LogSequenceProcessingAwaitingBeforeRethrow_ShouldLog()
    {
        (LoggerSubstitute<IntegrationTraceExtensionsTests> logger, ISilverbackLogger silverbackLogger) = CreateLogger(LogLevel.Trace);

        silverbackLogger.LogSequenceProcessingAwaitingBeforeRethrow(CreateEnvelope());

        logger.Received(
            LogLevel.Trace,
            null,
            "Awaiting sequence processing completed before rethrowing. | EndpointName: test, BrokerMessageId: 42",
            1999);
    }

    [Theory]
    [MemberData(nameof(GuardedLogMethods))]
    public void GuardedLogMethod_ShouldNotEvaluateArguments_WhenTracingIsDisabled(string methodName)
    {
        (_, ISilverbackLogger silverbackLogger) = CreateLogger(LogLevel.Debug);
        IInboundEnvelope envelope = Substitute.For<IInboundEnvelope>();
        ISequence sequence = Substitute.For<ISequence>();

        GuardedLogCalls[methodName].Invoke(silverbackLogger, envelope, sequence);

        envelope.ReceivedCalls().ShouldBeEmpty();
        sequence.ReceivedCalls().ShouldBeEmpty();
    }

    [Fact]
    public void LogConsumerTransactionCommitting_ShouldNotEvaluateArguments_WhenTracingIsDisabled()
    {
        (_, ISilverbackLogger silverbackLogger) = CreateLogger(LogLevel.Debug);
        IInboundEnvelope envelope = Substitute.For<IInboundEnvelope>();

        silverbackLogger.LogConsumerTransactionCommitting(envelope);

        _ = envelope.DidNotReceive().BrokerMessageIdentifier;
    }

    [Fact]
    public void LogConsumerTransactionCommitting_ShouldNotEvaluateArguments_WhenFixedLogLevelIsDisabled()
    {
        (_, ISilverbackLogger silverbackLogger) = CreateLogger(
            LogLevel.Information,
            levels => levels.SetLogLevel(IntegrationLogEvents.Tracing.EventId, LogLevel.Debug));
        IInboundEnvelope envelope = Substitute.For<IInboundEnvelope>();

        silverbackLogger.LogConsumerTransactionCommitting(envelope);

        _ = envelope.DidNotReceive().BrokerMessageIdentifier;
    }

    [Fact]
    public void LogSemaphoreAcquired_ShouldApplyTracingLogLevelOverride()
    {
        (LoggerSubstitute<IntegrationTraceExtensionsTests> logger, ISilverbackLogger silverbackLogger) = CreateLogger(
            LogLevel.Information,
            levels => levels.SetLogLevel(IntegrationLogEvents.Tracing.EventId, LogLevel.Warning));

        silverbackLogger.LogSemaphoreAcquired();

        logger.Received(LogLevel.Warning, null, "Semaphore acquired", 1999);
    }

    [Fact]
    public void LogConsumerTransactionAborting_ShouldApplyLogLevelOverrideBasedOnException()
    {
        (LoggerSubstitute<IntegrationTraceExtensionsTests> logger, ISilverbackLogger silverbackLogger) = CreateLogger(
            LogLevel.Information,
            levels => levels.SetLogLevel(
                IntegrationLogEvents.Tracing.EventId,
                (exception, logLevel) => exception is InvalidOperationException ? LogLevel.Warning : logLevel));

        silverbackLogger.LogConsumerTransactionAborting(CreateEnvelope(), new InvalidOperationException());

        logger.Received(
            LogLevel.Warning,
            typeof(InvalidOperationException),
            "Aborting consumer transaction... | EndpointName: test, BrokerMessageId: 42",
            1999);
    }

    [Fact]
    public void LogConsumerTransactionCommitting_ShouldApplyLogLevelOverrideBasedOnMessage()
    {
        (LoggerSubstitute<IntegrationTraceExtensionsTests> logger, ISilverbackLogger silverbackLogger) = CreateLogger(
            LogLevel.Information,
            levels => levels.SetLogLevel(
                IntegrationLogEvents.Tracing.EventId,
                (_, logLevel, message) =>
                    message.Value.Contains("BrokerMessageId: 42", StringComparison.Ordinal) ? LogLevel.Warning : logLevel));

        silverbackLogger.LogConsumerTransactionCommitting(CreateEnvelope());

        logger.Received(
            LogLevel.Warning,
            null,
            "Committing consumer transaction... | EndpointName: test, BrokerMessageId: 42",
            1999);
    }

    [Fact]
    public void LoggerMessages_ShouldShareTracingEvent() =>
        LoggerMessagesAssert.ShouldShareLogEvent(typeof(IntegrationTraceExtensions), IntegrationLogEvents.Tracing);

    private static (LoggerSubstitute<IntegrationTraceExtensionsTests> Logger, ISilverbackLogger SilverbackLogger) CreateLogger(
        LogLevel minLevel,
        Action<LogLevelConfigurator>? configureLevels = null)
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services => services
            .AddLoggerSubstitute(minLevel)
            .AddSilverback()
            .WithLogLevels(levels => configureLevels?.Invoke(levels))
            .WithConnectionToMessageBroker());

        return (
            (LoggerSubstitute<IntegrationTraceExtensionsTests>)serviceProvider.GetRequiredService<ILogger<IntegrationTraceExtensionsTests>>(),
            serviceProvider.GetRequiredService<ISilverbackLogger<IntegrationTraceExtensionsTests>>());
    }

    private static InboundEnvelope CreateEnvelope() =>
        new(
            Stream.Null,
            null,
            TestConsumerEndpoint.GetDefault(),
            Substitute.For<IConsumer>(),
            new TestOffset("a", "42"));
}
