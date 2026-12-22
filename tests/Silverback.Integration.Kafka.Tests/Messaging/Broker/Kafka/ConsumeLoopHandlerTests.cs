// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Confluent.Kafka;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using Silverback.Collections;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Messaging.Broker.Kafka;
using Silverback.Messaging.Configuration.Kafka;
using Silverback.Messaging.Consuming.KafkaOffsetStore;
using Silverback.Tests.Integration.Kafka.TestTypes;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Messaging.Broker.Kafka;

public class ConsumeLoopHandlerTests
{
    private const string ConsumeLoopStartingEventName = "Silverback.Integration.Kafka_Tracing_ConsumeLoopStarting";

    private const string ConsumeLoopStoppedEventName = "Silverback.Integration.Kafka_Tracing_ConsumeLoopStopped";

    private const string ConsumeLoopHandlerDisposingEventName = "Silverback.Integration.Kafka_Tracing_ConsumeLoopHandlerDisposing";

    private const string ConsumerReconnectTriggeredEventName = "Silverback.Integration_Tracing_ConsumerReconnectTriggered";

    private const string ConsumerReconnectIgnoredEventName = "Silverback.Integration_Tracing_ConsumerReconnectIgnored";

    private const string ConsumerStopIgnoredEventName = "Silverback.Integration_Tracing_ConsumerStopIgnored";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Start_ShouldNotStartAnotherLoop_WhenAlreadyConsuming()
    {
        using LoopFixture fixture = new();
        await fixture.StartConsumerWithBlockedPollAsync();

        fixture.Handler.Start();
        Task stopping = fixture.Handler.Stopping;
        await fixture.WaitForPollsAsync(1);

        fixture.Handler.Start();

        fixture.Handler.IsConsuming.ShouldBeTrue();
        fixture.Handler.Stopping.ShouldBeSameAs(stopping);

        await fixture.Handler.StopAsync().WaitAsync(Timeout);

        stopping.IsCompleted.ShouldBeTrue();

        // The loop of the handler and the one of the consumer
        fixture.Logger.Count(ConsumeLoopStartingEventName).ShouldBe(2);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The function completes before the disposal")]
    public async Task Start_ShouldNotFlowCurrentIncarnationAndActivityIntoLoop()
    {
        using LoopFixture fixture = new();
        using Activity activity = new Activity("caller").Start();
        ChannelIncarnation callerIncarnation = new(Substitute.For<IConsumer>());
        TaskCompletionSource<(ChannelIncarnation? Incarnation, Activity? Activity)> poll =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.EnqueuePoll(() =>
        {
            poll.TrySetResult((ChannelIncarnation.Current, Activity.Current));

            return null;
        });

        await callerIncarnation.RunAsync(() => fixture.Consumer.StartAsync().AsTask()).WaitAsync(Timeout);

        (ChannelIncarnation? currentIncarnation, Activity? currentActivity) = await poll.Task.WaitAsync(Timeout);
        currentIncarnation.ShouldBeNull();
        currentActivity.ShouldBeNull();
    }

    [Fact]
    public void WaitUntilCurrentPollCompletesAsync_ShouldReturnCompletedTask_WhenNotConsuming()
    {
        using LoopFixture fixture = new();

        Task result = fixture.Handler.WaitUntilCurrentPollCompletesAsync();

        result.ShouldBeSameAs(Task.CompletedTask);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The poll is released before the event is disposed.")]
    public async Task WaitUntilCurrentPollCompletesAsync_ShouldCompleteAllWaits_WhenPendingPollCompletes()
    {
        using LoopFixture fixture = new();
        await fixture.StartConsumerWithBlockedPollAsync();
        TaskCompletionSource<bool> pollEntered = NewSignal();
        using ManualResetEventSlim releasePoll = new();
        fixture.EnqueuePoll(() =>
        {
            pollEntered.TrySetResult(true);
            releasePoll.Wait(Timeout);

            return null;
        });

        fixture.Handler.Start();
        await pollEntered.Task.WaitAsync(Timeout);

        Task firstWait = fixture.Handler.WaitUntilCurrentPollCompletesAsync();
        Task secondWait = fixture.Handler.WaitUntilCurrentPollCompletesAsync();

        firstWait.IsCompleted.ShouldBeFalse();
        secondWait.IsCompleted.ShouldBeFalse();

        releasePoll.Set();

        await Task.WhenAll(firstWait, secondWait).WaitAsync(Timeout);
        fixture.Handler.IsConsuming.ShouldBeTrue();
    }

    [Fact]
    public void Dispose_ShouldDoNothing_WhenAlreadyDisposed()
    {
        using LoopFixture fixture = new();

        fixture.Handler.Dispose();
        fixture.Handler.Dispose();

        fixture.Logger.Count(ConsumeLoopHandlerDisposingEventName).ShouldBe(1);
        Should.Throw<ObjectDisposedException>(fixture.Handler.Start);
    }

    [Fact]
    public async Task Start_ShouldKeepPolling_WhenConsumeIsCanceledWhileNotStopping()
    {
        using LoopFixture fixture = new();
        await fixture.StartConsumerWithBlockedPollAsync();
        OperationCanceledException exception = new("canceled poll");
        TaskCompletionSource<bool> nextPollStarted = NewSignal();
        fixture.EnqueuePoll(() => throw exception);
        fixture.EnqueuePoll(() =>
        {
            nextPollStarted.TrySetResult(true);

            return null;
        });

        fixture.Handler.Start();
        await nextPollStarted.Task.WaitAsync(Timeout);

        fixture.Handler.IsConsuming.ShouldBeTrue();
        fixture.Handler.Stopping.IsCompleted.ShouldBeFalse();
        fixture.Logger.Exceptions(KafkaLogEvents.ConsumingCanceled.EventId.Name).ShouldBe([exception]);
        fixture.Logger.Count(KafkaLogEvents.KafkaExceptionAutoRecovery.EventId.Name).ShouldBe(0);
        fixture.Logger.Count(KafkaLogEvents.KafkaExceptionNoAutoRecovery.EventId.Name).ShouldBe(0);
        await fixture.Client.DidNotReceive().DisconnectAsync();
    }

    [Fact]
    public async Task Start_ShouldStopLoopAndDisconnectWithoutRecovery_WhenConsumeFailsAndAutoRecoveryIsDisabled()
    {
        using LoopFixture fixture = new(enableAutoRecovery: false);
        KafkaException exception = new(ErrorCode.Local_Fatal);
        fixture.EnqueuePoll(() => throw exception);

        await fixture.StartConsumerAsync();
        await fixture.Disconnected.Task.WaitAsync(Timeout);
        await fixture.Consumer.StopAsync().AsTask().WaitAsync(Timeout);
        await AsyncTestingUtil.WaitAsync(() => fixture.Logger.Count(ConsumeLoopStoppedEventName) > 0, Timeout);

        fixture.Logger.Exceptions(KafkaLogEvents.KafkaExceptionNoAutoRecovery.EventId.Name).ShouldBe([exception]);
        fixture.Logger.Count(KafkaLogEvents.KafkaExceptionAutoRecovery.EventId.Name).ShouldBe(0);
        fixture.Logger.Count(ConsumerReconnectTriggeredEventName).ShouldBe(0);
        fixture.Logger.Count(ConsumeLoopStoppedEventName).ShouldBe(1);
        await fixture.Client.Received(1).DisconnectAsync();
    }

    [Fact]
    public async Task Start_ShouldStopLoopAndReconnect_WhenNothingIsConsumedWithinStallDetectionThreshold()
    {
        using LoopFixture fixture = new(stallDetectionThreshold: TimeSpan.FromMilliseconds(1));

        await fixture.StartConsumerAsync();
        await fixture.Reconnected.Task.WaitAsync(Timeout);
        await AsyncTestingUtil.WaitAsync(() => fixture.Logger.Count(ConsumeLoopStoppedEventName) > 0, Timeout);

        fixture.Logger.Count(KafkaLogEvents.StaleConsumer.EventId.Name).ShouldBe(1);
        fixture.Logger.Count(ConsumerReconnectTriggeredEventName).ShouldBe(1);
        fixture.Logger.Count(ConsumeLoopStoppedEventName).ShouldBe(1);
        await fixture.Client.Received(1).ReconnectAsync();

        // The client is disconnected by the reconnection only
        await fixture.Client.DidNotReceive().DisconnectAsync();
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The polls complete before the disposal")]
    public async Task Start_ShouldNotReconnect_WhenStallIsDetectedAfterConsumerWasRestarted()
    {
        using LoopFixture fixture = new(stallDetectionThreshold: TimeSpan.FromMilliseconds(1));
        using ManualResetEventSlim releaseStalledPoll = new();
        using ManualResetEventSlim releaseRestartedPoll = new();
        Task stalledPolling = fixture.EnqueueBlockingPoll(releaseStalledPoll);
        Task restartedPolling = fixture.EnqueueBlockingPoll(releaseRestartedPoll);
        await fixture.StartConsumerAsync();

        try
        {
            await stalledPolling.WaitAsync(Timeout);
            await Task.Delay(10);

            // The loop started by the restart waits for the stalled one
            await fixture.RestartConsumerAsync();
            releaseStalledPoll.Set();
            await restartedPolling.WaitAsync(Timeout);

            fixture.Logger.Count(KafkaLogEvents.StaleConsumer.EventId.Name).ShouldBe(1);
            fixture.Logger.Count(ConsumerReconnectIgnoredEventName).ShouldBe(1);
            await fixture.Client.DidNotReceive().ReconnectAsync();
        }
        finally
        {
            releaseStalledPoll.Set();

            // Stopped first, not to detect a stall as soon as it's released
            await fixture.Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);
            releaseRestartedPoll.Set();
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The poll completes before the disposal")]
    public async Task Start_ShouldNeitherReconnectNorDisconnect_WhenHandlingResultFailsAfterConsumerWasStopped(
        bool enableAutoRecovery,
        bool isRestarted)
    {
        using LoopFixture fixture = new(enableAutoRecovery);
        using ManualResetEventSlim releasePoll = new();
        TaskCompletionSource<bool> pollStarted = NewSignal();
        fixture.EnqueuePoll(() =>
        {
            pollStarted.TrySetResult(true);
            releasePoll.Wait(Timeout);

            // Without topic, to fail while tracking its offset
            return new ConsumeResult<byte[]?, byte[]?>();
        });
        await fixture.StartConsumerAsync();

        try
        {
            await pollStarted.Task.WaitAsync(Timeout);
            await fixture.Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);

            if (isRestarted)
                await fixture.StartConsumerAsync();
        }
        finally
        {
            releasePoll.Set();
        }

        await AsyncTestingUtil.WaitAsync(() => fixture.Logger.Count(ConsumeLoopStoppedEventName) > 0, Timeout);

        // The stop isn't even requested, or it would be ignored and logged
        fixture.Logger.Count(ConsumeLoopStoppedEventName).ShouldBe(1);
        fixture.Logger.Count(KafkaLogEvents.KafkaExceptionNoAutoRecovery.EventId.Name).ShouldBe(enableAutoRecovery ? 0 : 1);
        fixture.Logger.Count(KafkaLogEvents.KafkaExceptionAutoRecovery.EventId.Name).ShouldBe(enableAutoRecovery ? 1 : 0);
        fixture.Logger.Count(ConsumerReconnectIgnoredEventName).ShouldBe(enableAutoRecovery ? 1 : 0);
        fixture.Logger.Count(ConsumerStopIgnoredEventName).ShouldBe(0);
        await fixture.Client.DidNotReceive().DisconnectAsync();
        await fixture.Client.DidNotReceive().ReconnectAsync();
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The poll completes before the disposal")]
    public async Task Start_ShouldNotRestorePartitions_WhenStopIsRequestedWhileWaitingForPreviousLoop()
    {
        using LoopFixture fixture = new();
        using ManualResetEventSlim releasePoll = new();
        int assignmentReads = 0;
        Task polling = fixture.EnqueueBlockingPoll(releasePoll);
        await fixture.StartConsumerAsync();

        try
        {
            await polling.WaitAsync(Timeout);
            await fixture.RestartConsumerAsync();
            fixture.Client.Assignment.Returns(_ =>
            {
                Interlocked.Increment(ref assignmentReads);

                return [];
            });

            // The state of an accepted stop request that isn't carried out yet
            fixture.Consumer.CancelProcessingTokenForTest();
            releasePoll.Set();
            await AsyncTestingUtil.WaitAsync(() => fixture.Logger.Count(ConsumeLoopStoppedEventName) > 1, Timeout);

            fixture.Logger.Count(ConsumeLoopStoppedEventName).ShouldBe(2);
            assignmentReads.ShouldBe(0);
        }
        finally
        {
            releasePoll.Set();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The poll completes before the disposal")]
    public async Task Start_ShouldNeitherReconnectNorDisconnect_WhenConsumeFailsAfterConsumerWasRestarted(bool enableAutoRecovery)
    {
        using LoopFixture fixture = new(enableAutoRecovery);
        using ManualResetEventSlim releasePoll = new();
        TaskCompletionSource<bool> pollStarted = NewSignal();
        fixture.EnqueuePoll(() =>
        {
            pollStarted.TrySetResult(true);
            releasePoll.Wait(Timeout);

            throw new KafkaException(ErrorCode.Local_Fatal);
        });
        await fixture.StartConsumerAsync();

        try
        {
            await pollStarted.Task.WaitAsync(Timeout);
            await fixture.RestartConsumerAsync();
        }
        finally
        {
            releasePoll.Set();
        }

        await AsyncTestingUtil.WaitAsync(() => fixture.Logger.Count(ConsumeLoopStartingEventName) > 1, Timeout);

        // The failure is caused by the stop
        fixture.Logger.Count(ConsumeLoopStartingEventName).ShouldBe(2);
        fixture.Logger.Count(ConsumeLoopStoppedEventName).ShouldBe(1);
        fixture.Logger.Count(KafkaLogEvents.ConsumingCanceled.EventId.Name).ShouldBe(1);
        fixture.Logger.Count(KafkaLogEvents.KafkaExceptionAutoRecovery.EventId.Name).ShouldBe(0);
        fixture.Logger.Count(KafkaLogEvents.KafkaExceptionNoAutoRecovery.EventId.Name).ShouldBe(0);
        await fixture.Client.DidNotReceive().DisconnectAsync();
        await fixture.Client.DidNotReceive().ReconnectAsync();
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The poll completes before the disposal")]
    public async Task Start_ShouldEndLoopWithoutHandlingFailure_WhenConsumeFailsBecauseStopIsRequested()
    {
        using LoopFixture fixture = new();
        using ManualResetEventSlim releasePoll = new();
        TaskCompletionSource<bool> pollStarted = NewSignal();
        fixture.EnqueuePoll(() =>
        {
            pollStarted.TrySetResult(true);
            releasePoll.Wait(Timeout);

            throw new InvalidOperationException("The consumer is not connected.");
        });
        await fixture.StartConsumerAsync();

        try
        {
            await pollStarted.Task.WaitAsync(Timeout);

            // The state of an accepted stop request that isn't carried out yet
            fixture.Consumer.CancelProcessingTokenForTest();
            releasePoll.Set();

            // The loop ends by itself, since the consumer isn't stopped yet
            await AsyncTestingUtil.WaitAsync(() => fixture.Logger.Count(ConsumeLoopStoppedEventName) > 0, Timeout);
            fixture.Logger.Count(ConsumeLoopStoppedEventName).ShouldBe(1);
            fixture.Logger.Count(KafkaLogEvents.ConsumingCanceled.EventId.Name).ShouldBe(1);
            fixture.Logger.Count(KafkaLogEvents.KafkaExceptionAutoRecovery.EventId.Name).ShouldBe(0);
        }
        finally
        {
            releasePoll.Set();
        }

        await fixture.Client.DidNotReceive().ReconnectAsync();
    }

    [Fact]
    public async Task Start_ShouldKeepPolling_WhenStallDetectionThresholdIsNotExceeded()
    {
        using LoopFixture fixture = new(stallDetectionThreshold: TimeSpan.FromHours(1));
        await fixture.StartConsumerWithBlockedPollAsync();

        fixture.Handler.Start();
        await fixture.WaitForPollsAsync(3);

        fixture.Handler.IsConsuming.ShouldBeTrue();
        fixture.Handler.Stopping.IsCompleted.ShouldBeFalse();
        fixture.Logger.Count(KafkaLogEvents.StaleConsumer.EventId.Name).ShouldBe(0);
        await fixture.Client.DidNotReceive().DisconnectAsync();
    }

    private static TaskCompletionSource<bool> NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class LoopFixture : IDisposable
    {
        private readonly BlockingCollection<Func<ConsumeResult<byte[]?, byte[]?>?>> _polls = [];

        private readonly ConsumerChannelsManager _channels;

        private readonly ManualResetEventSlim _releaseConsumerPoll = new();

        private int _pollsCount;

        [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
        [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "Disposed with the fixture")]
        public LoopFixture(bool enableAutoRecovery = true, TimeSpan? stallDetectionThreshold = null)
        {
            Client = Substitute.For<IConfluentConsumerWrapper>();
            Client.Initialized.Returns(new AsyncEvent<BrokerClient>());
            Client.Disconnecting.Returns(new AsyncEvent<BrokerClient>());
            Client.Status.Returns(ClientStatus.Initialized);
            Client.Assignment.Returns([]);

            Client.Consume(Arg.Any<TimeSpan>()).Returns(call =>
            {
                Interlocked.Increment(ref _pollsCount);

                return _polls.TryTake(out Func<ConsumeResult<byte[]?, byte[]?>?>? poll, call.Arg<TimeSpan>()) ? poll() : null;
            });

            Client.DisconnectAsync().Returns(_ =>
            {
                Disconnected.TrySetResult(true);

                return ValueTask.CompletedTask;
            });

            Client.ReconnectAsync().Returns(_ =>
            {
                Reconnected.TrySetResult(true);

                return ValueTask.CompletedTask;
            });

            IBrokerClientCallbacksInvoker callbacksInvoker = Substitute.For<IBrokerClientCallbacksInvoker>();

            Consumer = new TestKafkaConsumer(
                "consumer",
                Client,
                new KafkaConsumerConfiguration
                {
                    GroupId = "tests",
                    EnableAutoRecovery = enableAutoRecovery,
                    StallDetectionThreshold = stallDetectionThreshold,
                    PollingTimeout = TimeSpan.FromMilliseconds(10),
                    Endpoints = new ValueReadOnlyCollection<KafkaConsumerEndpointConfiguration>(
                    [
                        new KafkaConsumerEndpointConfiguration
                        {
                            TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>([new TopicPartitionOffset("topic", Partition.Any, Offset.Unset)])
                        }
                    ])
                },
                Substitute.For<IBrokerBehaviorsProvider<IConsumerBehavior>>(),
                callbacksInvoker,
                Substitute.For<IKafkaOffsetStoreFactory>(),
                ServiceProviderHelper.GetSubstitute(),
                Logger);

            _channels = new ConsumerChannelsManager(Consumer, callbacksInvoker, Logger);
            Handler = new ConsumeLoopHandler(Consumer, _channels, new OffsetsTracker(), Logger);
        }

        public IConfluentConsumerWrapper Client { get; }

        public TestKafkaConsumer Consumer { get; }

        public ConsumeLoopHandler Handler { get; }

        public CapturingLogger Logger { get; } = new();

        public TaskCompletionSource<bool> Disconnected { get; } = NewSignal();

        public TaskCompletionSource<bool> Reconnected { get; } = NewSignal();

        // Starts the polling loop of the consumer, which isn't the one of the handler
        public Task StartConsumerAsync() => Consumer.StartAsync().AsTask().WaitAsync(Timeout);

        // Lets only the handler take the next polls: its loop polls only while the consumer is started
        public async Task StartConsumerWithBlockedPollAsync()
        {
            Task polling = EnqueueBlockingPoll(_releaseConsumerPoll);
            await StartConsumerAsync();
            await polling.WaitAsync(Timeout);
            Interlocked.Exchange(ref _pollsCount, 0);
        }

        // Doesn't wait for the current poll of the loop being stopped
        public async Task RestartConsumerAsync()
        {
            await Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);
            await StartConsumerAsync();
        }

        public void EnqueuePoll(Func<ConsumeResult<byte[]?, byte[]?>?> poll) => _polls.Add(poll);

        // Returns a task completed when the poll starts
        public Task EnqueueBlockingPoll(ManualResetEventSlim release)
        {
            TaskCompletionSource<bool> pollStarted = NewSignal();
            EnqueuePoll(() =>
            {
                pollStarted.TrySetResult(true);
                release.Wait(Timeout);

                return null;
            });

            return pollStarted.Task;
        }

        public async Task WaitForPollsAsync(int count)
        {
            using CancellationTokenSource timeout = new(Timeout);

            while (_pollsCount < count)
            {
                await Task.Delay(1, timeout.Token);
            }
        }

        public void Dispose()
        {
            _releaseConsumerPoll.Set();
            Handler.Dispose();
            _channels.Dispose();
            Consumer.Dispose();
            _polls.Dispose();
            _releaseConsumerPoll.Dispose();
        }
    }

    private sealed class CapturingLogger : ISilverbackLogger<KafkaConsumer>, ILogger
    {
        private readonly ConcurrentQueue<(string? EventName, Exception? Exception)> _entries = new();

        public ILogger InnerLogger => this;

        public int Count(string? eventName) => _entries.Count(entry => entry.EventName == eventName);

        public Exception?[] Exceptions(string? eventName) =>
            [.. _entries.Where(entry => entry.EventName == eventName).Select(entry => entry.Exception)];

        public bool IsEnabled(LogEvent logEvent) => true;

        public bool IsEnabled(LogLevel logLevel) => true;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            _entries.Enqueue((eventId.Name, exception));
    }
}
