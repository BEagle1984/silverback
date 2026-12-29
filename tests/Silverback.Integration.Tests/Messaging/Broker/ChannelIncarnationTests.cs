// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Broker;
using Silverback.Tests.Types;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Broker;

public class ChannelIncarnationTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task RunAsync_ShouldTrackTaskUntilCompleted()
    {
        ChannelIncarnation incarnation = new(Substitute.For<IConsumer>());
        TaskCompletionSource release1 = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release2 = new(TaskCreationOptions.RunContinuationsAsynchronously);

        Task task1 = incarnation.RunAsync(() => release1.Task);
        Task task2 = incarnation.RunAsync(() => release2.Task);

        incarnation.Dead.IsCompleted.ShouldBeFalse();

        release1.SetResult();
        await task1.WaitAsync(Timeout);
        incarnation.Dead.IsCompleted.ShouldBeFalse();

        // A failed task is completed as well
        release2.SetException(new InvalidOperationException("test"));
        await Should.ThrowAsync<InvalidOperationException>(task2.WaitAsync(Timeout));
        await incarnation.Dead.WaitAsync(Timeout);
    }

    [Fact]
    public async Task RunAsync_ShouldTrackTaskBeforeStartingIt()
    {
        IConsumer consumer = Substitute.For<IConsumer>();
        int untrackedCount = 0;
        Stopwatch stopwatch = Stopwatch.StartNew();

        // Repeated, since a task tracked too late would only sometimes be executed before
        for (int i = 0; i < 100_000 && stopwatch.Elapsed < TimeSpan.FromSeconds(1); i++)
        {
            ChannelIncarnation incarnation = new(consumer);

            await incarnation.RunAsync(() =>
            {
                if (GetPendingTasksCount(incarnation) == 0)
                    untrackedCount++;

                return Task.CompletedTask;
            }).WaitAsync(Timeout);
        }

        untrackedCount.ShouldBe(0);
    }

    [Fact]
    public async Task RunAsync_ShouldNotKeepTask_WhenFunctionReturnsCompletedTask()
    {
        ChannelIncarnation incarnation = new(Substitute.For<IConsumer>());

        await incarnation.RunAsync(() => Task.CompletedTask).WaitAsync(Timeout);

        await incarnation.Dead.WaitAsync(Timeout);
        incarnation.Dead.IsCompletedSuccessfully.ShouldBeTrue();
    }

    [Fact]
    public async Task Current_ShouldReturnIncarnationToExecutedFunctionOnly()
    {
        ChannelIncarnation incarnation = new(Substitute.For<IConsumer>());
        ChannelIncarnation? currentAtStart = null;
        ChannelIncarnation? currentAfterAwait = null;
        ChannelIncarnation? currentInStartedTask = null;

        await incarnation.RunAsync(async () =>
        {
            currentAtStart = ChannelIncarnation.Current;
            await Task.Yield();
            currentAfterAwait = ChannelIncarnation.Current;
            await Task.Run(() => currentInStartedTask = ChannelIncarnation.Current);
        }).WaitAsync(Timeout);

        currentAtStart.ShouldBe(incarnation);
        currentAfterAwait.ShouldBe(incarnation);
        currentInStartedTask.ShouldBe(incarnation);
        ChannelIncarnation.Current.ShouldBeNull();
    }

    [Fact]
    public async Task Current_ShouldReturnInnermostIncarnation_WhenFunctionsAreNested()
    {
        ChannelIncarnation outerIncarnation = new(Substitute.For<IConsumer>());
        ChannelIncarnation innerIncarnation = new(Substitute.For<IConsumer>());
        ChannelIncarnation? currentInInner = null;
        ChannelIncarnation? currentAfterInner = null;

        await outerIncarnation.RunAsync(async () =>
        {
            await innerIncarnation.RunAsync(() =>
            {
                currentInInner = ChannelIncarnation.Current;

                return Task.CompletedTask;
            });
            currentAfterInner = ChannelIncarnation.Current;
        }).WaitAsync(Timeout);

        currentInInner.ShouldBe(innerIncarnation);
        currentAfterInner.ShouldBe(outerIncarnation);
    }

    [Fact]
    public async Task Dead_ShouldCompleteOnlyOnceLastTaskIsCompleted()
    {
        ChannelIncarnation incarnation = new(Substitute.For<IConsumer>());
        TaskCompletionSource releaseLoop = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseTask = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? task = null;
        incarnation.Dead.IsCompleted.ShouldBeFalse();

        // The loop starts the other tasks, e.g. the processing of a batch
        Task loop = incarnation.RunAsync(async () =>
        {
            await releaseLoop.Task;
            task = incarnation.RunAsync(() => releaseTask.Task);
        });
        releaseLoop.SetResult();
        await loop.WaitAsync(Timeout);
        incarnation.Dead.IsCompleted.ShouldBeFalse();

        releaseTask.SetException(new InvalidOperationException("test"));

        await incarnation.Dead.WaitAsync(Timeout);
        task.ShouldNotBeNull().IsFaulted.ShouldBeTrue();
    }

    [Fact]
    public async Task GetCallingProcessing_ShouldReturnLiveIncarnationOfConsumerUsingClientOnly()
    {
        IConsumer consumer = CreateConsumer();
        IBrokerClient otherClient = Substitute.For<IBrokerClient>();
        ChannelIncarnation incarnation = new(consumer);
        TaskCompletionSource releaseWork = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<ChannelIncarnation?> work = Task.FromResult<ChannelIncarnation?>(incarnation);

        await incarnation.RunAsync(() =>
        {
            ChannelIncarnation.GetCallingProcessing(consumer.Client).ShouldBe(incarnation);
            ChannelIncarnation.GetCallingProcessing(otherClient).ShouldBeNull();

            work = Task.Run(async () =>
            {
                await releaseWork.Task;
                return ChannelIncarnation.GetCallingProcessing(consumer.Client);
            });

            return Task.CompletedTask;
        }).WaitAsync(Timeout);
        await incarnation.Dead.WaitAsync(Timeout);
        releaseWork.SetResult();

        // The work outlives the incarnation
        (await work.WaitAsync(Timeout)).ShouldBeNull();
        ChannelIncarnation.GetCallingProcessing(consumer.Client).ShouldBeNull();
    }

    [Fact]
    public async Task CarryOutCallAsync_ShouldStartCallWithoutCurrentIncarnationAndNotWait_WhenCalledByProcessing()
    {
        ChannelIncarnation incarnation = new(Substitute.For<IConsumer>());
        TaskCompletionSource releaseCall = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource callCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ChannelIncarnation? currentAtStart = incarnation;
        ChannelIncarnation? currentAfterAwait = incarnation;
        ChannelIncarnation? currentAfterCall = null;
        int startThreadId = -1;
        int callerThreadId = -2;
        bool isReturned = false;

        await incarnation.RunAsync(() =>
        {
            callerThreadId = Environment.CurrentManagedThreadId;
            ValueTask call = ChannelIncarnation.CarryOutCallAsync(
                incarnation,
                async () =>
                {
                    startThreadId = Environment.CurrentManagedThreadId;
                    currentAtStart = ChannelIncarnation.Current;
                    await releaseCall.Task;
                    currentAfterAwait = ChannelIncarnation.Current;
                    callCompleted.SetResult();
                });
            isReturned = call.IsCompletedSuccessfully;
            currentAfterCall = ChannelIncarnation.Current;

            return Task.CompletedTask;
        }).WaitAsync(Timeout);

        isReturned.ShouldBeTrue();
        callCompleted.Task.IsCompleted.ShouldBeFalse();

        releaseCall.SetResult();
        await callCompleted.Task.WaitAsync(Timeout);

        startThreadId.ShouldBe(callerThreadId);
        currentAtStart.ShouldBeNull();
        currentAfterAwait.ShouldBeNull();
        currentAfterCall.ShouldBe(incarnation);
    }

    [Fact]
    public async Task CarryOutCallAsync_ShouldWaitForCallWithoutCurrentIncarnation_WhenNotCalledByProcessing()
    {
        ChannelIncarnation incarnation = new(Substitute.For<IConsumer>());
        TaskCompletionSource releaseCall = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ChannelIncarnation? currentInCall = incarnation;
        ChannelIncarnation? currentAfterCall = null;
        Task call = Task.CompletedTask;

        await incarnation.RunAsync(() =>
        {
            call = ChannelIncarnation.CarryOutCallAsync(
                null,
                async () =>
                {
                    currentInCall = ChannelIncarnation.Current;
                    await releaseCall.Task;
                }).AsTask();
            currentAfterCall = ChannelIncarnation.Current;

            return Task.CompletedTask;
        }).WaitAsync(Timeout);

        call.IsCompleted.ShouldBeFalse();

        releaseCall.SetResult();
        await call.WaitAsync(Timeout);

        currentInCall.ShouldBeNull();
        currentAfterCall.ShouldBe(incarnation);
    }

    [Fact]
    public async Task CarryOutCallAsync_ShouldThrow_WhenNotCalledByProcessingAndCallFails()
    {
        Func<Task> act = () => ChannelIncarnation.CarryOutCallAsync(null, () => throw new InvalidOperationException("test")).AsTask();

        await act.ShouldThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public void CancelProcessing_ShouldForwardOriginalProcessingToken()
    {
        using CancellationTokenSource processingTokenSource = new();
        RequestHandlingConsumer consumer = Substitute.For<RequestHandlingConsumer>();
        consumer.ProcessingToken.Returns(processingTokenSource.Token);
        ChannelIncarnation incarnation = new(consumer);
        consumer.ProcessingToken.Returns(CancellationToken.None);

        incarnation.CancelProcessing();

        consumer.Received(1).CancelProcessing(Arg.Any<CancellationToken>());
        consumer.Received(1).CancelProcessing(processingTokenSource.Token);
    }

    [Fact]
    public void CancelProcessing_ShouldNotThrow_WhenConsumerDoesNotHandleRequests()
    {
        ChannelIncarnation incarnation = new(Substitute.For<IConsumer>());

        Should.NotThrow(incarnation.CancelProcessing);
    }

    [Fact]
    public void RequestStop_ShouldForwardRequestWithOriginalProcessingToken()
    {
        using CancellationTokenSource processingTokenSource = new();
        RequestHandlingConsumer consumer = Substitute.For<RequestHandlingConsumer>();
        consumer.ProcessingToken.Returns(processingTokenSource.Token);
        ChannelIncarnation incarnation = new(consumer);
        TestOffset identifier = new();
        consumer.ProcessingToken.Returns(CancellationToken.None);

        incarnation.RequestStop(identifier);

        consumer.Received(1).RequestStop(Arg.Any<IBrokerMessageIdentifier?>(), Arg.Any<CancellationToken>());
        consumer.Received(1).RequestStop(identifier, processingTokenSource.Token);
        consumer.DidNotReceive().RequestReconnect(Arg.Any<CancellationToken>());

        // The consumer cancels the processing, if it accepts the request
        incarnation.IsStopRequested.ShouldBeFalse();
        processingTokenSource.Cancel();
        incarnation.IsStopRequested.ShouldBeTrue();
    }

    [Fact]
    public void RequestStop_ShouldForwardRequestWithSpecifiedProcessingToken()
    {
        using CancellationTokenSource processingTokenSource = new();
        RequestHandlingConsumer consumer = Substitute.For<RequestHandlingConsumer>();
        ChannelIncarnation incarnation = new(consumer, processingTokenSource.Token);

        incarnation.RequestStop();

        consumer.Received(1).RequestStop(null, processingTokenSource.Token);
        incarnation.IsStopRequested.ShouldBeFalse();
        processingTokenSource.Cancel();
        incarnation.IsStopRequested.ShouldBeTrue();
    }

    [Fact]
    public void RequestReconnect_ShouldForwardRequestWithOriginalProcessingToken()
    {
        using CancellationTokenSource processingTokenSource = new();
        RequestHandlingConsumer consumer = Substitute.For<RequestHandlingConsumer>();
        consumer.ProcessingToken.Returns(processingTokenSource.Token);
        ChannelIncarnation incarnation = new(consumer);
        consumer.ProcessingToken.Returns(CancellationToken.None);

        incarnation.RequestReconnect();

        consumer.Received(1).RequestReconnect(Arg.Any<CancellationToken>());
        consumer.Received(1).RequestReconnect(processingTokenSource.Token);
        consumer.DidNotReceive().RequestStop(Arg.Any<IBrokerMessageIdentifier?>(), Arg.Any<CancellationToken>());
        incarnation.IsStopRequested.ShouldBeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Request_ShouldThrow_WhenConsumerDoesNotHandleRequests(bool isReconnect)
    {
        ChannelIncarnation incarnation = new(Substitute.For<IConsumer>());

        Action act = isReconnect ? incarnation.RequestReconnect : () => incarnation.RequestStop(new TestOffset());

        act.ShouldThrow<NotSupportedException>().Message.ShouldContain("Consumer<TIdentifier>");
        incarnation.IsStopRequested.ShouldBeFalse();
    }

    [Fact]
    public void NotifyRepositioned_ShouldSetIsRepositionedWithoutEndingOrRequestingStop()
    {
        ChannelIncarnation incarnation = new(RequestHandlingConsumer.CreateSubstitute());
        incarnation.IsRepositioned.ShouldBeFalse();

        incarnation.NotifyRepositioned();

        incarnation.IsRepositioned.ShouldBeTrue();
        incarnation.IsEnding.ShouldBeFalse();
        incarnation.IsStopRequested.ShouldBeFalse();
    }

    [Fact]
    public void NotifyPartitionTakenAway_ShouldSetIsPartitionTakenAwayWithoutEndingOrRequestingStop()
    {
        ChannelIncarnation incarnation = new(RequestHandlingConsumer.CreateSubstitute());
        incarnation.IsPartitionTakenAway.ShouldBeFalse();

        incarnation.NotifyPartitionTakenAway();

        incarnation.IsPartitionTakenAway.ShouldBeTrue();
        incarnation.IsRepositioned.ShouldBeFalse();
        incarnation.IsEnding.ShouldBeFalse();
        incarnation.IsStopRequested.ShouldBeFalse();
    }

    [Fact]
    public async Task SubscribersToken_ShouldBeSetOnlyWithTokenSource()
    {
        using CancellationTokenSource subscribersTokenSource = new();
        ChannelIncarnation incarnation = new(RequestHandlingConsumer.CreateSubstitute(), CancellationToken.None, subscribersTokenSource);
        ChannelIncarnation incarnationWithoutSource = new(RequestHandlingConsumer.CreateSubstitute());

        await subscribersTokenSource.CancelAsync();

        incarnation.SubscribersToken.ShouldBe(subscribersTokenSource.Token);
        incarnation.IsStopRequested.ShouldBeFalse();
        incarnationWithoutSource.SubscribersToken.ShouldBeNull();
    }

    [Fact]
    public async Task IsEnding_ShouldReturnTrue_WhenReadCancellationTokenIsCanceled()
    {
        using CancellationTokenSource readCancellationTokenSource = new();
        ChannelIncarnation incarnation = new(RequestHandlingConsumer.CreateSubstitute())
        {
            ReadCancellationToken = readCancellationTokenSource.Token
        };
        incarnation.IsEnding.ShouldBeFalse();

        await readCancellationTokenSource.CancelAsync();

        incarnation.IsEnding.ShouldBeTrue();
        incarnation.IsStopRequested.ShouldBeFalse();
    }

    [Fact]
    public void CancelDelays_ShouldCancelTokenWithoutEnding()
    {
        ChannelIncarnation incarnation = new(RequestHandlingConsumer.CreateSubstitute());
        incarnation.DelaysCancellationToken.IsCancellationRequested.ShouldBeFalse();

        incarnation.CancelDelays();

        incarnation.DelaysCancellationToken.IsCancellationRequested.ShouldBeTrue();
        incarnation.IsEnding.ShouldBeFalse();
    }

    [Fact]
    public async Task Dead_ShouldCompleteBeforeReportingFirstUnexplainedMessage()
    {
        TaskCompletionSource<string> reported = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<Task> dead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool? isDead = null;
        IConsumer consumer = Substitute.For<IConsumer>();
        consumer.DisplayName.Returns("consumer1");
        ChannelIncarnation incarnation = new(
            consumer,
            CancellationToken.None,
            onCheckFailed: failure =>
            {
                isDead = dead.Task.Result.IsCompleted;
                reported.TrySetResult(failure);
            });
        dead.SetResult(incarnation.Dead);

        await incarnation.RunAsync(() =>
        {
            incarnation.Ledger.Add(new BrokerMessage(new TestOffset("test", "1")));
            incarnation.Ledger.Add(new BrokerMessage(new TestOffset("test", "2")));
            incarnation.Ledger.Add(new BrokerMessage(new TestOffset("test", "3")));
            incarnation.Ledger.Leave(new TestOffset("test", "1"), DeliveryOutcome.Stopped);

            return Task.CompletedTask;
        }).WaitAsync(Timeout);

        (await reported.Task.WaitAsync(Timeout)).ShouldBe(
            $"The message {new TestOffset("test", "2").ToVerboseLogString()}, and maybe others after it, was processed by consumer1 " +
            "without an outcome.");
        isDead.ShouldBe(true);
    }

    [Fact]
    public async Task Dead_ShouldReportFirstUnresolvedMessage_WhenNotReplayed()
    {
        TaskCompletionSource reported = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ConcurrentQueue<string> failures = new();
        List<Delivery> replayedDeliveries = [];
        IConsumer consumer = Substitute.For<IConsumer>();
        consumer.DisplayName.Returns("consumer1");
        ChannelIncarnation incarnation = new(
            consumer,
            CancellationToken.None,
            getReplayedDeliveries: () => replayedDeliveries,
            onCheckFailed: failure =>
            {
                failures.Enqueue(failure);
                reported.TrySetResult();
            });
        Delivery[] deliveries =
        [
            .. Enumerable.Range(1, 4).Select(number => incarnation.Ledger.Add(new BrokerMessage(new TestOffset("test", $"{number}"))))
        ];
        replayedDeliveries.Add(deliveries[1]);

        await incarnation.RunAsync(() =>
        {
            incarnation.Ledger.Leave(new TestOffset("test", "1"), DeliveryOutcome.Skipped);
            incarnation.Ledger.Leave(new TestOffset("test", "2"), DeliveryOutcome.Released);
            incarnation.Ledger.Leave(new TestOffset("test", "3"), DeliveryOutcome.Released);
            incarnation.Ledger.Leave(new TestOffset("test", "4"), DeliveryOutcome.Released);

            return Task.CompletedTask;
        }).WaitAsync(Timeout);

        await reported.Task.WaitAsync(Timeout);

        // Leaves a wrong report of the fourth message the time to be made
        await Task.Delay(50);

        failures.ShouldBe(
        [
            $"The message {new TestOffset("test", "3").ToVerboseLogString()}, and maybe others after it, is unresolved but isn't " +
            "processed again by consumer1."
        ]);
    }

    [Fact]
    public async Task Dead_ShouldCheckReplayBeforeCompleting()
    {
        TaskCompletionSource<Task> dead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool? isDead = null;
        ChannelIncarnation incarnation = new(
            Substitute.For<IConsumer>(),
            CancellationToken.None,
            getReplayedDeliveries: () =>
            {
                isDead = dead.Task.Result.IsCompleted;

                return [];
            });
        dead.SetResult(incarnation.Dead);

        await incarnation.RunAsync(() => Task.CompletedTask).WaitAsync(Timeout);
        await incarnation.Dead.WaitAsync(Timeout);

        // The next incarnation can resolve the same message once this one is dead
        isDead.ShouldBe(false);
    }

    [Fact]
    public async Task Dead_ShouldNotReportUnexplainedMessages_WhenOtherTaskIsStillPending()
    {
        int reportsCount = 0;
        ChannelIncarnation incarnation = new(Substitute.For<IConsumer>(), CancellationToken.None, onCheckFailed: _ => reportsCount++);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        incarnation.Ledger.Add(new BrokerMessage(new TestOffset("test", "1")));

        Task pendingTask = incarnation.RunAsync(() => release.Task);
        await incarnation.RunAsync(() => Task.CompletedTask).WaitAsync(Timeout);

        // E.g. the sequence that is still pending decides the outcome after the reader exited
        incarnation.Ledger.Leave(new TestOffset("test", "1"), DeliveryOutcome.RolledBack);
        release.SetResult();
        await pendingTask.WaitAsync(Timeout);
        await incarnation.Dead.WaitAsync(Timeout);

        reportsCount.ShouldBe(0);
    }

    [Fact]
    public async Task Dead_ShouldReadLedgerOnlyOnceLastTaskIsCompleted()
    {
        ChannelIncarnation incarnation = new(Substitute.For<IConsumer>());
        TaskCompletionSource releaseFirst = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseLast = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task firstTask = incarnation.RunAsync(() => releaseFirst.Task);
        Task lastTask = incarnation.RunAsync(() => releaseLast.Task);

        // Reading the ledger requires the lock: the first task must be untracked without it, since the last one can still report an outcome
        lock (GetGate(incarnation.Ledger))
        {
            releaseFirst.SetResult();
            SpinWait.SpinUntil(() => GetPendingTasksCount(incarnation) == 1, Timeout).ShouldBeTrue();
        }

        releaseLast.SetResult();
        await Task.WhenAll(firstTask, lastTask).WaitAsync(Timeout);
        await incarnation.Dead.WaitAsync(Timeout);
    }

    [Fact]
    public async Task Dead_ShouldComplete_WhenFailedChecksAreNotObserved()
    {
        ChannelIncarnation incarnation = new(Substitute.For<IConsumer>(), CancellationToken.None, getReplayedDeliveries: () => []);
        incarnation.Ledger.Add(new BrokerMessage(new TestOffset("test", "1")));

        await incarnation.RunAsync(() => Task.CompletedTask).WaitAsync(Timeout);

        await incarnation.Dead.WaitAsync(Timeout);
        incarnation.Ledger.GetUnexplained().Count.ShouldBe(1);
    }

    [Fact]
    public void Ledger_ShouldNotifyResolvedMessages()
    {
        List<BrokerMessage> resolvedMessages = [];
        ChannelIncarnation incarnation = new(Substitute.For<IConsumer>(), CancellationToken.None, onResolved: resolvedMessages.AddRange);
        BrokerMessage message = new(new TestOffset("test", "1"));
        incarnation.Ledger.Add(message);

        incarnation.Ledger.Skip([message.Identifier]);

        resolvedMessages.ShouldBe([message]);
    }

    private static IConsumer CreateConsumer()
    {
        IBrokerClient client = Substitute.For<IBrokerClient>();
        IConsumer consumer = Substitute.For<IConsumer>();
        consumer.Client.Returns(client);

        return consumer;
    }

    // Not by reflection, which is slow enough to hide a task tracked too late
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_pendingTasksCount")]
    private static extern ref int GetPendingTasksCount(ChannelIncarnation incarnation);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_gate")]
    private static extern ref System.Threading.Lock GetGate(DeliveryLedger ledger);
}
