// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Broker;
using Silverback.Util;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Broker;

// The lifecycle calls made by the code processing the messages. Like the actual consumers, whose stop waits for the processing, the
// consumer is drained only once the calling processing is completed.
public partial class ConsumerTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StopAsync_ShouldStopConsumerWithoutWaiting_WhenCalledByProcessing(bool waitUntilStopped)
    {
        using TestConsumer consumer = CreateConsumer();
        await consumer.StartAsync().AsTask().WaitAsync(Timeout);
        bool isTokenCanceled = false;

        await ProcessAsync(consumer, async () =>
        {
            CancellationToken processingToken = consumer.ProcessingToken;
            await consumer.StopAsync(waitUntilStopped);
            isTokenCanceled = processingToken.IsCancellationRequested;
        });

        // No further message is processed, even if the consumer isn't stopped yet
        isTokenCanceled.ShouldBeTrue();
        await WaitUntilAsync(() => consumer.StatusInfo.Status == ConsumerStatus.Stopped);
        consumer.Started.ShouldBeFalse();
        consumer.StopCalls.ShouldBe(1);
        consumer.DrainCalls.ShouldBe(waitUntilStopped ? 1 : 0);
    }

    [Fact]
    public async Task StopForShutdownAsync_ShouldNotWait_WhenCalledByProcessing()
    {
        using TestConsumer consumer = CreateConsumer();
        await consumer.StartAsync().AsTask().WaitAsync(Timeout);
        CancellationToken processingToken = consumer.ProcessingToken;

        await ProcessAsync(consumer, async () => await ((IConsumerShutdownHandler)consumer).StopForShutdownAsync());

        processingToken.IsCancellationRequested.ShouldBeTrue();
        await WaitUntilAsync(() => consumer.StatusInfo.Status == ConsumerStatus.Stopped);
        consumer.Started.ShouldBeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopAsync_ShouldNotWait_WhenCalledByProcessingWhileStartOrStopIsInProgress(bool isStarting)
    {
        using TestConsumer consumer = CreateConsumer();
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task pendingCall;

        if (isStarting)
        {
            // E.g. the messages are processed as soon as the first channel is started
            consumer.StartGate = release.Task;
            pendingCall = consumer.StartAsync().AsTask();
        }
        else
        {
            await consumer.StartAsync().AsTask().WaitAsync(Timeout);
            consumer.StopGate = release.Task;
            pendingCall = consumer.StopAsync().AsTask();
        }

        CancellationToken processingToken = consumer.ProcessingToken;
        await ProcessAsync(consumer, async () => await consumer.StopAsync());

        // No further message is processed, even if the stop waits for the call in progress
        pendingCall.IsCompleted.ShouldBeFalse();
        processingToken.IsCancellationRequested.ShouldBeTrue();

        release.SetResult();
        await pendingCall.WaitAsync(Timeout);

        await WaitUntilAsync(() => consumer is { Started: false, StatusInfo.Status: ConsumerStatus.Stopped });
        consumer.StopCalls.ShouldBe(1);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The function completes before the disposal")]
    public async Task StartAsync_ShouldStartConsumerWithoutWaiting_WhenCalledByProcessingBeingAwaitedByStop()
    {
        using TestConsumer consumer = CreateConsumer();
        await consumer.StartAsync().AsTask().WaitAsync(Timeout);
        Task stopping = Task.CompletedTask;

        await ProcessAsync(consumer, async () =>
        {
            stopping = Task.Run(async () => await consumer.StopAsync());
            await WaitUntilAsync(() => consumer.DrainCalls == 1);
            await consumer.StartAsync();
            consumer.StartCalls.ShouldBe(1);
        });
        await stopping.WaitAsync(Timeout);

        await WaitUntilAsync(() => consumer.Started);
        consumer.StartCalls.ShouldBe(2);
    }

    [Fact]
    public async Task StopAsyncAndStartAsync_ShouldBeCarriedOutWithoutCurrentIncarnation_WhenCalledByProcessing()
    {
        using TestConsumer consumer = CreateConsumer();
        await consumer.StartAsync().AsTask().WaitAsync(Timeout);
        TaskCompletionSource releaseStop = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<ChannelIncarnation?> currentInStop = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<ChannelIncarnation?> currentInStart = new(TaskCreationOptions.RunContinuationsAsynchronously);

        consumer.StopGate = releaseStop.Task;
        consumer.StopCoreCallback = () => currentInStop.TrySetResult(ChannelIncarnation.Current);
        consumer.StartCoreCallback = () => currentInStart.TrySetResult(ChannelIncarnation.Current);

        await ProcessAsync(
            consumer,
            async () =>
            {
                await consumer.StopAsync();
                await consumer.StartAsync();
            });
        releaseStop.SetResult();

        (await currentInStop.Task.WaitAsync(Timeout)).ShouldBeNull();
        (await currentInStart.Task.WaitAsync(Timeout)).ShouldBeNull();
    }

    [Fact]
    public async Task StartAsync_ShouldLogFailure_WhenCalledByProcessingWhileClientIsNotConnected()
    {
        IBrokerClient client = CreateClientSubstitute();
        client.Status.Returns(ClientStatus.Disconnected);
        using TestConsumer consumer = CreateConsumer(client);

        await ProcessAsync(consumer, async () => await consumer.StartAsync());

        await AsyncTestingUtil.WaitAsync(
            () =>
            {
                ReceivedStartError();

                return true;
            },
            Timeout);
        ReceivedStartError();
        consumer.StartCalls.ShouldBe(0);

        void ReceivedStartError() => consumer.Logger.Received(LogLevel.Error, typeof(InvalidOperationException));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StopAsyncAndStartAsync_ShouldBeCarriedOutInOrder_WhenCalledByProcessing(bool isStoppedLast)
    {
        using TestConsumer consumer = CreateConsumer();
        await consumer.StartAsync().AsTask().WaitAsync(Timeout);

        await ProcessAsync(consumer, async () =>
        {
            await consumer.StopAsync();
            await consumer.StartAsync();

            if (isStoppedLast)
                await consumer.StopAsync();
        });

        await WaitUntilAsync(() => consumer.StartCalls == 2);
        await WaitUntilAsync(() => consumer.Started != isStoppedLast && !consumer.Starting && !consumer.Stopping);
        consumer.StopCalls.ShouldBe(isStoppedLast ? 2 : 1);
    }

    // The calls of the processing take their place before returning, whatever delays them
    [Theory]
    [InlineData(true, 1)]
    [InlineData(true, 2)]
    [InlineData(false, 1)]
    [InlineData(false, 2)]
    public async Task StopAsyncAndStartAsync_ShouldPrecedeLaterCallByOtherCode_WhenCalledByProcessing(bool isStoppedLast, int stopCalls)
    {
        using TestConsumer consumer = CreateConsumer();
        await consumer.StartAsync().AsTask().WaitAsync(Timeout);
        TaskCompletionSource releaseStop = new(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.StopGate = releaseStop.Task;

        await ProcessAsync(consumer, async () =>
        {
            for (int i = 0; i < stopCalls; i++)
            {
                await consumer.StopAsync();
            }

            if (isStoppedLast)
                await consumer.StartAsync();
        });
        Task laterCall = isStoppedLast ? consumer.StopAsync().AsTask() : consumer.StartAsync().AsTask();
        laterCall.IsCompleted.ShouldBeFalse();
        releaseStop.SetResult();
        await laterCall.WaitAsync(Timeout);

        consumer.Started.ShouldBe(!isStoppedLast);
        consumer.StartCalls.ShouldBe(2);
        consumer.StopCalls.ShouldBe(isStoppedLast ? 2 : 1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The function completes before the disposal")]
    public async Task StopAsync_ShouldDropPendingReconnect_WhenCalledByProcessing(bool isStopInProgress)
    {
        using TestConsumer consumer = CreateConsumer();
        Task reconnected = SetupReconnect(consumer);
        await consumer.StartAsync().AsTask().WaitAsync(Timeout);
        TaskCompletionSource releaseStop = new(TaskCreationOptions.RunContinuationsAsynchronously);

        if (isStopInProgress)
            consumer.StopGate = releaseStop.Task;

        await ProcessAsync(consumer, async () =>
        {
            await consumer.TriggerReconnectAsync();
            await WaitUntilAsync(() => consumer.StopCalls == 1);
            await consumer.StopAsync();
        });
        releaseStop.SetResult();

        await WaitUntilIgnoredAsync(consumer, isReconnect: true);
        await WaitUntilAsync(() => consumer.StatusInfo.Status == ConsumerStatus.Stopped);
        reconnected.IsCompleted.ShouldBeFalse();
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The function completes before the disposal")]
    public async Task StopAsync_ShouldNotCancelProcessingOfNextStart_WhenCalledByOutdatedProcessing()
    {
        using TestConsumer consumer = CreateConsumer();
        await consumer.StartAsync().AsTask().WaitAsync(Timeout);
        ChannelIncarnation outdatedIncarnation = new(consumer);
        TaskCompletionSource releaseStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await consumer.StopAsync(false).AsTask().WaitAsync(Timeout);
        consumer.StartGate = releaseStart.Task;
        Task starting = consumer.StartAsync().AsTask();
        CancellationToken nextProcessingToken = consumer.ProcessingToken;

        await outdatedIncarnation.RunAsync(async () => await consumer.StopAsync()).WaitAsync(Timeout);
        nextProcessingToken.IsCancellationRequested.ShouldBeFalse();
        releaseStart.SetResult();
        await starting.WaitAsync(Timeout);

        // The stop is carried out anyway, as if it was called from outside
        await WaitUntilAsync(() => consumer.StopCalls == 2 && !consumer.Started);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The function completes before the disposal")]
    public async Task StopAsync_ShouldWait_WhenCalledByWorkOutlivingProcessing()
    {
        using TestConsumer consumer = CreateConsumer();
        await consumer.StartAsync().AsTask().WaitAsync(Timeout);
        TaskCompletionSource releaseWork = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseDrain = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task work = Task.CompletedTask;

        ChannelIncarnation incarnation = await ProcessAsync(consumer, () =>
        {
            work = Task.Run(async () =>
            {
                await releaseWork.Task;
                await consumer.StopAsync();
            });

            return Task.CompletedTask;
        });
        await incarnation.Dead.WaitAsync(Timeout);
        consumer.DrainGate = releaseDrain.Task;
        releaseWork.SetResult();
        await WaitUntilAsync(() => consumer.DrainCalls == 1);

        work.IsCompleted.ShouldBeFalse();
        releaseDrain.SetResult();
        await work.WaitAsync(Timeout);
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The function completes before the disposal")]
    public async Task StartAsync_ShouldWait_WhenCalledByWorkOutlivingProcessing()
    {
        using TestConsumer consumer = CreateConsumer();
        await consumer.StartAsync().AsTask().WaitAsync(Timeout);
        await consumer.StopAsync().AsTask().WaitAsync(Timeout);
        TaskCompletionSource releaseWork = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task work = Task.CompletedTask;

        ChannelIncarnation incarnation = await ProcessAsync(
            consumer,
            () =>
            {
                work = Task.Run(async () =>
                {
                    await releaseWork.Task;
                    await consumer.StartAsync();
                });

                return Task.CompletedTask;
            });
        await incarnation.Dead.WaitAsync(Timeout);
        consumer.StartGate = releaseStart.Task;
        releaseWork.SetResult();
        await WaitUntilAsync(() => consumer.StartCalls == 2);

        work.IsCompleted.ShouldBeFalse();

        releaseStart.SetResult();
        await work.WaitAsync(Timeout);
        consumer.Started.ShouldBeTrue();
    }

    [Fact]
    public async Task StopAsync_ShouldWait_WhenCalledByProcessingOfAnotherConsumer()
    {
        using TestConsumer consumer = CreateConsumer();
        using TestConsumer otherConsumer = CreateConsumer();
        await consumer.StartAsync().AsTask().WaitAsync(Timeout);
        bool isStopped = false;

        await ProcessAsync(otherConsumer, async () =>
        {
            await consumer.StopAsync();
            isStopped = !consumer.Started;
        });

        isStopped.ShouldBeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TriggerReconnectAsync_ShouldBeIgnored_WhenCalledByProcessingOutdatedByStop(bool isStartedAgain)
    {
        using TestConsumer consumer = CreateConsumer();
        Task reconnected = SetupReconnect(consumer);
        await consumer.StartAsync().AsTask().WaitAsync(Timeout);

        await ProcessAsync(consumer, async () =>
        {
            // By someone else, not by the processing
            await DetachedTask.RunAsync(async () =>
            {
                await consumer.StopAsync(false);

                if (isStartedAgain)
                    await consumer.StartAsync();
            });
            await consumer.TriggerReconnectAsync();
        });

        await WaitUntilIgnoredAsync(consumer, isReconnect: true);
        consumer.Started.ShouldBe(isStartedAgain);
        consumer.ProcessingToken.IsCancellationRequested.ShouldBe(!isStartedAgain);
        reconnected.IsCompleted.ShouldBeFalse();
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The function completes before the disposal")]
    public async Task TriggerReconnectAsync_ShouldReconnect_WhenCalledByWorkOutlivingProcessing()
    {
        using TestConsumer consumer = CreateConsumer();
        Task reconnected = SetupReconnect(consumer);
        await consumer.StartAsync().AsTask().WaitAsync(Timeout);
        TaskCompletionSource releaseWork = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task work = Task.CompletedTask;

        ChannelIncarnation incarnation = await ProcessAsync(consumer, () =>
        {
            work = Task.Run(async () =>
            {
                await releaseWork.Task;
                await consumer.TriggerReconnectAsync();
            });

            return Task.CompletedTask;
        });
        await incarnation.Dead.WaitAsync(Timeout);
        await consumer.StopAsync().AsTask().WaitAsync(Timeout);
        await consumer.StartAsync().AsTask().WaitAsync(Timeout);
        reconnected.IsCompleted.ShouldBeFalse();
        releaseWork.SetResult();

        await work.WaitAsync(Timeout);
        await reconnected.WaitAsync(Timeout);
    }

    [Fact]
    public async Task Dispose_ShouldStopConsumerBeforeReturning_WhenCalledByProcessing()
    {
        TestConsumer consumer = CreateConsumer();
        await consumer.StartAsync().AsTask().WaitAsync(Timeout);
        TaskCompletionSource releaseStop = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool isStopped = false;

        // The stop doesn't complete synchronously
        consumer.StopGate = releaseStop.Task;

        await ProcessAsync(consumer, () =>
        {
            Task.Delay(100).ContinueWith(_ => releaseStop.SetResult(), TaskScheduler.Default).FireAndForget();
            consumer.Dispose();
            isStopped = !consumer.Started;

            return Task.CompletedTask;
        });

        isStopped.ShouldBeTrue();
        consumer.StopCalls.ShouldBe(1);
    }

    // Executes the function as the processing of a message, which the stop of the consumer waits for
    private static async Task<ChannelIncarnation> ProcessAsync(TestConsumer consumer, Func<Task> function)
    {
        ChannelIncarnation incarnation = new(consumer);
        TaskCompletionSource drainGateSet = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task processing = incarnation.RunAsync(async () =>
        {
            await drainGateSet.Task;
            await function.Invoke();
        });
        consumer.DrainGate = processing;
        drainGateSet.SetResult();

        await processing.WaitAsync(Timeout);

        return incarnation;
    }
}
