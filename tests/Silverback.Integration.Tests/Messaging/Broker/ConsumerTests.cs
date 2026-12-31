// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Sequences;
using Silverback.Tests.Types;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Broker;

public partial class ConsumerTests
{
    private const string ReconnectIgnoredMessage =
        "Ignoring the reconnect request: the consumer is stopped or already being stopped. | ConsumerName: test";

    private const string StopIgnoredMessage = "Ignoring the stop request: the consumer was already stopped or the message isn't assigned to it anymore. | ConsumerName: test";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    // Long enough for the tasks already running to go on as far as they can, if they wrongly do
    private static readonly TimeSpan SettleDelay = TimeSpan.FromMilliseconds(100);

    [Theory]
    [InlineData(ClientStatus.Initializing)]
    [InlineData(ClientStatus.Disconnected)]
    [InlineData(ClientStatus.Disconnecting)]
    public async Task StartAsync_ShouldThrowAndAllowLaterStart_WhenClientIsNotConnected(ClientStatus status)
    {
        using TestConsumer consumer = CreateConsumer();
        consumer.Client.Status.Returns(status);

        InvalidOperationException exception = await Should.ThrowAsync<InvalidOperationException>(
            consumer.StartAsync().AsTask().WaitAsync(Timeout));

        exception.Message.ShouldBe("The underlying client is not connected.");
        consumer.Started.ShouldBeFalse();
        consumer.StopCalls.ShouldBe(0);

        // Connected again, the consumer would be seen as starting if the failed start didn't reset its state
        consumer.Client.Status.Returns(ClientStatus.Initialized);
        consumer.StartedAndNotStopping.ShouldBeFalse();

        await consumer.StartAsync().AsTask().WaitAsync(Timeout);

        consumer.Started.ShouldBeTrue();
    }

    [Fact]
    public async Task StartAsync_ShouldLogAndRethrowAndAllowLaterStart_WhenStartCoreFails()
    {
        using TestConsumer consumer = CreateConsumer();
        consumer.StartGate = Task.FromException(new InvalidOperationException("Start failed"));

        await Should.ThrowAsync<InvalidOperationException>(consumer.StartAsync().AsTask().WaitAsync(Timeout));

        consumer.Started.ShouldBeFalse();
        consumer.StartedAndNotStopping.ShouldBeFalse();
        consumer.Logger.Received(
            LogLevel.Error,
            typeof(InvalidOperationException),
            "Error occurred (re)starting TestConsumer | ConsumerName: test",
            1031,
            "Start failed");

        consumer.StartGate = Task.CompletedTask;
        await consumer.StartAsync().AsTask().WaitAsync(Timeout);

        consumer.Started.ShouldBeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopAsync_ShouldHonorWaitUntilStopped(bool waitUntilStopped)
    {
        using TestConsumer consumer = CreateConsumer();
        TaskCompletionSource<bool> releaseDrain = new(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.DrainGate = releaseDrain.Task;
        await consumer.StartAsync().AsTask().WaitAsync(Timeout);

        Task stopping = consumer.StopAsync(waitUntilStopped).AsTask();

        try
        {
            consumer.StopCalls.ShouldBe(1);
            consumer.DrainCalls.ShouldBe(waitUntilStopped ? 1 : 0);
            stopping.IsCompleted.ShouldBe(!waitUntilStopped);

            releaseDrain.TrySetResult(true);
            await stopping.WaitAsync(Timeout);

            consumer.Started.ShouldBeFalse();
            consumer.Stopping.ShouldBeFalse();
        }
        finally
        {
            releaseDrain.TrySetResult(true);
            await stopping.WaitAsync(Timeout);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopAsync_ShouldHonorWaitUntilStopped_WhenAlreadyStoppedWithoutWaiting(bool waitUntilStopped)
    {
        using TestConsumer consumer = CreateConsumer();
        TaskCompletionSource releaseDrain = new(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.DrainGate = releaseDrain.Task;
        await consumer.StartAsync().AsTask().WaitAsync(Timeout);
        await consumer.StopAsync(false).AsTask().WaitAsync(Timeout);

        Task stopping = consumer.StopAsync(waitUntilStopped).AsTask();

        try
        {
            consumer.StopCalls.ShouldBe(1);
            consumer.DrainCalls.ShouldBe(waitUntilStopped ? 1 : 0);
            stopping.IsCompleted.ShouldBe(!waitUntilStopped);
        }
        finally
        {
            releaseDrain.SetResult();
            await stopping.WaitAsync(Timeout);
        }

        consumer.Started.ShouldBeFalse();
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);
    }

    [Fact]
    public async Task StopAsync_ShouldNotHoldBackNextStart_WhenWaitingForProcessingAlreadyStopped()
    {
        using TestConsumer consumer = CreateConsumer();
        TaskCompletionSource releaseDrain = new(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.DrainGate = releaseDrain.Task;
        await consumer.StartAsync().AsTask().WaitAsync(Timeout);
        await consumer.StopAsync(false).AsTask().WaitAsync(Timeout);

        Task stopping = consumer.StopAsync().AsTask();
        await consumer.StopAsync(false).AsTask().WaitAsync(Timeout);
        await consumer.StartAsync().AsTask().WaitAsync(Timeout);

        stopping.IsCompleted.ShouldBeFalse();
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Started);

        releaseDrain.SetResult();
        await stopping.WaitAsync(Timeout);

        consumer.StartedAndNotStopping.ShouldBeTrue();
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Started);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopForShutdownAsync_ShouldWaitForProcessing_UnlessAlreadyStopped(bool isAlreadyStopped)
    {
        using TestConsumer consumer = CreateConsumer();
        TaskCompletionSource releaseDrain = new(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.DrainGate = releaseDrain.Task;
        await consumer.StartAsync().AsTask().WaitAsync(Timeout);

        if (isAlreadyStopped)
            await consumer.StopAsync(false).AsTask().WaitAsync(Timeout);

        Task stopping = ((IConsumerShutdownHandler)consumer).StopForShutdownAsync().AsTask();

        try
        {
            consumer.StopCalls.ShouldBe(1);
            stopping.IsCompleted.ShouldBe(isAlreadyStopped);
        }
        finally
        {
            releaseDrain.SetResult();
            await stopping.WaitAsync(Timeout);
        }

        consumer.Started.ShouldBeFalse();
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);
    }

    // The processing of the next start would otherwise be waited for
    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callback completes before the consumer is disposed")]
    public async Task StopAsync_ShouldRetrieveProcessingBeforeNextStart_WhenAlreadyStopped()
    {
        using TestConsumer consumer = CreateConsumer();
        await consumer.StartAsync().AsTask().WaitAsync(Timeout);
        await consumer.StopAsync(false).AsTask().WaitAsync(Timeout);
        Task starting = Task.CompletedTask;
        int startCalls = 0;
        consumer.DrainCoreCallback = () =>
        {
            starting = consumer.StartAsync().AsTask();
            startCalls = consumer.StartCalls;
        };

        await consumer.StopAsync().AsTask().WaitAsync(Timeout);
        await starting.WaitAsync(Timeout);

        startCalls.ShouldBe(1);
        consumer.StartCalls.ShouldBe(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopAsync_ShouldReportStoppedUntilStartedAgain(bool waitUntilStopped)
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = await CreateStartedConsumerAsync(client);
        await consumer.ConsumeAsync().AsTask().WaitAsync(Timeout);
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Consuming);

        await consumer.StopAsync(waitUntilStopped).AsTask().WaitAsync(Timeout);
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);

        await consumer.StartAsync().AsTask().WaitAsync(Timeout);
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Started);

        await consumer.ConsumeAsync().AsTask().WaitAsync(Timeout);
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Consuming);
    }

    [Fact]
    public async Task StopAsync_ShouldNotBeStartedAndNotStopping_WhileStoppingAndOnceStopped()
    {
        using TestConsumer consumer = CreateConsumer();
        TaskCompletionSource<bool> releaseStopCore = new(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.StopGate = releaseStopCore.Task;
        await consumer.StartAsync();

        consumer.StartedAndNotStopping.ShouldBeTrue();

        Task stopping = consumer.StopAsync().AsTask();

        try
        {
            consumer.Started.ShouldBeTrue();
            consumer.Stopping.ShouldBeTrue();
            consumer.StartedAndNotStopping.ShouldBeFalse();

            releaseStopCore.TrySetResult(true);
            await stopping.WaitAsync(Timeout);

            consumer.Started.ShouldBeFalse();
            consumer.Stopping.ShouldBeFalse();
            consumer.StartedAndNotStopping.ShouldBeFalse();
        }
        finally
        {
            releaseStopCore.TrySetResult(true);
            await stopping.WaitAsync(Timeout);
        }
    }

    [Fact]
    public async Task StopAsync_ShouldStopReadingBeforeCancelingProcessing()
    {
        CancellationTokenCapturingBehavior behavior = new();
        using TestConsumer consumer = CreateConsumer(behavior);
        bool? isCanceledWhenStoppingReading = null;
        consumer.StopCoreCallback = () => isCanceledWhenStoppingReading = behavior.CancellationToken.IsCancellationRequested;
        await consumer.StartAsync();
        await consumer.ConsumeAsync();

        await consumer.StopAsync().AsTask().WaitAsync(Timeout);

        // A subscriber finishing as soon as its token is canceled must not let the reader start the next message
        isCanceledWhenStoppingReading.ShouldBe(false);
        behavior.CancellationToken.IsCancellationRequested.ShouldBeTrue();
    }

    [Fact]
    public async Task TriggerReconnectAsync_ShouldReconnect()
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = await CreateStartedConsumerAsync(client);

        await consumer.TriggerReconnectAsync().AsTask().WaitAsync(Timeout);
        await WaitUntilAsync(() => consumer.StartCalls == 2 && consumer.StartedAndNotStopping);

        client.ConnectCalls.ShouldBe(2);
        consumer.StopCalls.ShouldBe(2);
    }

    [Fact]
    public async Task TriggerReconnectAsync_ShouldNotReconnect_WhenStopping()
    {
        using TestConsumer consumer = CreateConsumer();
        TaskCompletionSource<bool> releaseDrain = new(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.DrainGate = releaseDrain.Task;
        await consumer.StartAsync().AsTask().WaitAsync(Timeout);

        Task stopping = consumer.StopAsync().AsTask();

        try
        {
            // Triggered while stopping (e.g. by the Kafka poll timeout), the reconnect must neither wait for the stop nor restart the
            // consumer
            await consumer.TriggerReconnectAsync().AsTask().WaitAsync(Timeout);
            await WaitUntilIgnoredAsync(consumer, isReconnect: true);
        }
        finally
        {
            releaseDrain.TrySetResult(true);
        }

        await stopping.WaitAsync(Timeout);

        consumer.StopCalls.ShouldBe(1);
        consumer.Started.ShouldBeFalse();
        await consumer.Client.DidNotReceive().ReconnectAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TriggerReconnectAsync_ShouldNotReconnect_WhenStopped(bool wasStarted)
    {
        using TestConsumer consumer = CreateConsumer();
        Task reconnected = SetupReconnect(consumer);

        if (wasStarted)
        {
            await consumer.StartAsync().AsTask().WaitAsync(Timeout);
            await consumer.StopAsync().AsTask().WaitAsync(Timeout);
        }

        await consumer.TriggerReconnectAsync().AsTask().WaitAsync(Timeout);
        await WaitUntilIgnoredAsync(consumer, isReconnect: true);
        await consumer.Client.DidNotReceive().ReconnectAsync();

        // The ignored request must not prevent reconnecting the consumer once it is started again
        await consumer.StartAsync().AsTask().WaitAsync(Timeout);
        await consumer.TriggerReconnectAsync().AsTask().WaitAsync(Timeout);
        await reconnected.WaitAsync(Timeout);

        await consumer.Client.Received(1).ReconnectAsync();
    }

    [Fact]
    public async Task TriggerReconnectAsync_ShouldIgnoreRequest_WhenDisposed()
    {
        TestConsumer consumer = CreateConsumer();
        await consumer.StartAsync().AsTask().WaitAsync(Timeout);
        consumer.Dispose();

        await consumer.TriggerReconnectAsync().AsTask().WaitAsync(Timeout);
        await WaitUntilIgnoredAsync(consumer, isReconnect: true);

        consumer.StopCalls.ShouldBe(1);
        await consumer.Client.DidNotReceive().ReconnectAsync();
    }

    [Fact]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    public async Task TriggerReconnectAsync_ShouldNotFlowCallerExecutionContextToReconnect()
    {
        Guid objectTypeId = Guid.NewGuid();
        using TestConsumer consumer = CreateConsumer();
        TaskCompletionSource<bool> isCallerContextVisibleInReconnect = new(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.Client.ReconnectAsync().Returns(_ =>
        {
            isCallerContextVisibleInReconnect.TrySetResult(IsCallerContextVisible(objectTypeId));

            return ValueTask.CompletedTask;
        });
        await consumer.StartAsync().AsTask().WaitAsync(Timeout);

        // The reconnect is triggered by the error policies, while processing the consumed message
        using Activity consumeActivity = new Activity("consume").Start();
        new SilverbackContext(Substitute.For<IServiceProvider>()).SetObject(objectTypeId, new object());

        await consumer.TriggerReconnectAsync().AsTask().WaitAsync(Timeout);

        (await isCallerContextVisibleInReconnect.Task.WaitAsync(Timeout)).ShouldBeFalse();
    }

    [Fact]
    public async Task ClientDisconnecting_ShouldStopConsumer_WhenStartIsPending()
    {
        using TestConsumer consumer = CreateConsumer();
        TaskCompletionSource<bool> releaseStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.StartGate = releaseStart.Task;

        Task starting = consumer.StartAsync().AsTask();
        Task disconnecting = consumer.Client.Disconnecting.InvokeAsync(Substitute.For<BrokerClient>("client", TimeProvider.System, Substitute.For<ISilverbackLogger>())).AsTask();

        disconnecting.IsCompleted.ShouldBeFalse();

        releaseStart.TrySetResult(true);
        await Task.WhenAll(starting, disconnecting).WaitAsync(Timeout);

        consumer.Started.ShouldBeFalse();
        consumer.StopCalls.ShouldBe(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StartAsync_ShouldThrowOnlyUntilDisconnected_WhenRequestedStopIsDisconnecting(bool isDisconnectFailing)
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = CreateConsumer(client);
        TaskCompletionSource disconnecting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseDisconnect = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        await consumer.StartAsync().AsTask().WaitAsync(Timeout);
        client.DisconnectCoreCallback = () =>
        {
            client.DisconnectCoreCallback = null;
            disconnecting.SetResult();

            // Bounded, since the disposal of the client waits for it as well when an assertion fails
            return new ValueTask(releaseDisconnect.Task.WaitAsync(Timeout));
        };

        consumer.RequestHandler.RequestStop(null, consumer.ProcessingToken);
        await disconnecting.Task.WaitAsync(Timeout);

        InvalidOperationException exception = await Should.ThrowAsync<InvalidOperationException>(
            consumer.StartAsync().AsTask().WaitAsync(Timeout));
        exception.Message.ShouldBe("The underlying client is not connected.");

        if (isDisconnectFailing)
        {
            // The client is left connected
            releaseDisconnect.SetException(new InvalidOperationException("Disconnect failed"));
            await AsyncTestingUtil.WaitAsync(() => client.Status == ClientStatus.Initialized, Timeout);
        }
        else
        {
            releaseDisconnect.SetResult();
            await AsyncTestingUtil.WaitAsync(() => client.Status == ClientStatus.Disconnected, Timeout);
            await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        }

        client.Status.ShouldBe(ClientStatus.Initialized);
        consumer.Started.ShouldBeFalse();
        await consumer.StartAsync().AsTask().WaitAsync(Timeout);
        consumer.StartedAndNotStopping.ShouldBeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RollbackAsync_ShouldLogAndRethrow_WhenRollbackCoreFails(bool isAsyncFailure)
    {
        using TestConsumer consumer = CreateConsumer();

        if (isAsyncFailure)
        {
            consumer.RollbackCoreCallback = async () =>
            {
                await Task.Yield();
                throw new InvalidOperationException("Rollback failed");
            };
        }
        else
        {
            consumer.RollbackCoreCallback = () => throw new InvalidOperationException("Rollback failed");
        }

        InvalidOperationException exception = await Should.ThrowAsync<InvalidOperationException>(() =>
            consumer.RollbackAsync([new TestOffset("topic", "1"), new TestOffset("topic", "2")]).AsTask().WaitAsync(Timeout));

        exception.Message.ShouldBe("Rollback failed");
        consumer.Logger.Received(
            LogLevel.Error,
            typeof(InvalidOperationException),
            "TestConsumer rollback failed | ConsumerName: test, BrokerMessageId: topic@1, topic@2",
            1034,
            "Rollback failed");
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Awaited before the disposal")]
    public async Task StartAsync_ShouldThrow_WhenRequestedDisconnectIsBeginning()
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = CreateConsumer(client);
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        Task starting = Task.CompletedTask;
        Func<Task>? disconnect = null;

        RunWhileAnotherThreadIsBlocked(
            client,
            () => starting = consumer.StartAsync().AsTask(),
            () => disconnect = client.TryBeginDisconnect(false));

        InvalidOperationException exception = await Should.ThrowAsync<InvalidOperationException>(starting.WaitAsync(Timeout));
        await disconnect.ShouldNotBeNull().Invoke().WaitAsync(Timeout);
        exception.Message.ShouldBe("The underlying client is not connected.");
        consumer.StartCalls.ShouldBe(0);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Awaited before the disposal")]
    public async Task StartAsync_ShouldCancelProcessingAndAllowNextStart_WhenStartFails()
    {
        using TestConsumer consumer = CreateConsumer();
        CancellationToken processingToken = CancellationToken.None;
        consumer.StartCoreCallback = () =>
        {
            processingToken = consumer.ProcessingToken;
            throw new InvalidOperationException("Start failed");
        };

        InvalidOperationException exception = await Should.ThrowAsync<InvalidOperationException>(
            consumer.StartAsync().AsTask().WaitAsync(Timeout));

        exception.Message.ShouldBe("Start failed");
        consumer.Started.ShouldBeFalse();
        processingToken.IsCancellationRequested.ShouldBeTrue();

        consumer.StartCoreCallback = null;
        await consumer.StartAsync().AsTask().WaitAsync(Timeout);
        consumer.StartedAndNotStopping.ShouldBeTrue();
    }

    // E.g. a start failing once some channels are already being read
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Awaited before the disposal")]
    public async Task StartAsync_ShouldStopReadingBeforeCancelingSubscribers_WhenStartFails(bool isStopFailing)
    {
        CancellationTokenCapturingBehavior behavior = new();
        using TestConsumer consumer = CreateConsumer(behavior);
        List<string> events = [];
        consumer.StartCoreCallback = () =>
        {
            consumer.ConsumeAsync().AsTask().Wait(Timeout).ShouldBeTrue();
            throw new InvalidOperationException("Start failed");
        };
        consumer.StopCoreCallback = () =>
        {
            events.Add($"stop reading, processing: {!consumer.ProcessingToken.IsCancellationRequested}, " +
                       $"subscribers canceled: {behavior.CancellationToken.IsCancellationRequested}");
        };

        if (isStopFailing)
            consumer.StopGate = Task.FromException(new InvalidOperationException("Stop failed"));

        InvalidOperationException exception = await Should.ThrowAsync<InvalidOperationException>(
            consumer.StartAsync().AsTask().WaitAsync(Timeout));

        exception.Message.ShouldBe("Start failed");
        events.ShouldBe(["stop reading, processing: False, subscribers canceled: False"]);
        behavior.CancellationToken.IsCancellationRequested.ShouldBeTrue();
        consumer.Started.ShouldBeFalse();
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);

        if (isStopFailing)
            consumer.Logger.Received(LogLevel.Error, typeof(InvalidOperationException), null, 1032, "Stop failed");

        // The next start isn't affected
        consumer.StartCoreCallback = null;
        consumer.StopGate = Task.CompletedTask;
        await consumer.StartAsync().AsTask().WaitAsync(Timeout);
        await consumer.ConsumeAsync().AsTask().WaitAsync(Timeout);
        behavior.HandledCount.ShouldBe(2);
        behavior.CancellationToken.IsCancellationRequested.ShouldBeFalse();
    }

    [Fact]
    public async Task StopAsync_ShouldLeaveConsumerProcessing_WhenReadingFailsToStop()
    {
        CancellationTokenCapturingBehavior behavior = new();
        using TestConsumer consumer = CreateConsumer(behavior);
        await consumer.StartAsync().AsTask().WaitAsync(Timeout);
        consumer.StopGate = Task.FromException(new InvalidOperationException("Stop failed"));

        InvalidOperationException exception = await Should.ThrowAsync<InvalidOperationException>(
            consumer.StopAsync().AsTask().WaitAsync(Timeout));

        exception.Message.ShouldBe("Stop failed");
        consumer.Logger.Received(LogLevel.Error, typeof(InvalidOperationException), null, 1032, "Stop failed");
        consumer.StartedAndNotStopping.ShouldBeTrue();
        consumer.DrainCalls.ShouldBe(0);
        await consumer.ConsumeAsync().AsTask().WaitAsync(Timeout);
        behavior.HandledCount.ShouldBe(1);
        behavior.CancellationToken.IsCancellationRequested.ShouldBeFalse();

        // The next stop tries again
        consumer.StopGate = Task.CompletedTask;
        await consumer.StopAsync().AsTask().WaitAsync(Timeout);
        consumer.Started.ShouldBeFalse();
        consumer.StopCalls.ShouldBe(2);
        consumer.DrainCalls.ShouldBe(1);
        behavior.CancellationToken.IsCancellationRequested.ShouldBeTrue();
    }

    [Fact]
    public async Task StopAsync_ShouldLogErrorAndStopConsumer_WhenCancellationCallbackOfSubscriberFails()
    {
        CancellationTokenCapturingBehavior behavior = new();
        using TestConsumer consumer = CreateConsumer(behavior);
        await consumer.StartAsync().AsTask().WaitAsync(Timeout);
        await consumer.ConsumeAsync().AsTask().WaitAsync(Timeout);
        await using CancellationTokenRegistration registration = behavior.CancellationToken.Register(
            () => throw new InvalidOperationException("Callback failed"));

        await consumer.StopAsync().AsTask().WaitAsync(Timeout);

        consumer.Logger.Received(LogLevel.Error, typeof(AggregateException), null, 1032);
        consumer.DrainCalls.ShouldBe(1);
        consumer.Started.ShouldBeFalse();
        consumer.Stopping.ShouldBeFalse();
        consumer.ProcessingToken.IsCancellationRequested.ShouldBeTrue();
        behavior.CancellationToken.IsCancellationRequested.ShouldBeTrue();
    }

    [Fact]
    public async Task StopAsync_ShouldLogAndRethrowAndLeaveConsumerStopped_WhenWaitingForProcessingFails()
    {
        using TestConsumer consumer = CreateConsumer();
        await consumer.StartAsync().AsTask().WaitAsync(Timeout);
        consumer.DrainGate = Task.FromException(new InvalidOperationException("Stop failed"));

        await Should.ThrowAsync<InvalidOperationException>(consumer.StopAsync().AsTask().WaitAsync(Timeout));

        consumer.Logger.Received(LogLevel.Error, typeof(InvalidOperationException), null, 1032);
        consumer.Started.ShouldBeFalse();
        consumer.Stopping.ShouldBeFalse();
        consumer.ProcessingToken.IsCancellationRequested.ShouldBeTrue();

        // It can be started again
        consumer.DrainGate = Task.CompletedTask;
        await consumer.StartAsync().AsTask().WaitAsync(Timeout);
        consumer.StartedAndNotStopping.ShouldBeTrue();
        consumer.StartCalls.ShouldBe(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisconnectAsync_ShouldNotWaitForStopInProgress(bool waitUntilStopped)
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = await CreateStartedConsumerAsync(client);
        TaskCompletionSource completeStop = new(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.StopGate = completeStop.Task;
        Task stopping = consumer.StopAsync(waitUntilStopped).AsTask();
        consumer.StopGate = Task.CompletedTask;

        await client.DisconnectAsync().AsTask().WaitAsync(Timeout);

        stopping.IsCompleted.ShouldBeFalse();
        consumer.StopCalls.ShouldBe(2);
        client.Status.ShouldBe(ClientStatus.Disconnected);

        completeStop.SetResult();
        await stopping.WaitAsync(Timeout);
        consumer.Started.ShouldBeFalse();
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);

        consumer.StartedAndNotStopping.ShouldBeTrue();
        consumer.StartCalls.ShouldBe(2);
    }

    [Theory]
    [InlineData("subscriber")]
    [InlineData("broker")]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Invoked only before the disposal")]
    public async Task DisconnectAsync_ShouldNotDeadlock_WhenStopWaitsForIt(string caller)
    {
        CancellationTokenCapturingBehavior behavior = new();
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = await CreateStartedConsumerAsync(client, behavior);
        await consumer.ConsumeAsync().AsTask().WaitAsync(Timeout);
        bool isDisconnected = false;

        if (caller == "broker")
        {
            consumer.StopCoreCallback = () =>
            {
                consumer.StopCoreCallback = null;
                Disconnect();
            };
        }
        else
        {
            behavior.CancellationToken.Register(Disconnect);
        }

        await consumer.StopAsync().AsTask().WaitAsync(Timeout * 2);

        isDisconnected.ShouldBeTrue();
        consumer.Started.ShouldBeFalse();
        consumer.Stopping.ShouldBeFalse();
        client.Status.ShouldBe(ClientStatus.Disconnected);

        void Disconnect() => isDisconnected = client.DisconnectAsync().AsTask().Wait(Timeout);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The consumer can be disposed twice")]
    public async Task DisconnectAsync_ShouldDisconnect_WhenConsumerIsDisposedWhileStoppingIt()
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = CreateConsumer(client);
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        consumer.StopCoreCallback = consumer.Dispose;

        await client.DisconnectAsync().AsTask().WaitAsync(Timeout);

        client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Fact]
    public async Task DisconnectAsync_ShouldStopReadingWithoutLoggingIt_WhenConsumerIsNotStarted()
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = CreateConsumer(client);
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);

        await client.DisconnectAsync().AsTask().WaitAsync(Timeout);

        consumer.StopCalls.ShouldBe(1);
        consumer.Logger.DidNotReceive(LogLevel.Trace, null, "Stopping consumer... | ConsumerName: test");
    }

    [Fact]
    public async Task DisconnectAsync_ShouldFailAndLeaveConsumerStarted_WhenReadingFailsToStop()
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = await CreateStartedConsumerAsync(client);
        consumer.StopGate = Task.FromException(new InvalidOperationException("Stop failed"));

        await Should.ThrowAsync<AggregateException>(client.DisconnectAsync().AsTask().WaitAsync(Timeout));

        consumer.StopCalls.ShouldBe(1);
        consumer.StartedAndNotStopping.ShouldBeTrue();
        consumer.DrainCalls.ShouldBe(0);

        consumer.StopGate = Task.CompletedTask;
        await client.DisconnectAsync().AsTask().WaitAsync(Timeout);
        consumer.Started.ShouldBeFalse();
        client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Theory]
    [InlineData("started", true)]
    [InlineData("requested to reconnect", false)]
    [InlineData("being stopped", true)]
    [InlineData("draining", false)]
    [InlineData("stopped", false)]
    [InlineData("started again", true)]
    public async Task HandleMessageAsync_ShouldRefuseMessage_WhenStopIsRequestedOrReadingIsStopped(string scenario, bool isHandled)
    {
        CancellationTokenCapturingBehavior behavior = new();
        using TestConsumer consumer = CreateConsumer(behavior);
        TaskCompletionSource releaseStop = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task stopping = Task.CompletedTask;

        await consumer.StartAsync().AsTask().WaitAsync(Timeout);

        if (scenario is "requested to reconnect" or "being stopped")
            consumer.StopGate = releaseStop.Task;
        else if (scenario == "draining")
            consumer.DrainGate = releaseStop.Task;

        if (scenario == "requested to reconnect")
            await consumer.TriggerReconnectAsync().AsTask().WaitAsync(Timeout);
        else if (scenario != "started")
            stopping = consumer.StopAsync().AsTask();

        if (scenario == "started again")
            await consumer.StartAsync().AsTask().WaitAsync(Timeout);

        Task handling = consumer.ConsumeAsync().AsTask();

        if (isHandled)
            await handling.WaitAsync(Timeout);
        else
            await Should.ThrowAsync<OperationCanceledException>(handling.WaitAsync(Timeout));

        behavior.HandledCount.ShouldBe(isHandled ? 1 : 0);
        consumer.StatusInfo.ConsumedMessagesCount.ShouldBe(isHandled ? 1 : 0);
        releaseStop.SetResult();
        await stopping.WaitAsync(Timeout);
    }

    [Fact]
    public async Task StartAsync_ShouldNotStopReading_WhenLogFailsAfterStarting()
    {
        IBrokerClient client = CreateClientSubstitute();
        ISilverbackLogger<IConsumer> logger = Substitute.For<ISilverbackLogger<IConsumer>>();
        logger.InnerLogger.Returns(
            new CallbackLogger(
                "Silverback.Integration_Tracing_ConsumerStarted",
                () => throw new InvalidOperationException("Log failed")));
        using TestConsumer consumer = new(client, Substitute.For<IBrokerBehaviorsProvider<IConsumerBehavior>>(), logger);

        InvalidOperationException exception = await Should.ThrowAsync<InvalidOperationException>(
            consumer.StartAsync().AsTask().WaitAsync(Timeout));

        exception.Message.ShouldBe("Log failed");
        consumer.Started.ShouldBeTrue();
        consumer.StopCalls.ShouldBe(0);
    }

    private static TestConsumer CreateConsumer(params IConsumerBehavior[] behaviors) =>
        CreateConsumer(CreateClientSubstitute(), behaviors);

    private static IBrokerClient CreateClientSubstitute()
    {
        IBrokerClient client = Substitute.For<IBrokerClient>();
        client.Initialized.Returns(new AsyncEvent<BrokerClient>());
        client.Disconnecting.Returns(new AsyncEvent<BrokerClient>());
        client.Status.Returns(ClientStatus.Initialized);

        return client;
    }

    private static TestConsumer CreateConsumer(IBrokerClient client, params IConsumerBehavior[] behaviors)
    {
        IBrokerBehaviorsProvider<IConsumerBehavior> behaviorsProvider = Substitute.For<IBrokerBehaviorsProvider<IConsumerBehavior>>();
        behaviorsProvider.GetBehaviorsList().Returns(behaviors);

        return new TestConsumer(client, behaviorsProvider, new SilverbackLoggerSubstitute<IConsumer>());
    }

    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    private static Task SetupDisconnect(TestConsumer consumer)
    {
        TaskCompletionSource disconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.Client.DisconnectAsync().Returns(_ =>
        {
            disconnected.TrySetResult();
            return ValueTask.CompletedTask;
        });

        return disconnected.Task;
    }

    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    private static Task SetupReconnect(TestConsumer consumer)
    {
        TaskCompletionSource reconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.Client.ReconnectAsync().Returns(_ =>
        {
            reconnected.TrySetResult();
            return ValueTask.CompletedTask;
        });

        return reconnected.Task;
    }

    // Runs the first action on another thread, which blocks as soon as it needs the lock of the client, and the second one meanwhile
    private static void RunWhileAnotherThreadIsBlocked(TestBrokerClient client, Action blockedAction, Action action)
    {
        Thread thread = new(blockedAction.Invoke) { IsBackground = true };

        lock (client.ConnectionLock)
        {
            thread.Start();
            SpinWait.SpinUntil(() => thread.ThreadState.HasFlag(System.Threading.ThreadState.WaitSleepJoin), Timeout).ShouldBeTrue();
            action.Invoke();
        }

        thread.Join(Timeout).ShouldBeTrue();
    }

    private static bool IsCallerContextVisible(Guid objectTypeId) =>
        Activity.Current != null || new SilverbackContext(Substitute.For<IServiceProvider>()).TryGetObject(objectTypeId, out _);

    private sealed class CallbackLogger : ILogger
    {
        private readonly string _eventName;

        private readonly Action _callback;

        public CallbackLogger(string eventName, Action callback)
        {
            _eventName = eventName;
            _callback = callback;
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (eventId.Name == _eventName)
                _callback.Invoke();
        }
    }

    private sealed class TestBrokerClient : BrokerClient
    {
        public TestBrokerClient(TimeProvider? timeProvider = null)
            : base("test-client", timeProvider ?? TimeProvider.System, Substitute.For<ISilverbackLogger>())
        {
        }

        public int ConnectCalls { get; private set; }

        public int DisconnectCalls { get; private set; }

        public Func<ValueTask>? ConnectCoreCallback { get; set; }

        public Func<ValueTask>? DisconnectCoreCallback { get; set; }

        protected override ValueTask ConnectCoreAsync()
        {
            ConnectCalls++;

            return ConnectCoreCallback?.Invoke() ?? ValueTask.CompletedTask;
        }

        protected override ValueTask DisconnectCoreAsync()
        {
            DisconnectCalls++;

            return DisconnectCoreCallback?.Invoke() ?? ValueTask.CompletedTask;
        }
    }

    private sealed class TestConsumer : Consumer<TestOffset>
    {
        private int _pendingDrains;

        public TestConsumer(
            IBrokerClient client,
            IBrokerBehaviorsProvider<IConsumerBehavior> behaviors,
            ISilverbackLogger<IConsumer> logger)
            : base("test", client, [], behaviors, ServiceProviderHelper.GetSubstitute(), logger)
        {
            Logger = logger as SilverbackLoggerSubstitute<IConsumer> ?? new SilverbackLoggerSubstitute<IConsumer>();
        }

        public SilverbackLoggerSubstitute<IConsumer> Logger { get; }

        public Action? IsStillAssignedCallback { get; set; }

        public bool Started => IsStarted;

        public bool Starting => IsStarting;

        public bool Stopping => IsStopping;

        public bool StartedAndNotStopping => IsStartedAndNotStopping();

        public new CancellationToken ProcessingToken => base.ProcessingToken;

        public TestOffset CurrentIdentifier { get; set; } = new();

        public Task StartGate { get; set; } = Task.CompletedTask;

        public Task DrainGate { get; set; } = Task.CompletedTask;

        public Task StopGate { get; set; } = Task.CompletedTask;

        public int StartCalls { get; private set; }

        public int StopCalls { get; private set; }

        public int DrainCalls { get; private set; }

        public int PendingDrains => _pendingDrains;

        public Action? StartCoreCallback { get; set; }

        public Action? StopCoreCallback { get; set; }

        public Action? DrainCoreCallback { get; set; }

        public Func<IReadOnlyCollection<TestOffset>, ValueTask>? CommitCoreCallback { get; set; }

        public Func<ValueTask>? RollbackCoreCallback { get; set; }

        public new SubscribersCancellation SubscribersCancellation => base.SubscribersCancellation;

        // Like the consumers of the brokers, when their client is connected
        public ValueTask StartWhenConnectedAsync() => StartByConnectionAsync();

        public async ValueTask ConsumeAsync(ISequenceStore? sequenceStore = null) =>
            await HandleMessageAsync(
                [],
                [],
                TestConsumerEndpoint.GetDefault(),
                CurrentIdentifier,
                sequenceStore ?? Substitute.For<ISequenceStore>());

        protected override async ValueTask StartCoreAsync()
        {
            StartCalls++;
            StartCoreCallback?.Invoke();

            // Bounded, since the disposal waits for it as well when an assertion fails before the gate is released
            await StartGate.WaitAsync(Timeout);
        }

        protected override async ValueTask StopCoreAsync()
        {
            // Read before signaling, since the tests replace the gate once the call is counted
            Task gate = StopGate;
            StopCalls++;
            StopCoreCallback?.Invoke();
            await gate.WaitAsync(Timeout);
        }

        protected override async ValueTask WaitUntilConsumingStoppedCoreAsync()
        {
            DrainCoreCallback?.Invoke();

            // Read before signaling, since the tests replace the gate once the call is counted
            Task gate = DrainGate;
            DrainCalls++;
            Interlocked.Increment(ref _pendingDrains);

            try
            {
                await gate.WaitAsync(Timeout);
            }
            finally
            {
                Interlocked.Decrement(ref _pendingDrains);
            }
        }

        protected override bool IsStillAssigned(TestOffset brokerMessageIdentifier)
        {
            IsStillAssignedCallback?.Invoke();

            return ReferenceEquals(brokerMessageIdentifier, CurrentIdentifier) && base.IsStillAssigned(brokerMessageIdentifier);
        }

        protected override ValueTask CommitCoreAsync(IReadOnlyCollection<TestOffset> brokerMessageIdentifiers) =>
            CommitCoreCallback?.Invoke(brokerMessageIdentifiers) ?? ValueTask.CompletedTask;

        protected override ValueTask RollbackCoreAsync(IReadOnlyCollection<TestOffset> brokerMessageIdentifiers) =>
            RollbackCoreCallback?.Invoke() ?? ValueTask.CompletedTask;
    }

    private sealed class CancellationTokenCapturingBehavior : IConsumerBehavior
    {
        public int SortIndex => 0;

        public int HandledCount { get; private set; }

        public CancellationToken CancellationToken { get; private set; }

        public ValueTask HandleAsync(ConsumerPipelineContext context, ConsumerBehaviorHandler next, CancellationToken cancellationToken)
        {
            context.Dispose();
            HandledCount++;
            CancellationToken = cancellationToken;

            return ValueTask.CompletedTask;
        }
    }
}
