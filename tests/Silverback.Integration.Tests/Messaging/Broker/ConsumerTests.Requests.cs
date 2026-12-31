// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Sequences;
using Silverback.Tests.Types;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Broker;

public partial class ConsumerTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RequestStop_ShouldStopAndDisconnectWithoutWaiting(bool isIdentified)
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = await CreateStartedConsumerAsync(client);
        TaskCompletionSource releaseDrain = new(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.DrainGate = releaseDrain.Task;

        // Returns while the processing is still to be completed
        consumer.RequestHandler.RequestStop(isIdentified ? consumer.CurrentIdentifier : null, consumer.ProcessingToken);
        await WaitUntilAsync(() => consumer.DrainCalls == 1);

        client.DisconnectCalls.ShouldBe(0);
        releaseDrain.SetResult();
        await WaitUntilAsync(() => client.Status == ClientStatus.Disconnected);

        // The reading is stopped again when the client disconnects
        consumer.Started.ShouldBeFalse();
        consumer.StopCalls.ShouldBe(2);
        client.ConnectCalls.ShouldBe(1);
    }

    [Fact]
    public async Task RequestReconnect_ShouldReconnectWithoutWaiting()
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = await CreateStartedConsumerAsync(client);
        TaskCompletionSource releaseDrain = new(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.DrainGate = releaseDrain.Task;

        // Returns while the processing is still to be completed
        consumer.RequestHandler.RequestReconnect(consumer.ProcessingToken);
        await WaitUntilAsync(() => consumer.DrainCalls == 1);

        client.DisconnectCalls.ShouldBe(0);
        releaseDrain.SetResult();
        await WaitUntilAsync(() => consumer.StartCalls == 2 && consumer.StartedAndNotStopping);

        client.Status.ShouldBe(ClientStatus.Initialized);
        client.DisconnectCalls.ShouldBe(1);
        client.ConnectCalls.ShouldBe(2);

        // The reading is stopped again when the client disconnects
        consumer.StopCalls.ShouldBe(2);
    }

    [Fact]
    public async Task ResetFailedAttempts_ShouldForgetFailedAttemptsOfSpecifiedMessageOnly()
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = await CreateStartedConsumerAsync(client);
        TestOffset handledOffset = new("test", "1");
        IInboundEnvelope handledEnvelope = CreateEnvelope(handledOffset);
        IInboundEnvelope otherEnvelope = CreateEnvelope(new TestOffset("test", "2"));

        // Nothing to forget yet
        consumer.RequestHandler.ResetFailedAttempts(handledOffset);
        consumer.IncrementFailedAttempts(handledEnvelope).ShouldBe(1);
        consumer.IncrementFailedAttempts(handledEnvelope).ShouldBe(2);
        consumer.IncrementFailedAttempts(otherEnvelope).ShouldBe(1);

        consumer.RequestHandler.ResetFailedAttempts(handledOffset);

        consumer.IncrementFailedAttempts(handledEnvelope).ShouldBe(1);
        consumer.IncrementFailedAttempts(otherEnvelope).ShouldBe(2);
    }

    // The message is consumed again if a previous one is rolled back
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CommitSkippedAsync_ShouldCommitWithoutThrowingNorForgettingFailedAttempts(bool isFailing)
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = await CreateStartedConsumerAsync(client);
        TestOffset offset = new("test", "1");
        IInboundEnvelope envelope = CreateEnvelope(offset);
        List<TestOffset> committedOffsets = [];
        consumer.CommitCoreCallback = offsets =>
        {
            committedOffsets.AddRange(offsets);

            return isFailing ? ValueTask.FromException(new InvalidOperationException("Commit failed.")) : ValueTask.CompletedTask;
        };
        consumer.IncrementFailedAttempts(envelope).ShouldBe(1);

        await consumer.RequestHandler.CommitSkippedAsync([offset]);

        committedOffsets.ShouldBe([offset]);
        consumer.IncrementFailedAttempts(envelope).ShouldBe(2);

        if (isFailing)
            consumer.Logger.Received(LogLevel.Error, typeof(InvalidOperationException), null, 1033);
        else
            consumer.Logger.DidNotReceive(LogLevel.Error, null);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Request_ShouldDisconnectOrReconnect_WhenClientIsCustom(bool isReconnect)
    {
        using TestConsumer consumer = CreateConsumer();
        Task carriedOut = isReconnect ? SetupReconnect(consumer) : SetupDisconnect(consumer);
        await consumer.StartAsync().AsTask().WaitAsync(Timeout);

        Request(consumer, isReconnect, consumer.ProcessingToken);
        await carriedOut.WaitAsync(Timeout);

        await consumer.Client.Received(isReconnect ? 0 : 1).DisconnectAsync();
        await consumer.Client.Received(isReconnect ? 1 : 0).ReconnectAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Request_ShouldBeIgnored_WhenClientIsCustomAndConsumerWasRestarted(bool isReconnect)
    {
        using TestConsumer consumer = CreateConsumer();
        await consumer.StartAsync().AsTask().WaitAsync(Timeout);
        CancellationToken processingToken = consumer.ProcessingToken;
        await consumer.StopAsync().AsTask().WaitAsync(Timeout);
        await consumer.StartAsync().AsTask().WaitAsync(Timeout);

        Request(consumer, isReconnect, processingToken);
        await WaitUntilIgnoredAsync(consumer, isReconnect);

        consumer.StartedAndNotStopping.ShouldBeTrue();
        await consumer.Client.DidNotReceive().DisconnectAsync();
        await consumer.Client.DidNotReceive().ReconnectAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Request_ShouldOnlyStopConsumer_WhenClientIsConnectingAgain(bool isReconnect)
    {
        using TestConsumer consumer = CreateConsumer();
        await consumer.StartAsync().AsTask().WaitAsync(Timeout);
        consumer.Client.Status.Returns(ClientStatus.Initializing);

        // The stop doesn't wait for the processing, which would prevent the consumer from being started again
        consumer.DrainGate = new TaskCompletionSource().Task;

        // The connect can't be interrupted to reconnect, and starts the stopped consumer again once completed
        Request(consumer, isReconnect, consumer.ProcessingToken);
        await WaitUntilAsync(() => !consumer.Started);

        consumer.DrainCalls.ShouldBe(0);
        consumer.StopCalls.ShouldBe(1);
        await consumer.Client.DidNotReceive().DisconnectAsync();
        await consumer.Client.DidNotReceive().ReconnectAsync();
    }

    [Theory]
    [InlineData("stopped", false)]
    [InlineData("stopped", true)]
    [InlineData("restarted", false)]
    [InlineData("restarted", true)]
    [InlineData("restarted and stopped again", false)]
    [InlineData("restarted and stopped again", true)]
    [InlineData("disposed", false)]
    [InlineData("disposed", true)]
    [InlineData("reconnected", false)]
    [InlineData("reconnected", true)]
    [InlineData("disconnected and connected again", false)]
    [InlineData("disconnected and connected again", true)]
    [SuppressMessage("ReSharper", "DisposeOnUsingVariable", Justification = "The disposal is under test")]
    public async Task Request_ShouldBeIgnored_WhenConsumerWasStoppedMeanwhile(string scenario, bool isReconnect)
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = await CreateStartedConsumerAsync(client);
        CancellationToken processingToken = consumer.ProcessingToken;

        switch (scenario)
        {
            case "stopped":
                await consumer.StopAsync().AsTask().WaitAsync(Timeout);
                break;
            case "restarted":
                await consumer.StopAsync().AsTask().WaitAsync(Timeout);
                await consumer.StartAsync().AsTask().WaitAsync(Timeout);
                break;
            case "restarted and stopped again":
                await consumer.StopAsync().AsTask().WaitAsync(Timeout);
                await consumer.StartAsync().AsTask().WaitAsync(Timeout);
                await consumer.StopAsync().AsTask().WaitAsync(Timeout);
                break;
            case "disposed":
                consumer.Dispose();
                break;
            case "reconnected":
                await client.ReconnectAsync().AsTask().WaitAsync(Timeout);
                break;
            case "disconnected and connected again":
                await client.DisconnectAsync().AsTask().WaitAsync(Timeout);
                await client.ConnectAsync().AsTask().WaitAsync(Timeout);
                break;
        }

        bool isStarted = consumer.StartedAndNotStopping;
        int stopCalls = consumer.StopCalls;
        int connectCalls = client.ConnectCalls;

        Request(consumer, isReconnect, processingToken);
        await WaitUntilIgnoredAsync(consumer, isReconnect);

        client.Status.ShouldBe(ClientStatus.Initialized);
        client.ConnectCalls.ShouldBe(connectCalls);
        consumer.StopCalls.ShouldBe(stopCalls);
        consumer.StartedAndNotStopping.ShouldBe(isStarted);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Request_ShouldBeIgnored_WhenConsumerIsBeingStopped(bool isReadingStopped, bool isReconnect)
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = await CreateStartedConsumerAsync(client);
        CancellationToken processingToken = consumer.ProcessingToken;
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        if (isReadingStopped)
            consumer.DrainGate = release.Task;
        else
            consumer.StopGate = release.Task;

        Task stopping = consumer.StopAsync().AsTask();

        try
        {
            processingToken.IsCancellationRequested.ShouldBe(isReadingStopped);

            // Ignored without waiting for the stop, which might wait for the requesting processing, but no other message is processed
            Request(consumer, isReconnect, processingToken);
            processingToken.IsCancellationRequested.ShouldBeTrue();
            await WaitUntilIgnoredAsync(consumer, isReconnect);
            stopping.IsCompleted.ShouldBeFalse();
        }
        finally
        {
            release.SetResult();
        }

        await stopping.WaitAsync(Timeout);

        client.Status.ShouldBe(ClientStatus.Initialized);
        client.ConnectCalls.ShouldBe(1);
        consumer.StopCalls.ShouldBe(1);
        consumer.Started.ShouldBeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Invoked only before the disposal")]
    public async Task Request_ShouldNotDisturbReconnection_WhenClientIsDisconnecting(bool isReconnect)
    {
        TaskCompletionSource disconnecting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ManualResetEventSlim releaseDisconnecting = new();
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);

        // Invoked before the handler of the consumer, which isn't stopping yet
        client.Disconnecting.AddHandler(_ =>
        {
            disconnecting.TrySetResult();
            releaseDisconnecting.Wait(Timeout);
            return ValueTask.CompletedTask;
        });
        using TestConsumer consumer = await CreateStartedConsumerAsync(client);

        Task reconnecting = Task.Run(() => client.ReconnectAsync().AsTask());
        await disconnecting.Task.WaitAsync(Timeout);

        try
        {
            consumer.ProcessingToken.IsCancellationRequested.ShouldBeFalse();
            Request(consumer, isReconnect, consumer.ProcessingToken);
            await WaitUntilIgnoredAsync(consumer, isReconnect);
        }
        finally
        {
            releaseDisconnecting.Set();
        }

        await reconnecting.WaitAsync(Timeout);

        client.Status.ShouldBe(ClientStatus.Initialized);
        client.ConnectCalls.ShouldBe(2);
        consumer.StartedAndNotStopping.ShouldBeTrue();
    }

    [Fact]
    public async Task RequestStop_ShouldBeIgnored_WhenMessageIsNotAssignedAnymore()
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = await CreateStartedConsumerAsync(client);
        CancellationToken processingToken = consumer.ProcessingToken;

        consumer.RequestHandler.RequestStop(new TestOffset(), processingToken);

        // The ignored request doesn't prevent the next one
        processingToken.IsCancellationRequested.ShouldBeFalse();
        consumer.StartedAndNotStopping.ShouldBeTrue();
        consumer.RequestHandler.RequestStop(consumer.CurrentIdentifier, processingToken);
        await WaitUntilAsync(() => client.Status == ClientStatus.Disconnected);

        // The reading is stopped again when the client disconnects
        consumer.StopCalls.ShouldBe(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Request_ShouldBeCarriedOutOnce_WhenRequestedAgain(bool isReconnect)
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = await CreateStartedConsumerAsync(client);
        TaskCompletionSource releaseDrain = new(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.DrainGate = releaseDrain.Task;
        CancellationToken processingToken = consumer.ProcessingToken;

        Request(consumer, isReconnect, processingToken);
        Request(consumer, isReconnect, processingToken);
        await WaitUntilIgnoredAsync(consumer, isReconnect);
        releaseDrain.SetResult();

        await WaitUntilAsync(() => isReconnect
            ? consumer.StartCalls == 2 && consumer.StartedAndNotStopping
            : client.Status == ClientStatus.Disconnected);

        // The reading is stopped again when the client disconnects
        consumer.StopCalls.ShouldBe(2);
        client.DisconnectCalls.ShouldBe(1);
        client.ConnectCalls.ShouldBe(isReconnect ? 2 : 1);
    }

    [Fact]
    public async Task Request_ShouldBeIgnored_WhenStopIsRequestedWhileReconnecting()
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = await CreateStartedConsumerAsync(client);
        TaskCompletionSource releaseDrain = new(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.DrainGate = releaseDrain.Task;
        CancellationToken processingToken = consumer.ProcessingToken;

        consumer.RequestHandler.RequestReconnect(processingToken);
        await WaitUntilAsync(() => consumer.DrainCalls == 1);
        consumer.RequestHandler.RequestStop(null, processingToken);
        await WaitUntilIgnoredAsync(consumer, isReconnect: false);
        releaseDrain.SetResult();

        await WaitUntilAsync(() => consumer.StartCalls == 2 && consumer.StartedAndNotStopping);
        client.Status.ShouldBe(ClientStatus.Initialized);
    }

    [Fact]
    public async Task StartAsync_ShouldNotCancelPendingStop_WhenConsumerIsStillStarted()
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = CreateConsumerStartedByClient(client);
        TaskCompletionSource releaseStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.StartGate = releaseStart.Task;
        Task connecting = client.ConnectAsync().AsTask();
        await WaitUntilAsync(() => consumer.StartCalls == 1);

        // The start of the user waits for the pending start and finds the consumer started, before the stop requested meanwhile
        Task starting = consumer.StartAsync().AsTask();
        Request(consumer, isReconnect: false, consumer.ProcessingToken);
        releaseStart.SetResult();
        await connecting.WaitAsync(Timeout);
        await starting.WaitAsync(Timeout);

        await WaitUntilAsync(() => client.Status == ClientStatus.Disconnected);
        consumer.Started.ShouldBeFalse();
        consumer.StartCalls.ShouldBe(1);
    }

    [Fact]
    public async Task StartAsync_ShouldNotCancelPendingStop_WhenConsumerIsStoppedAndProcessingIsBeingCompleted()
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = await CreateStartedConsumerAsync(client);
        TaskCompletionSource releaseDrain = new(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.DrainGate = releaseDrain.Task;

        try
        {
            Request(consumer, isReconnect: false, consumer.ProcessingToken);
            await WaitUntilAsync(() => consumer.DrainCalls == 1);

            await consumer.StartAsync().AsTask().WaitAsync(Timeout);
            consumer.Started.ShouldBeFalse();
        }
        finally
        {
            releaseDrain.SetResult();
        }

        await WaitUntilAsync(() => client.Status == ClientStatus.Disconnected);
        consumer.StartCalls.ShouldBe(1);
    }

    [Fact]
    public async Task StopAsync_ShouldNotDropPendingStop()
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = await CreateStartedConsumerAsync(client);
        TaskCompletionSource releaseStop = new(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.StopGate = releaseStop.Task;
        Request(consumer, isReconnect: false, consumer.ProcessingToken);
        await WaitUntilAsync(() => consumer.StopCalls == 1);

        Task stopping = consumer.StopAsync(false).AsTask();
        releaseStop.SetResult();
        await stopping.WaitAsync(Timeout);

        await WaitUntilAsync(() => client.Status == ClientStatus.Disconnected);
        client.DisconnectCalls.ShouldBe(1);
    }

    [Fact]
    public async Task StopAsync_ShouldWaitForProcessing_WhenStopIsPending()
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = await CreateStartedConsumerAsync(client);
        TaskCompletionSource releaseDrain = new(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.DrainGate = releaseDrain.Task;
        Request(consumer, isReconnect: false, consumer.ProcessingToken);
        await WaitUntilAsync(() => consumer.DrainCalls == 1);

        Task stopping = consumer.StopAsync().AsTask();
        await Task.Delay(SettleDelay);
        stopping.IsCompleted.ShouldBeFalse();

        releaseDrain.SetResult();
        await stopping.WaitAsync(Timeout);
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);
        await WaitUntilAsync(() => client.Status == ClientStatus.Disconnected);
        client.DisconnectCalls.ShouldBe(1);
    }

    [Fact]
    public async Task DisconnectAsync_ShouldWaitForProcessingAndAllowConnect_WhenStopIsPending()
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = await CreateStartedConsumerAsync(client);
        TaskCompletionSource releaseDrain = new(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.DrainGate = releaseDrain.Task;
        Request(consumer, isReconnect: false, consumer.ProcessingToken);
        await WaitUntilAsync(() => consumer.DrainCalls == 1);

        // The client is still connected, for the disconnect to wait for the processing and the connect to follow it
        client.Status.ShouldBe(ClientStatus.Initialized);
        Task disconnecting = client.DisconnectAsync().AsTask();
        await Task.Delay(SettleDelay);
        disconnecting.IsCompleted.ShouldBeFalse();

        releaseDrain.SetResult();
        await disconnecting.WaitAsync(Timeout);
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        await Task.Delay(SettleDelay);

        client.Status.ShouldBe(ClientStatus.Initialized);
        client.DisconnectCalls.ShouldBe(1);
        consumer.StartedAndNotStopping.ShouldBeTrue();
    }

    [Fact]
    public async Task StartAsync_ShouldLeaveStartToReconnection_WhenReconnectionIsPending()
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = await CreateStartedConsumerAsync(client);
        TaskCompletionSource releaseDrain = new(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.DrainGate = releaseDrain.Task;

        Request(consumer, isReconnect: true, consumer.ProcessingToken);
        await WaitUntilAsync(() => consumer.DrainCalls == 1);
        await consumer.StartAsync().AsTask().WaitAsync(Timeout);

        consumer.StartCalls.ShouldBe(1);
        releaseDrain.SetResult();
        await WaitUntilAsync(() => consumer.StartCalls == 2 && consumer.StartedAndNotStopping);
        client.ConnectCalls.ShouldBe(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopAsync_ShouldDropPendingReconnection(bool waitUntilStopped)
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = await CreateStartedConsumerAsync(client);
        TaskCompletionSource releaseDrain = new(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.DrainGate = releaseDrain.Task;
        Request(consumer, isReconnect: true, consumer.ProcessingToken);
        await WaitUntilAsync(() => consumer.DrainCalls == 1);

        Task stopping = consumer.StopAsync(waitUntilStopped).AsTask();
        await Task.Delay(SettleDelay);
        stopping.IsCompleted.ShouldBe(!waitUntilStopped);
        releaseDrain.SetResult();
        await stopping.WaitAsync(Timeout);

        await WaitUntilIgnoredAsync(consumer, isReconnect: true);
        consumer.Started.ShouldBeFalse();
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);
        client.DisconnectCalls.ShouldBe(0);

        await consumer.StartAsync().AsTask().WaitAsync(Timeout);
        consumer.StartedAndNotStopping.ShouldBeTrue();
        consumer.StartCalls.ShouldBe(2);
        client.ConnectCalls.ShouldBe(1);
    }

    [Fact]
    public async Task StopAsync_ShouldDropPendingReconnection_WhenReconnectionFailedToStopReading()
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = await CreateStartedConsumerAsync(client);
        TaskCompletionSource failStop = new(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.StopGate = failStop.Task;
        Request(consumer, isReconnect: true, consumer.ProcessingToken);
        await WaitUntilAsync(() => consumer.StopCalls == 1);

        // Called while the reconnection is stopping the consumer, which then fails
        Task stopping = consumer.StopAsync().AsTask();
        consumer.StopGate = Task.CompletedTask;
        failStop.SetException(new InvalidOperationException("Stop failed"));
        await stopping.WaitAsync(Timeout);
        await WaitUntilIgnoredAsync(consumer, isReconnect: true);

        consumer.StopCalls.ShouldBe(2);
        consumer.Started.ShouldBeFalse();
        client.DisconnectCalls.ShouldBe(0);
    }

    [Fact]
    public async Task StopAsync_ShouldDropPendingReconnection_WhenRequestedWhileWaitingToStop()
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = CreateConsumerStartedByClient(client);
        TaskCompletionSource releaseStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.StartGate = releaseStart.Task;
        Task connecting = client.ConnectAsync().AsTask();
        await WaitUntilAsync(() => consumer.StartCalls == 1);

        // The stop waits for the start, whose processing requests the reconnection in the meantime
        Task stopping = consumer.StopAsync().AsTask();
        Request(consumer, isReconnect: true, consumer.ProcessingToken);
        releaseStart.SetResult();
        await connecting.WaitAsync(Timeout);
        await stopping.WaitAsync(Timeout);
        await WaitUntilIgnoredAsync(consumer, isReconnect: true);

        consumer.Started.ShouldBeFalse();
        client.DisconnectCalls.ShouldBe(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopAsync_ShouldReportStopped_WhenItStopsConsumerBeforePendingReconnection(bool waitUntilStopped)
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = CreateConsumerStartedByClient(client);
        TaskCompletionSource releaseStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.StartGate = releaseStart.Task;
        Task connecting = client.ConnectAsync().AsTask();
        await WaitUntilAsync(() => consumer.StartCalls == 1);

        // The stop waits for the start before the reconnection does
        Task stopping = consumer.StopAsync(waitUntilStopped).AsTask();
        Request(consumer, isReconnect: true, consumer.ProcessingToken);
        releaseStart.SetResult();
        await connecting.WaitAsync(Timeout);
        await stopping.WaitAsync(Timeout);

        consumer.Started.ShouldBeFalse();
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);

        await WaitUntilIgnoredAsync(consumer, isReconnect: true);
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);
    }

    [Fact]
    public async Task StartAsync_ShouldReportStarted_WhenPreviousStopIsCarriedOutAfterReconnecting()
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = await CreateStartedConsumerAsync(client);
        TaskCompletionSource releaseStop = new(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.StopGate = releaseStop.Task;
        Request(consumer, isReconnect: true, consumer.ProcessingToken);
        await WaitUntilAsync(() => consumer.StopCalls == 1);

        // The client is connected again while the stop waits for the one of the reconnection
        Task stopping = consumer.StopAsync().AsTask();
        consumer.StopGate = Task.CompletedTask;
        await client.DisconnectAsync().AsTask().WaitAsync(Timeout);
        Task connecting = client.ConnectAsync().AsTask();
        await WaitUntilAsync(() => consumer.StatusInfo.Status == ConsumerStatus.Started);
        releaseStop.SetResult();
        await stopping.WaitAsync(Timeout);
        await connecting.WaitAsync(Timeout);

        consumer.StartedAndNotStopping.ShouldBeTrue();
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Started);

        await consumer.ConsumeAsync().AsTask().WaitAsync(Timeout);
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Consuming);
    }

    [Fact]
    public async Task StopAsync_ShouldLetConsumerStartAgain_WhenCalledBeforeReconnectionStoppedIt()
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = await CreateStartedConsumerAsync(client);
        TaskCompletionSource releaseStop = new(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.StopGate = releaseStop.Task;
        Request(consumer, isReconnect: true, consumer.ProcessingToken);
        await WaitUntilAsync(() => consumer.StopCalls == 1);

        Task stopping = consumer.StopAsync(false).AsTask();
        releaseStop.SetResult();
        await stopping.WaitAsync(Timeout);
        consumer.DrainGate = new TaskCompletionSource().Task;
        await consumer.StartAsync().AsTask().WaitAsync(Timeout);

        // The dropped reconnection doesn't wait for the processing of the next start
        await WaitUntilIgnoredAsync(consumer, isReconnect: true);
        consumer.StartedAndNotStopping.ShouldBeTrue();
        consumer.DrainCalls.ShouldBe(0);
        client.DisconnectCalls.ShouldBe(0);
        consumer.DrainGate = Task.CompletedTask;
    }

    [Fact]
    public async Task Dispose_ShouldDropPendingReconnection()
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        TestConsumer consumer = await CreateStartedConsumerAsync(client);
        TaskCompletionSource releaseDrain = new(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.DrainGate = releaseDrain.Task;
        Request(consumer, isReconnect: true, consumer.ProcessingToken);
        await WaitUntilAsync(() => consumer.DrainCalls == 1);

        consumer.Dispose();
        releaseDrain.SetResult();
        await WaitUntilIgnoredAsync(consumer, isReconnect: true);

        client.DisconnectCalls.ShouldBe(0);
        client.Status.ShouldBe(ClientStatus.Initialized);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Invoked only before the disposal")]
    [SuppressMessage("ReSharper", "AccessToModifiedClosure", Justification = "The handler must be added before the consumer is created")]
    public async Task RequestReconnect_ShouldDisconnectOnceProcessingIsCompleted()
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        TestConsumer? startedConsumer = null;
        bool? isStarted = null;
        int drainCalls = 0;

        // Invoked before the handler of the consumer, which isn't notified when another handler fails
        client.Disconnecting.AddHandler(_ =>
        {
            isStarted ??= startedConsumer?.Started;
            drainCalls = startedConsumer?.DrainCalls ?? 0;
            return ValueTask.CompletedTask;
        });
        using TestConsumer consumer = startedConsumer = await CreateStartedConsumerAsync(client);

        Request(consumer, isReconnect: true, consumer.ProcessingToken);
        await WaitUntilAsync(() => consumer.StartCalls == 2 && consumer.StartedAndNotStopping);

        isStarted.ShouldBe(false);
        drainCalls.ShouldBe(1);
    }

    [Fact]
    public async Task RequestReconnect_ShouldLetDisconnectTakeOver_WhenDisconnectedBeforeProcessingIsCompleted()
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = await CreateStartedConsumerAsync(client);
        TaskCompletionSource releaseDrain = new(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.DrainGate = releaseDrain.Task;

        Request(consumer, isReconnect: true, consumer.ProcessingToken);
        await WaitUntilAsync(() => consumer.DrainCalls == 1);
        Task disconnecting = client.DisconnectAsync().AsTask();
        await WaitUntilAsync(() => consumer.DrainCalls == 2);

        // The disconnect waits for the processing as well
        client.Status.ShouldBe(ClientStatus.Disconnecting);
        disconnecting.IsCompleted.ShouldBeFalse();
        releaseDrain.SetResult();
        await disconnecting.WaitAsync(Timeout);
        await WaitUntilIgnoredAsync(consumer, isReconnect: true);

        client.Status.ShouldBe(ClientStatus.Disconnected);
        client.ConnectCalls.ShouldBe(1);
        consumer.Started.ShouldBeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RequestReconnect_ShouldConnectAgainOnlyIfDisconnectWasRequestedBefore_WhenThatDisconnectFailed(bool isDisconnectedBefore)
    {
        bool isDisconnectFailing = true;
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);

        // Throws synchronously, before the consumer is notified
        client.Disconnecting.AddHandler(_ =>
        {
            if (!isDisconnectFailing)
                return ValueTask.CompletedTask;

            isDisconnectFailing = false;
            throw new InvalidOperationException("Disconnect failed");
        });
        using TestConsumer consumer = await CreateStartedConsumerAsync(client);
        TaskCompletionSource releaseDrain = new(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.DrainGate = releaseDrain.Task;

        if (isDisconnectedBefore)
            await Should.ThrowAsync<InvalidOperationException>(client.DisconnectAsync().AsTask().WaitAsync(Timeout));

        Request(consumer, isReconnect: true, consumer.ProcessingToken);
        await WaitUntilAsync(() => consumer.DrainCalls == 1);

        if (!isDisconnectedBefore)
            await Should.ThrowAsync<InvalidOperationException>(client.DisconnectAsync().AsTask().WaitAsync(Timeout));

        releaseDrain.SetResult();
        await WaitUntilAsync(() => client.DisconnectCalls == 1 && client.Status != ClientStatus.Disconnecting);

        if (isDisconnectedBefore)
            await WaitUntilAsync(() => consumer.StartCalls == 2 && consumer.StartedAndNotStopping);

        client.ConnectCalls.ShouldBe(isDisconnectedBefore ? 2 : 1);
        client.Status.ShouldBe(isDisconnectedBefore ? ClientStatus.Initialized : ClientStatus.Disconnected);
        consumer.Started.ShouldBe(isDisconnectedBefore);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RequestReconnect_ShouldBeIgnored_WhenConnectedAgainBeforeProcessingIsCompleted(bool isRequestedAgain)
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = await CreateStartedConsumerAsync(client);
        TaskCompletionSource releaseFirstDrain = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseSecondDrain = new(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.DrainGate = releaseFirstDrain.Task;
        int disconnectingCalls = 0;
        client.Disconnecting.AddHandler(_ =>
        {
            Interlocked.Increment(ref disconnectingCalls);
            return ValueTask.CompletedTask;
        });

        Request(consumer, isReconnect: true, consumer.ProcessingToken);
        await WaitUntilAsync(() => consumer.DrainCalls == 1);
        consumer.DrainGate = Task.CompletedTask;
        await client.DisconnectAsync().AsTask().WaitAsync(Timeout);
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);

        if (isRequestedAgain)
        {
            consumer.DrainGate = releaseSecondDrain.Task;
            Request(consumer, isReconnect: true, consumer.ProcessingToken);
            await WaitUntilAsync(() => consumer.DrainCalls == 3);
        }

        // The outdated request neither disturbs the new connection nor carries out the new request too early
        releaseFirstDrain.SetResult();
        await WaitUntilIgnoredAsync(consumer, isReconnect: true);
        client.Status.ShouldBe(ClientStatus.Initialized);
        disconnectingCalls.ShouldBe(1);
        consumer.StartedAndNotStopping.ShouldBe(!isRequestedAgain);

        if (!isRequestedAgain)
            return;

        releaseSecondDrain.SetResult();
        await WaitUntilAsync(() => consumer.StartCalls == 3 && consumer.StartedAndNotStopping);
        client.ConnectCalls.ShouldBe(3);
    }

    [Fact]
    public async Task RequestReconnect_ShouldBeIgnored_WhenConnectedAgainAndConsumerIsNotStartedYet()
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = CreateConsumer(client);
        TaskCompletionSource releaseDrain = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        await consumer.StartAsync().AsTask().WaitAsync(Timeout);
        consumer.DrainGate = releaseDrain.Task;

        Request(consumer, isReconnect: true, consumer.ProcessingToken);
        await WaitUntilAsync(() => consumer.DrainCalls == 1);
        consumer.DrainGate = Task.CompletedTask;
        await client.DisconnectAsync().AsTask().WaitAsync(Timeout);
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        releaseDrain.SetResult();
        await WaitUntilIgnoredAsync(consumer, isReconnect: true);

        client.Status.ShouldBe(ClientStatus.Initialized);
        client.DisconnectCalls.ShouldBe(1);
        client.ConnectCalls.ShouldBe(2);
    }

    [Fact]
    public async Task RequestReconnect_ShouldBeIgnored_WhenCustomClientIsDisconnectedBeforeProcessingIsCompleted()
    {
        using TestConsumer consumer = CreateConsumer();
        TaskCompletionSource releaseDrain = new(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.DrainGate = releaseDrain.Task;
        await consumer.StartAsync().AsTask().WaitAsync(Timeout);

        Request(consumer, isReconnect: true, consumer.ProcessingToken);
        await WaitUntilAsync(() => consumer.DrainCalls == 1);
        consumer.Client.Status.Returns(ClientStatus.Disconnected);
        releaseDrain.SetResult();
        await WaitUntilIgnoredAsync(consumer, isReconnect: true);

        await consumer.Client.DidNotReceive().ReconnectAsync();

        // The consumer can be started again, since no reconnection is pending anymore
        consumer.Client.Status.Returns(ClientStatus.Initialized);
        await consumer.StartAsync().AsTask().WaitAsync(Timeout);
        consumer.StartedAndNotStopping.ShouldBeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Invoked only before the disposal")]
    public async Task Request_ShouldStopConsumer_WhenOngoingDisconnectFailsBeforeStoppingIt(bool isReconnect)
    {
        using ManualResetEventSlim failDisconnect = new();
        TaskCompletionSource disconnectStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        int disconnectingCalls = 0;

        // Invoked before the handler of the consumer, which isn't reached when this one throws synchronously
        client.Disconnecting.AddHandler(_ =>
        {
            if (Interlocked.Increment(ref disconnectingCalls) > 1)
                return ValueTask.CompletedTask;

            disconnectStarted.SetResult();
            failDisconnect.Wait(Timeout);
            throw new InvalidOperationException("Handler failed");
        });
        using TestConsumer consumer = await CreateStartedConsumerAsync(client);
        Task disconnecting = Task.Run(() => client.DisconnectAsync().AsTask());
        await disconnectStarted.Task.WaitAsync(Timeout);

        try
        {
            Request(consumer, isReconnect, consumer.ProcessingToken);
            await WaitUntilIgnoredAsync(consumer, isReconnect);

            // The processing is canceled: the consumer must not appear as started, for it to be possible to start it again
            await WaitUntilAsync(() => !consumer.Started);
        }
        finally
        {
            failDisconnect.Set();
        }

        await Should.ThrowAsync<InvalidOperationException>(disconnecting.WaitAsync(Timeout));
        client.Status.ShouldBe(ClientStatus.Initialized);
        consumer.StopCalls.ShouldBe(1);
        await consumer.StartAsync().AsTask().WaitAsync(Timeout);
        consumer.StartedAndNotStopping.ShouldBeTrue();
        consumer.ProcessingToken.IsCancellationRequested.ShouldBeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Request_ShouldCancelProcessingBeforeReturning(bool isReconnect)
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = await CreateStartedConsumerAsync(client);
        TaskCompletionSource releaseStop = new(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.StopGate = releaseStop.Task;
        CancellationToken processingToken = consumer.ProcessingToken;

        try
        {
            if (isReconnect)
                await consumer.TriggerReconnectAsync().AsTask().WaitAsync(Timeout);
            else
                Request(consumer, isReconnect: false, processingToken);

            // No other message is processed, while the client stays connected until the processing is completed
            processingToken.IsCancellationRequested.ShouldBeTrue();
            client.Status.ShouldBe(ClientStatus.Initialized);
        }
        finally
        {
            releaseStop.SetResult();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Request_ShouldNotStopConsumer_WhenUserRestartedItMeanwhile(bool isReconnect)
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = await CreateStartedConsumerAsync(client);
        TaskCompletionSource releaseStop = new(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.StopGate = releaseStop.Task;

        // The consumer isn't seen as stopped yet when the request is ignored, but it's already being started again
        Task stopping = consumer.StopAsync().AsTask();
        Task starting = consumer.StartAsync().AsTask();
        Request(consumer, isReconnect, consumer.ProcessingToken);
        await WaitUntilIgnoredAsync(consumer, isReconnect);
        await Task.Delay(SettleDelay);
        releaseStop.SetResult();
        await Task.WhenAll(stopping, starting).WaitAsync(Timeout);
        await Task.Delay(SettleDelay);

        consumer.StartedAndNotStopping.ShouldBeTrue();
        consumer.StopCalls.ShouldBe(1);
        client.Status.ShouldBe(ClientStatus.Initialized);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Request_ShouldWaitForConsumerToStart_WhenRequestedWhileStarting(bool isReconnect)
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = CreateConsumerStartedByClient(client);
        TaskCompletionSource releaseStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.StartGate = releaseStart.Task;
        Task connecting = client.ConnectAsync().AsTask();
        consumer.Starting.ShouldBeTrue();

        Request(consumer, isReconnect, consumer.ProcessingToken);
        await Task.Delay(SettleDelay);
        consumer.StopCalls.ShouldBe(0);

        releaseStart.SetResult();
        await connecting.WaitAsync(Timeout);
        await WaitUntilAsync(() => isReconnect
            ? consumer.StartCalls == 2 && consumer.StartedAndNotStopping
            : client.Status == ClientStatus.Disconnected);

        // The reading is stopped again when the client disconnects
        consumer.StopCalls.ShouldBe(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Invoked only by the stop awaited in the test")]
    public async Task Request_ShouldNotBlockCaller_WhenStopBlocks(bool isReconnect)
    {
        using ManualResetEventSlim releaseStop = new();
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = await CreateStartedConsumerAsync(client);
        bool? isReleasedByTest = null;

        // The reading is stopped again when the client disconnects: only the first stop tells whether the caller was blocked
        consumer.StopCoreCallback = () => isReleasedByTest ??= releaseStop.Wait(Timeout);

        // Requested by the thread that releases the stop
        Request(consumer, isReconnect, consumer.ProcessingToken);
        releaseStop.Set();

        await WaitUntilAsync(() => client.DisconnectCalls == 1);
        isReleasedByTest.ShouldBe(true);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Awaited before the disposal")]
    public async Task RequestReconnect_ShouldBeIgnored_WhenStartFails()
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = await CreateStartedConsumerAsync(client);
        await consumer.StopAsync().AsTask().WaitAsync(Timeout);
        consumer.StartCoreCallback = () =>
        {
            Request(consumer, isReconnect: true, consumer.ProcessingToken);
            throw new InvalidOperationException("Start failed");
        };

        await Should.ThrowAsync<InvalidOperationException>(consumer.StartAsync().AsTask().WaitAsync(Timeout));
        await WaitUntilIgnoredAsync(consumer, isReconnect: true);

        consumer.Started.ShouldBeFalse();
        client.DisconnectCalls.ShouldBe(0);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Awaited before the disposal")]
    public async Task RequestStop_ShouldDisconnectAndAllowNextStart_WhenStartFails()
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = await CreateStartedConsumerAsync(client);
        await consumer.StopAsync().AsTask().WaitAsync(Timeout);
        consumer.StartCoreCallback = () =>
        {
            Request(consumer, isReconnect: false, consumer.ProcessingToken);
            throw new InvalidOperationException("Start failed");
        };

        await Should.ThrowAsync<InvalidOperationException>(consumer.StartAsync().AsTask().WaitAsync(Timeout));
        await WaitUntilAsync(() => client.Status == ClientStatus.Disconnected);

        consumer.Started.ShouldBeFalse();

        // Neither the failed start nor the stop is left pending
        consumer.StartCoreCallback = null;
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        await consumer.StartAsync().AsTask().WaitAsync(Timeout);
        consumer.StartedAndNotStopping.ShouldBeTrue();
    }

    [Theory]
    [InlineData("stop reading", false)]
    [InlineData("stop reading", true)]
    [InlineData("cancel processing", false)]
    [InlineData("cancel processing", true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Invoked only before the disposal")]
    public async Task Request_ShouldDisconnectOrReconnect_WhenStopFailsOnce(string failingStep, bool isReconnect)
    {
        CancellationTokenCapturingBehavior behavior = new();
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = await CreateStartedConsumerAsync(client, behavior);
        await consumer.ConsumeAsync().AsTask().WaitAsync(Timeout);

        if (failingStep == "stop reading")
        {
            consumer.StopCoreCallback = () =>
            {
                consumer.StopCoreCallback = null;
                throw new InvalidOperationException("Stop failed");
            };
        }

        // E.g. a callback registered by a subscriber
        await using CancellationTokenRegistration registration = behavior.CancellationToken.Register(() =>
        {
            if (failingStep == "cancel processing")
                throw new InvalidOperationException("Stop failed");
        });

        Request(consumer, isReconnect, consumer.ProcessingToken);
        await WaitUntilAsync(() => isReconnect
            ? consumer.StartCalls == 2 && consumer.StartedAndNotStopping
            : client.Status == ClientStatus.Disconnected);

        // Stopped again when the client disconnects, which therefore succeeds
        consumer.StopCalls.ShouldBe(2);
        client.DisconnectCalls.ShouldBe(1);
        client.ConnectCalls.ShouldBe(isReconnect ? 2 : 1);
        consumer.Logger.Received(
            LogLevel.Error,
            failingStep == "stop reading" ? typeof(InvalidOperationException) : typeof(AggregateException),
            null,
            1032);
    }

    [Fact]
    public async Task RequestStop_ShouldLeaveConsumerStopped_WhenDisconnectFailsBeforeStoppingIt()
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        int disconnectingCalls = 0;

        // Invoked before the handler of the consumer
        client.Disconnecting.AddHandler(_ => Interlocked.Increment(ref disconnectingCalls) == 1
            ? throw new InvalidOperationException("Handler failed")
            : ValueTask.CompletedTask);
        using TestConsumer consumer = await CreateStartedConsumerAsync(client);

        Request(consumer, isReconnect: false, consumer.ProcessingToken);
        await WaitUntilAsync(() => disconnectingCalls == 1 && client.Status == ClientStatus.Initialized && !consumer.Started);
        consumer.StopCalls.ShouldBe(1);

        // The processing is canceled, hence the consumer can be started again and the requests work as usual
        await consumer.StartAsync().AsTask().WaitAsync(Timeout);
        consumer.StartedAndNotStopping.ShouldBeTrue();
        consumer.ProcessingToken.IsCancellationRequested.ShouldBeFalse();

        Request(consumer, isReconnect: true, consumer.ProcessingToken);
        await WaitUntilAsync(() => consumer.StartCalls == 3 && consumer.StartedAndNotStopping);
        client.ConnectCalls.ShouldBe(2);
        client.Status.ShouldBe(ClientStatus.Initialized);
    }

    [Fact]
    public async Task StopAsync_ShouldCancelTokensOfAllIncarnationsAndLogEveryFailure()
    {
        CancellationTokenCapturingBehavior behavior = new();
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = await CreateStartedConsumerAsync(client, behavior);
        List<CancellationTokenRegistration> registrations = [];
        List<CancellationToken> tokens = [];

        foreach (string failure in new[] { "test 1", "test 2" })
        {
            SequenceStore sequenceStore = new(Substitute.For<ISilverbackLogger>())
            {
                Incarnation = new ChannelIncarnation(
                    consumer,
                    consumer.ProcessingToken,
                    consumer.SubscribersCancellation.GetChannelTokenSource(failure))
            };
            await consumer.ConsumeAsync(sequenceStore).AsTask().WaitAsync(Timeout);

            // The incarnation passes its own token to the subscribers
            behavior.CancellationToken.ShouldBe(sequenceStore.Incarnation.SubscribersToken!.Value);
            tokens.Add(behavior.CancellationToken);
            registrations.Add(behavior.CancellationToken.Register(() => throw new InvalidOperationException(failure)));
        }

        // The others get the one of the consumer
        await consumer.ConsumeAsync().AsTask().WaitAsync(Timeout);
        behavior.CancellationToken.ShouldBe(consumer.SubscribersCancellation.ConsumerToken);
        tokens.Add(behavior.CancellationToken);
        tokens.Distinct().Count().ShouldBe(3);

        await consumer.StopAsync().AsTask().WaitAsync(Timeout);

        tokens.ShouldAllBe(token => token.IsCancellationRequested);
        consumer.Logger.Received(LogLevel.Error, typeof(AggregateException), null, 1032, "One or more errors occurred. (test 1)");
        consumer.Logger.Received(LogLevel.Error, typeof(AggregateException), null, 1032, "One or more errors occurred. (test 2)");

        foreach (CancellationTokenRegistration registration in registrations)
        {
            await registration.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Invoked only before the disposal")]
    public async Task Request_ShouldStopReadingBeforeCancelingSubscribers(bool isReconnect)
    {
        CancellationTokenCapturingBehavior behavior = new();
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = await CreateStartedConsumerAsync(client, behavior);
        await consumer.ConsumeAsync().AsTask().WaitAsync(Timeout);
        bool? isCanceledWhenStoppingReading = null;
        consumer.StopCoreCallback = () => isCanceledWhenStoppingReading ??= behavior.CancellationToken.IsCancellationRequested;

        Request(consumer, isReconnect, consumer.ProcessingToken);
        await WaitUntilAsync(() => client.DisconnectCalls == 1);

        // A subscriber that returns as soon as its token is canceled must not complete the messages it didn't process
        isCanceledWhenStoppingReading.ShouldBe(false);
        behavior.CancellationToken.IsCancellationRequested.ShouldBeTrue();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Invoked only before the disposal")]
    [SuppressMessage("Usage", "VSTHRD002:Avoid problematic synchronous waits", Justification = "The lock must be held meanwhile")]
    public async Task Request_ShouldBeIgnored_WhenConsumerIsStoppedWhileRequestIsBeingAccepted(bool isRestarted, bool isReconnect)
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = await CreateStartedConsumerAsync(client);
        CancellationToken processingToken = consumer.ProcessingToken;

        RunWhileAnotherThreadIsBlocked(
            client,
            () => Request(consumer, isReconnect, processingToken),
            () =>
            {
                consumer.StopAsync().AsTask().Wait(Timeout).ShouldBeTrue();

                if (isRestarted)
                    consumer.StartAsync().AsTask().Wait(Timeout).ShouldBeTrue();
            });

        await WaitUntilIgnoredAsync(consumer, isReconnect);
        client.Status.ShouldBe(ClientStatus.Initialized);
        client.ConnectCalls.ShouldBe(1);
        consumer.StopCalls.ShouldBe(1);
        consumer.StartedAndNotStopping.ShouldBe(isRestarted);
    }

    [Fact]
    public async Task RequestStop_ShouldStopConsumer_WhenCheckingIdentifierFails()
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = await CreateStartedConsumerAsync(client);
        consumer.IsStillAssignedCallback = () => throw new InvalidOperationException("Check failed");

        Request(consumer, isReconnect: false, consumer.ProcessingToken);
        await WaitUntilAsync(() => client.Status == ClientStatus.Disconnected);

        // The reading is stopped again when the client disconnects
        consumer.StopCalls.ShouldBe(2);
        consumer.Logger.Received(LogLevel.Error, typeof(InvalidOperationException), null, 1032, "Check failed");
    }

    [Fact]
    public async Task TriggerReconnectAsync_ShouldNotAffectNextStart_WhenConsumerWasNeverStarted()
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = CreateConsumer(client);
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);

        await consumer.TriggerReconnectAsync().AsTask().WaitAsync(Timeout);
        await WaitUntilIgnoredAsync(consumer, isReconnect: true);
        await consumer.StartAsync().AsTask().WaitAsync(Timeout);
        await Task.Delay(SettleDelay);

        consumer.StartedAndNotStopping.ShouldBeTrue();
        consumer.StopCalls.ShouldBe(0);
        client.ConnectCalls.ShouldBe(1);
        client.Status.ShouldBe(ClientStatus.Initialized);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("ReSharper", "DisposeOnUsingVariable", Justification = "The disposal is under test")]
    public async Task Dispose_ShouldCancelProcessing_WhenConsumerWasNeverStarted(bool isReconnect)
    {
        using TestConsumer consumer = CreateConsumer();

        consumer.Dispose();

        consumer.ProcessingToken.IsCancellationRequested.ShouldBeTrue();
        Request(consumer, isReconnect, consumer.ProcessingToken);
        await WaitUntilIgnoredAsync(consumer, isReconnect);
        consumer.StopCalls.ShouldBe(0);
    }

    [Fact]
    public async Task Request_ShouldBeIgnored_WhenTokenPrecedesFirstStart()
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = CreateConsumerStartedByClient(client);
        CancellationToken initialToken = consumer.ProcessingToken;
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);

        Request(consumer, isReconnect: true, initialToken);
        await WaitUntilIgnoredAsync(consumer, isReconnect: true);

        consumer.ProcessingToken.IsCancellationRequested.ShouldBeFalse();
        consumer.StartedAndNotStopping.ShouldBeTrue();
        client.Status.ShouldBe(ClientStatus.Initialized);
    }

    [Fact]
    [SuppressMessage("ReSharper", "DisposeOnUsingVariable", Justification = "The disposal is under test")]
    public async Task TriggerReconnectAsync_ShouldBeIgnored_WhenDisposedWithoutStarting()
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = CreateConsumer(client);
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        consumer.Dispose();

        await consumer.TriggerReconnectAsync().AsTask().WaitAsync(Timeout);

        await WaitUntilIgnoredAsync(consumer, isReconnect: true);
        client.Status.ShouldBe(ClientStatus.Initialized);
        client.ConnectCalls.ShouldBe(1);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Invoked only before the disposal")]
    public async Task StartAsync_ShouldReplaceProcessingTokenBeforeStarting()
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = CreateConsumer(client);
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        CancellationToken firstToken = consumer.ProcessingToken;
        CancellationToken startToken = firstToken;
        consumer.StartCoreCallback = () => startToken = consumer.ProcessingToken;

        await consumer.StartAsync().AsTask().WaitAsync(Timeout);

        // Already set for the channels started by the start itself
        startToken.ShouldNotBe(firstToken);
        startToken.IsCancellationRequested.ShouldBeFalse();
        consumer.ProcessingToken.ShouldBe(startToken);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Invoked only by the calls awaited in the test")]
    public async Task RequestStop_ShouldNotDeadlock_WhenAnotherThreadUsesConsumerWhileCheckingIdentifier()
    {
        TestBrokerClient client = new();
        await using ConfiguredAsyncDisposable clientDisposable = client.ConfigureAwait(false);
        using TestConsumer consumer = await CreateStartedConsumerAsync(client);

        // The broker checks the identifier holding its own lock, which another thread might hold while using the consumer (e.g. in a
        // callback invoked by the broker)
        bool isCompleted = false;
        consumer.IsStillAssignedCallback = () =>
            isCompleted = Task.Run(() => consumer.StartAsync().AsTask()).Wait(Timeout);

        consumer.RequestHandler.RequestStop(consumer.CurrentIdentifier, consumer.ProcessingToken);

        isCompleted.ShouldBeTrue();
        await WaitUntilAsync(() => client.Status == ClientStatus.Disconnected);
    }

    private static IInboundEnvelope CreateEnvelope(TestOffset offset)
    {
        IInboundEnvelope envelope = Substitute.For<IInboundEnvelope>();
        envelope.BrokerMessageIdentifier.Returns(offset);
        envelope.Headers.Returns([]);

        return envelope;
    }

    private static void Request(TestConsumer consumer, bool isReconnect, CancellationToken processingToken)
    {
        if (isReconnect)
            consumer.RequestHandler.RequestReconnect(processingToken);
        else
            consumer.RequestHandler.RequestStop(consumer.CurrentIdentifier, processingToken);
    }

    private static async Task<TestConsumer> CreateStartedConsumerAsync(TestBrokerClient client, params IConsumerBehavior[] behaviors)
    {
        TestConsumer consumer = CreateConsumerStartedByClient(client, behaviors);
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);

        return consumer;
    }

    private static TestConsumer CreateConsumerStartedByClient(TestBrokerClient client, params IConsumerBehavior[] behaviors)
    {
        TestConsumer consumer = CreateConsumer(client, behaviors);
        client.Initialized.AddHandler(_ => consumer.StartWhenConnectedAsync());

        return consumer;
    }

    private static Task WaitUntilIgnoredAsync(TestConsumer consumer, bool isReconnect) =>
        WaitUntilLoggedAsync(consumer, isReconnect ? ReconnectIgnoredMessage : StopIgnoredMessage);

    private static async Task WaitUntilLoggedAsync(TestConsumer consumer, string message)
    {
        // The substitute throws if the message wasn't logged, which the wait treats as a condition that isn't met yet
        await AsyncTestingUtil.WaitAsync(
            () =>
            {
                consumer.Logger.Received(LogLevel.Trace, null, message);

                return true;
            },
            Timeout);

        // The wait doesn't throw when it times out
        consumer.Logger.Received(LogLevel.Trace, null, message);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        await AsyncTestingUtil.WaitAsync(condition, Timeout);

        // The wait doesn't throw when it times out
        condition.Invoke().ShouldBeTrue();
    }
}
