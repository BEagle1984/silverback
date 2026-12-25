// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Shouldly;
using Silverback.Configuration;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Consuming.Transaction;
using Silverback.Messaging.Sequences;
using Silverback.Messaging.Sequences.Chunking;
using Silverback.Tests.Integration.TestTypes;
using Silverback.Tests.Logging;
using Silverback.Tests.Types;
using Silverback.Util;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Broker;

public class ConsumerChannelTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public void InstanceId_ShouldDistinguishChannelsWithSameId()
    {
        using ConsumerChannel<TestMessage> first = new(10, "test", Substitute.For<ISilverbackLogger>());
        using ConsumerChannel<TestMessage> second = new(10, "test", Substitute.For<ISilverbackLogger>());

        first.InstanceId.ShouldNotBe(Guid.Empty);
        second.InstanceId.ShouldNotBe(first.InstanceId);
        second.Id.ShouldBe(first.Id);
    }

    [Fact]
    public async Task StartReading_ShouldSetIncarnation()
    {
        using ConsumerChannel<TestMessage> channel = new(10, "test", Substitute.For<ISilverbackLogger>());
        ChannelIncarnation incarnation1 = CreateIncarnation();
        ChannelIncarnation incarnation2 = CreateIncarnation();

        channel.Incarnation.ShouldBeNull();
        channel.IsStopRequested.ShouldBeFalse();

        channel.StartReading(incarnation1).ShouldBeTrue();
        channel.StartReading(incarnation2).ShouldBeFalse();

        channel.Incarnation.ShouldBeSameAs(incarnation1);
        SequenceStore sequenceStore = channel.SequenceStore.ShouldBeOfType<SequenceStore>();
        sequenceStore.Incarnation.ShouldBeSameAs(incarnation1);
        sequenceStore.IsReadingCanceled.ShouldBeFalse();

        // The messages being processed must not start new sequences
        incarnation1.RequestStop();
        channel.IsStopRequested.ShouldBeTrue();
        sequenceStore.IsReadingCanceled.ShouldBeTrue();

        Task stopping = channel.StopReadingAsync();
        await channel.NotifyReadingStoppedAsync(false);
        await stopping.WaitAsync(Timeout);

        // The request of the previous incarnation doesn't affect the next one
        channel.StartReading(incarnation2).ShouldBeTrue();
        channel.Incarnation.ShouldBeSameAs(incarnation2);
        channel.IsStopRequested.ShouldBeFalse();
        incarnation1.IsEnding.ShouldBeTrue();
        incarnation2.IsEnding.ShouldBeFalse();
        incarnation2.ReadCancellationToken.ShouldBe(channel.ReadCancellationToken);
        sequenceStore.Incarnation.ShouldBeSameAs(incarnation2);
        sequenceStore.IsReadingCanceled.ShouldBeFalse();

        await channel.NotifyReadingStoppedAsync(false);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Invoked only by the calls awaited in the test")]
    public async Task NotifyReadingStoppedAsync_ShouldNotifyFailureBeforeReadingCanStartAgain(bool hasThrown, bool isStopRequested)
    {
        using NotifiedConsumerChannel channel = new();
        ChannelIncarnation incarnation = CreateIncarnation();
        channel.StartReading(incarnation).ShouldBeTrue();
        Task readTask = channel.ReadTask;
        List<(bool IsReading, bool IsReadCompleted)> notifications = [];
        channel.OnReadingInterruptedCallback = () => notifications.Add((!channel.StartReading(CreateIncarnation()), readTask.IsCompleted));

        if (isStopRequested)
            incarnation.RequestStop();

        // The reading can't start again after a stop request, until the stop cancels it
        Task stopping = channel.StopReadingAsync();
        await channel.NotifyReadingStoppedAsync(hasThrown);
        await stopping.WaitAsync(Timeout);

        if (hasThrown || isStopRequested)
            notifications.ShouldBe([(true, false)]);
        else
            notifications.ShouldBeEmpty();

        readTask.IsCompleted.ShouldBeTrue();
        channel.StartReading(CreateIncarnation()).ShouldBeTrue();
        await channel.NotifyReadingStoppedAsync(false);
    }

    [Fact]
    public async Task InstanceId_ShouldRemainUnchanged_WhenReadingRestartsWithoutReset()
    {
        using ConsumerChannel<TestMessage> channel = new(10, "test", Substitute.For<ISilverbackLogger>());
        Guid instanceId = channel.InstanceId;

        channel.StartReading(CreateIncarnation()).ShouldBeTrue();

        Task stop = channel.StopReadingAsync();
        await channel.NotifyReadingStoppedAsync(false);
        await stop;

        channel.StartReading(CreateIncarnation()).ShouldBeTrue();

        channel.InstanceId.ShouldBe(instanceId);

        await channel.NotifyReadingStoppedAsync(false);
    }

    [Fact]
    public async Task SequenceStore_ShouldRemainUnchanged_WhenReadingRestartsWithoutReset()
    {
        using ConsumerChannel<TestMessage> channel = new(10, "test", Substitute.For<ISilverbackLogger>());
        ISequenceStore sequenceStore = channel.SequenceStore;

        channel.StartReading(CreateIncarnation()).ShouldBeTrue();

        Task stop = channel.StopReadingAsync();
        await channel.NotifyReadingStoppedAsync(false);
        await stop;

        channel.StartReading(CreateIncarnation()).ShouldBeTrue();

        channel.SequenceStore.ShouldBeSameAs(sequenceStore);

        await channel.NotifyReadingStoppedAsync(false);
    }

    [Fact]
    public void Reset_ShouldReplaceInstanceId()
    {
        using ConsumerChannel<TestMessage> channel = new(10, "test", Substitute.For<ISilverbackLogger>());
        Guid instanceId = channel.InstanceId;

        channel.Reset();

        channel.InstanceId.ShouldNotBe(instanceId);
        channel.InstanceId.ShouldNotBe(Guid.Empty);
        channel.Id.ShouldBe("test");
    }

    [Fact]
    public void SequenceStore_ShouldReturnNewSequenceStore()
    {
        ConsumerChannel<TestMessage> channel1 = new(10, "test", Substitute.For<ISilverbackLogger>());
        ConsumerChannel<TestMessage> channel2 = new(10, "test", Substitute.For<ISilverbackLogger>());

        channel1.SequenceStore.ShouldBeOfType<SequenceStore>();
        channel2.SequenceStore.ShouldBeOfType<SequenceStore>();
        channel1.SequenceStore.ShouldNotBeSameAs(channel2.SequenceStore);
    }

    [Fact]
    public async Task WriteAsync_ReadAsync_ShouldWriteAndReadMessage()
    {
        ConsumerChannel<TestMessage> channel = new(10, "test", Substitute.For<ISilverbackLogger>());
        TestMessage testMessage = new();

        await channel.WriteAsync(testMessage);

        TestMessage readMessage = await channel.ReadAsync();
        readMessage.ShouldBeSameAs(testMessage);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The writer is awaited before the channel is disposed")]
    public async Task ReadAsync_ShouldPreserveWriteOrder_WhenBufferIsFull(int capacity)
    {
        using ConsumerChannel<int> channel = new(capacity, "test", Substitute.For<ISilverbackLogger>());
        Task<bool> writer = Task.Run(async () =>
        {
            bool allWritten = true;

            for (int value = 0; value < 120; value++)
            {
                allWritten &= await channel.WriteAsync(value);
            }

            return allWritten;
        });

        try
        {
            List<int> actual = [];

            for (int i = 0; i < 120; i++)
            {
                actual.Add(await channel.ReadAsync().AsTask().WaitAsync(Timeout));
            }

            (await writer.WaitAsync(Timeout)).ShouldBeTrue();
            actual.ShouldBe(Enumerable.Range(0, 120));
        }
        finally
        {
            // A failed assertion or read must not leave the writer running after the disposal
            channel.Complete();
            await writer.WaitAsync(Timeout);
        }
    }

    [Theory]
    [InlineData("complete")]
    [InlineData("reset")]
    [InlineData("cancel reading")]
    public async Task WriteAsync_ShouldReturnFalse_WhenClosedWhileWaitingForRoom(string scenario)
    {
        using ConsumerChannel<int> channel = new(1, "test", Substitute.For<ISilverbackLogger>());
        (await channel.WriteAsync(1)).ShouldBeTrue();
        Task<bool> pendingWrite = channel.WriteAsync(2).AsTask();
        pendingWrite.IsCompleted.ShouldBeFalse();

        switch (scenario)
        {
            case "complete":
                channel.Complete();
                break;
            case "reset":
                channel.Reset();
                break;
            case "cancel reading":
                channel.CancelReading();
                break;
        }

        (await pendingWrite.WaitAsync(Timeout)).ShouldBeFalse();
        (await channel.WriteAsync(3)).ShouldBe(scenario == "reset");

        // The messages buffered before the reset are consumed again
        if (scenario == "reset")
            (await channel.ReadAsync().AsTask().WaitAsync(Timeout)).ShouldBe(3);
    }

    [Fact]
    public async Task WriteAsync_ShouldWaitUntilThereIsRoom()
    {
        using ConsumerChannel<int> channel = new(1, "test", Substitute.For<ISilverbackLogger>());
        await channel.WriteAsync(1);
        Task<bool> pendingWrite = channel.WriteAsync(2).AsTask();
        pendingWrite.IsCompleted.ShouldBeFalse();

        (await channel.ReadAsync()).ShouldBe(1);

        (await pendingWrite.WaitAsync(Timeout)).ShouldBeTrue();
        (await channel.ReadAsync()).ShouldBe(2);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callback is released before the event is disposed")]
    public async Task CancelReading_ShouldCancelReaderWithoutRunningCallbacksOnCallingThread()
    {
        using ConsumerChannel<int> channel = new(1, "test", Substitute.For<ISilverbackLogger>());
        ChannelIncarnation incarnation = CreateIncarnation();
        channel.StartReading(incarnation).ShouldBeTrue();
        Task<int> pendingRead = channel.ReadAsync().AsTask();
        using ManualResetEventSlim releaseCallback = new();
        await using CancellationTokenRegistration registration = channel.ReadCancellationToken.Register(
            () => releaseCallback.Wait(Timeout, CancellationToken.None));

        // Returns without waiting for the callback
        await Task.Run(channel.CancelReading).WaitAsync(Timeout);

        channel.IsReadCanceled.ShouldBeTrue();
        incarnation.IsEnding.ShouldBeTrue();
        releaseCallback.IsSet.ShouldBeFalse();
        releaseCallback.Set();
        await Should.ThrowAsync<Exception>(pendingRead.WaitAsync(Timeout));

        // Can be repeated
        channel.CancelReading();
        await channel.NotifyReadingStoppedAsync(false).WaitAsync(Timeout);
    }

    [Fact]
    public void Reset_ShouldCreateNewSequenceStore()
    {
        ConsumerChannel<TestMessage> channel = new(10, "test", Substitute.For<ISilverbackLogger>());
        ISequenceStore sequenceStore = channel.SequenceStore;

        channel.Reset();

        channel.SequenceStore.ShouldNotBeSameAs(sequenceStore);
    }

    [Fact]
    public async Task Reset_ShouldResetChannel()
    {
        ConsumerChannel<TestMessage> channel = new(10, "test", Substitute.For<ISilverbackLogger>());
        await channel.WriteAsync(new TestMessage());

        channel.Reset();

        TestMessage secondMessage = new();
        await channel.WriteAsync(secondMessage);
        TestMessage readMessage = await channel.ReadAsync();
        readMessage.ShouldBeSameAs(secondMessage);
    }

    [Fact]
    public async Task ReadAsync_ShouldWakeUp_WhenMessageArrivesAfterReadStarted()
    {
        using ConsumerChannel<TestMessage> channel = new(1, "test", Substitute.For<ISilverbackLogger>());
        TestMessage message = new();
        Task<TestMessage> pendingRead = channel.ReadAsync().AsTask();

        await channel.WriteAsync(message);

        try
        {
            (await pendingRead.WaitAsync(TimeSpan.FromSeconds(2))).ShouldBeSameAs(message);
        }
        finally
        {
            await channel.StopReadingAsync();
        }
    }

    [Fact]
    public async Task ReadAsync_ShouldCancel_WhenStoppedWhileWaiting()
    {
        using ConsumerChannel<TestMessage> channel = new(1, "test", Substitute.For<ISilverbackLogger>());
        Task<TestMessage> pendingRead = channel.ReadAsync().AsTask();

        await channel.StopReadingAsync();

        await Should.ThrowAsync<OperationCanceledException>(async () =>
            await pendingRead.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadAsync_ShouldThrow_WhenChannelClosedWhileWaiting(bool reset)
    {
        using ConsumerChannel<TestMessage> channel = new(1, "test", Substitute.For<ISilverbackLogger>());
        Task<TestMessage> pendingRead = channel.ReadAsync().AsTask();

        if (reset)
            channel.Reset();
        else
            channel.Complete();

        try
        {
            await Should.ThrowAsync<ChannelClosedException>(async () =>
                await pendingRead.WaitAsync(TimeSpan.FromSeconds(2)));
        }
        finally
        {
            await channel.StopReadingAsync();
        }
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The stop completes before the disposal")]
    public async Task StopReadingAsync_ShouldNotThrow_WhenSequenceIsAddedWhileAwaitingProcessing()
    {
        using ConsumerChannel<TestMessage> channel = new(10, "test", Substitute.For<ISilverbackLogger>());
        ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(sequenceStore: channel.SequenceStore);

        // Simulate the consume loop adding a sequence while the stop is awaiting the processing of the pending ones
        for (int i = 0; i < 10; i++)
        {
            ISequence sequence = Substitute.For<ISequence>();
            sequence.SequenceId.Returns($"sequence-{i}");
            sequence.Context.Returns(_ =>
            {
                ISequence addedSequence = Substitute.For<ISequence>();
                addedSequence.SequenceId.Returns(Guid.NewGuid().ToString());
                channel.SequenceStore.AddAsync(addedSequence).SafeWait();
                return context;
            });
            await channel.SequenceStore.AddAsync(sequence);
        }

        channel.StartReading(CreateIncarnation()).ShouldBeTrue();

        Task stop = channel.StopReadingAsync();
        await channel.NotifyReadingStoppedAsync(false);

        await stop.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task StopReadingAsync_ShouldAwaitSequenceAddedAfterAwaitingStoredSequences()
    {
        using ConsumerChannel<TestMessage> channel = new(10, "test", Substitute.For<ISilverbackLogger>());
        TaskCompletionSource<bool> lateProcessing = NewSignal();
        TaskCompletionSource<bool> lateAborting = NewSignal();
        ISequence lateSequence = CreatePendingSequence(channel, "late", lateProcessing.Task, () => lateAborting.TrySetResult(true));
        TaskCompletionSource<bool> lateAdded = NewSignal();
        await channel.SequenceStore.AddAsync(CreateSequenceAddingSequenceWhenAwaited(channel, lateSequence, lateAdded));

        channel.StartReading(CreateIncarnation()).ShouldBeTrue();

        try
        {
            // Simulate the read loop starting a new sequence (e.g., a batch) while the stop awaits the stored ones
            Task stop = channel.StopReadingAsync();
            await lateAdded.Task.WaitAsync(Timeout);

            // Simulate the read loop exiting
            Task notify = channel.NotifyReadingStoppedAsync(false);
            await lateAborting.Task.WaitAsync(Timeout);

            stop.IsCompleted.ShouldBeFalse();
            channel.ReadTask.IsCompleted.ShouldBeFalse();

            lateProcessing.TrySetResult(true);
            await notify.WaitAsync(Timeout);
            await stop.WaitAsync(Timeout);
        }
        finally
        {
            // Disposing the channel awaits the processing of the stored sequences
            lateProcessing.TrySetResult(true);
        }
    }

    [Fact]
    public async Task NotifyReadingStoppedAsync_ShouldCompleteReadTaskAfterAbortingSequences_WhenReadingHasThrown()
    {
        using ConsumerChannel<TestMessage> channel = new(10, "test", Substitute.For<ISilverbackLogger>());
        TaskCompletionSource<bool> processing = NewSignal();
        TaskCompletionSource<bool> aborting = NewSignal();
        await channel.SequenceStore.AddAsync(CreatePendingSequence(channel, "pending", processing.Task, () => aborting.TrySetResult(true)));

        channel.StartReading(CreateIncarnation()).ShouldBeTrue();

        try
        {
            Task notify = channel.NotifyReadingStoppedAsync(true);
            await aborting.Task.WaitAsync(Timeout);

            channel.ReadTask.IsCompleted.ShouldBeFalse();

            processing.TrySetResult(true);
            await notify.WaitAsync(Timeout);
            await channel.ReadTask.WaitAsync(Timeout);

            // Then the read loop disconnects the client, which stops the channel
            await channel.StopReadingAsync().WaitAsync(Timeout);
        }
        finally
        {
            processing.TrySetResult(true);
        }
    }

    [Fact]
    public async Task NotifyReadingStoppedAsync_ShouldNotAbortSequencesNorCompleteReadTask_WhenNotReading()
    {
        using ConsumerChannel<TestMessage> channel = new(10, "test", Substitute.For<ISilverbackLogger>());
        bool isAborted = false;
        await channel.SequenceStore.AddAsync(CreatePendingSequence(channel, "pending", Task.CompletedTask, () => isAborted = true));

        await channel.NotifyReadingStoppedAsync(false).WaitAsync(Timeout);

        isAborted.ShouldBeFalse();
        channel.ReadTask.IsCompleted.ShouldBeFalse();
    }

    [Fact]
    public void Dispose_ShouldNotThrow_WhenAlreadyDisposed()
    {
        ConsumerChannel<TestMessage> channel = new(10, "test", Substitute.For<ISilverbackLogger>());
        channel.Dispose();

        Should.NotThrow(channel.Dispose);
    }

    [Fact]
    public async Task StopReadingAsync_ShouldComplete_WhenStoredSequenceIsProcessedOnlyAfterBeingAborted()
    {
        using ConsumerChannel<TestMessage> channel = new(10, "test", Substitute.For<ISilverbackLogger>());
        TaskCompletionSource<bool> processing = NewSignal();

        // Like a batch waiting for further messages, which completes only when the read loop aborts it
        await channel.SequenceStore.AddAsync(
            CreatePendingSequence(channel, "pending", processing.Task, () => processing.TrySetResult(true)));

        channel.StartReading(CreateIncarnation()).ShouldBeTrue();

        try
        {
            Task stop = channel.StopReadingAsync();
            await channel.NotifyReadingStoppedAsync(false).WaitAsync(Timeout);
            await stop.WaitAsync(Timeout);

            processing.Task.IsCompleted.ShouldBeTrue();
        }
        finally
        {
            processing.TrySetResult(true);
        }
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The sequence is aborted before the disposal")]
    public async Task NotifyReadingStoppedAsync_ShouldComplete_WhenAbortedSequenceStopsReadingWithoutWaiting()
    {
        using ConsumerChannel<TestMessage> channel = new(10, "test", Substitute.For<ISilverbackLogger>());
        TaskCompletionSource<bool> processing = NewSignal();
        Task? nestedStop = null;

        // Like an error policy stopping the consumer without waiting (ConsumerTransactionManager.RollbackAsync with stopConsuming)
        await channel.SequenceStore.AddAsync(
            CreatePendingSequence(
                channel,
                "pending",
                processing.Task,
                () =>
                {
                    nestedStop = channel.StopReadingAsync();
                    processing.TrySetResult(true);
                }));

        channel.StartReading(CreateIncarnation()).ShouldBeTrue();

        try
        {
            Task stop = channel.StopReadingAsync();
            await channel.NotifyReadingStoppedAsync(false).WaitAsync(Timeout);
            await stop.WaitAsync(Timeout);

            await nestedStop.ShouldNotBeNull().WaitAsync(Timeout);
        }
        finally
        {
            processing.TrySetResult(true);
        }
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The restart completes before the disposal")]
    public async Task NotifyReadingStoppedAsync_ShouldAllowRestartFromReadTaskContinuation_AfterAbortingSequences()
    {
        using ConsumerChannel<TestMessage> channel = new(10, "test", Substitute.For<ISilverbackLogger>());
        TaskCompletionSource<bool> processing = NewSignal();
        TaskCompletionSource<bool> aborting = NewSignal();
        await channel.SequenceStore.AddAsync(CreatePendingSequence(channel, "pending", processing.Task, () => aborting.TrySetResult(true)));

        channel.StartReading(CreateIncarnation()).ShouldBeTrue();

        try
        {
            // Like the ConsumerChannelsManager deferring the restart of a channel until its read task completes
            Task<bool> restart = channel.ReadTask.ContinueWith(
                _ => channel.StartReading(CreateIncarnation()),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            Task notify = channel.NotifyReadingStoppedAsync(false);
            await aborting.Task.WaitAsync(Timeout);

            restart.IsCompleted.ShouldBeFalse();
            channel.StartReading(CreateIncarnation()).ShouldBeFalse();

            processing.TrySetResult(true);
            await notify.WaitAsync(Timeout);

            (await restart.WaitAsync(Timeout)).ShouldBeTrue();
            channel.ReadTask.IsCompleted.ShouldBeFalse();

            await channel.NotifyReadingStoppedAsync(false).WaitAsync(Timeout);
            await channel.ReadTask.WaitAsync(Timeout);
        }
        finally
        {
            processing.TrySetResult(true);
        }
    }

    // The reader never starts the next message once the incarnation is ending, or it could commit the message following a canceled one
    [Fact]
    public async Task StopReadingAsync_ShouldEndIncarnationAndCancelReadingAtOnce()
    {
        using ConsumerChannel<TestMessage> channel = new(10, "test", Substitute.For<ISilverbackLogger>());
        ChannelIncarnation incarnation = CreateIncarnation();
        channel.StartReading(incarnation).ShouldBeTrue();
        incarnation.IsEnding.ShouldBeFalse();
        incarnation.ReadCancellationToken.ShouldBe(channel.ReadCancellationToken);
        TaskCompletionSource<bool> endingWhenCanceled = NewSignal();
        await using CancellationTokenRegistration registration = channel.ReadCancellationToken.Register(
            () => endingWhenCanceled.TrySetResult(incarnation.IsEnding));

        Task stop = channel.StopReadingAsync();
        (await endingWhenCanceled.Task.WaitAsync(Timeout)).ShouldBeTrue();

        await channel.NotifyReadingStoppedAsync(false).WaitAsync(Timeout);
        await stop.WaitAsync(Timeout);
    }

    [Fact]
    public async Task NotifyReadingStoppedAsync_ShouldEndIncarnationBeforeAbortingSequences_WhenReaderExitedOnItsOwn()
    {
        using ConsumerChannel<TestMessage> channel = new(10, "test", Substitute.For<ISilverbackLogger>());
        ChannelIncarnation incarnation = CreateIncarnation();
        bool? isEndingWhenAborted = null;
        await channel.SequenceStore.AddAsync(
            CreatePendingSequence(channel, "pending", Task.CompletedTask, () => isEndingWhenAborted = incarnation.IsEnding));
        channel.StartReading(incarnation).ShouldBeTrue();

        await channel.NotifyReadingStoppedAsync(true).WaitAsync(Timeout);

        isEndingWhenAborted.ShouldBe(true);
    }

    [Fact]
    public async Task ReadAsync_ShouldReturnMessage_WhenReceivedWhileChunkedMessageIsIncomplete()
    {
        using ConsumerChannel<TestMessage> channel = new(1, "test", Substitute.For<ISilverbackLogger>());
        ChannelIncarnation incarnation = CreateIncarnation();
        channel.StartReading(incarnation).ShouldBeTrue();
        FakeTimeProvider timeProvider = new();
        BufferedChunkedMessage message = AddChunkedMessage(incarnation, timeProvider);
        Task<TestMessage> readTask = channel.ReadAsync().AsTask();
        timeProvider.Advance(TimeSpan.FromMinutes(20));
        TestMessage writtenMessage = new();
        await channel.WriteAsync(writtenMessage);

        (await readTask.WaitAsync(Timeout)).ShouldBeSameAs(writtenMessage);
        message.RemainingTime.ShouldBe(TimeSpan.FromMinutes(10));
        incarnation.ChunkedMessages.IsEmpty.ShouldBeFalse();
    }

    [Fact]
    public async Task ReadAsync_ShouldSkipChunkedMessageAndKeepReading_WhenTimeoutElapsesWhileWaiting()
    {
        using ConsumerChannel<TestMessage> channel = new(1, "test", Substitute.For<ISilverbackLogger>());
        ChannelIncarnation incarnation = CreateIncarnation();
        channel.StartReading(incarnation).ShouldBeTrue();
        FakeTimeProvider timeProvider = new();
        BufferedChunkedMessage message = AddChunkedMessage(incarnation, timeProvider);
        TaskCompletionSource<bool> skippedSignal = NewSignal();
        message.Context.TransactionManager.RollbackAsync(null, true).Returns(_ =>
        {
            skippedSignal.SetResult(true);
            return Task.FromResult(true);
        });

        Task<TestMessage> readTask = channel.ReadAsync().AsTask();
        timeProvider.Advance(TimeSpan.FromMinutes(30));

        await skippedSignal.Task.WaitAsync(Timeout);
        readTask.IsCompleted.ShouldBeFalse();
        TestMessage writtenMessage = new();
        await channel.WriteAsync(writtenMessage);
        (await readTask.WaitAsync(Timeout)).ShouldBeSameAs(writtenMessage);
        incarnation.ChunkedMessages.IsEmpty.ShouldBeTrue();
    }

    [Fact]
    public async Task ReadAsync_ShouldReturnWaitingMessage_BeforeSkippingTimedOutChunkedMessage()
    {
        using ConsumerChannel<TestMessage> channel = new(1, "test", Substitute.For<ISilverbackLogger>());
        ChannelIncarnation incarnation = CreateIncarnation();
        channel.StartReading(incarnation).ShouldBeTrue();
        BufferedChunkedMessage message = AddChunkedMessage(incarnation, new FakeTimeProvider());
        message.ReduceRemainingTime(message.RemainingTime);
        TestMessage writtenMessage = new();
        await channel.WriteAsync(writtenMessage);

        TestMessage readMessage = await channel.ReadAsync().AsTask().WaitAsync(Timeout);

        // It could be the awaited chunk
        readMessage.ShouldBeSameAs(writtenMessage);
        incarnation.ChunkedMessages.IsEmpty.ShouldBeFalse();
    }

    [Fact]
    public async Task ReadAsync_ShouldThrowWithoutSkippingChunkedMessage_WhenStopIsRequested()
    {
        using ConsumerChannel<TestMessage> channel = new(1, "test", Substitute.For<ISilverbackLogger>());
        ChannelIncarnation incarnation = CreateIncarnation();
        channel.StartReading(incarnation).ShouldBeTrue();
        BufferedChunkedMessage message = AddChunkedMessage(incarnation, new FakeTimeProvider());
        message.ReduceRemainingTime(message.RemainingTime);
        incarnation.RequestStop();

        await Should.ThrowAsync<OperationCanceledException>(() => channel.ReadAsync().AsTask().WaitAsync(Timeout));

        message.Context.TransactionManager.ReceivedCalls().ShouldBeEmpty();
        incarnation.ChunkedMessages.IsEmpty.ShouldBeFalse();
    }

    [Fact]
    public async Task ReadAsync_ShouldCancel_WhenStoppedWhileChunkedMessageIsIncomplete()
    {
        using ConsumerChannel<TestMessage> channel = new(1, "test", Substitute.For<ISilverbackLogger>());
        ChannelIncarnation incarnation = CreateIncarnation();
        channel.StartReading(incarnation).ShouldBeTrue();
        BufferedChunkedMessage message = AddChunkedMessage(incarnation, new FakeTimeProvider());
        Task<TestMessage> readTask = channel.ReadAsync().AsTask();

        Task stop = channel.StopReadingAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => readTask.WaitAsync(Timeout));
        message.Context.TransactionManager.ReceivedCalls().ShouldBeEmpty();
        await channel.NotifyReadingStoppedAsync(false).WaitAsync(Timeout);
        await stop.WaitAsync(Timeout);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Invoked before the channel is disposed")]
    public async Task NotifyReadingStoppedAsync_ShouldAbortChunkedMessagesBeforeReadingCanStartAgain(bool hasThrown)
    {
        using NotifiedConsumerChannel channel = new();
        ChannelIncarnation incarnation = CreateIncarnation();
        channel.StartReading(incarnation).ShouldBeTrue();
        BufferedChunkedMessage message = AddChunkedMessage(incarnation, new FakeTimeProvider());
        List<string> calls = [];
        message.Context.TransactionManager.RollbackAsync(null, false, false, false).Returns(_ =>
        {
            calls.Add($"aborted, reading: {!channel.StartReading(CreateIncarnation())}");
            return Task.FromResult(true);
        });
        channel.OnReadingEndedCallback = () => calls.Add($"ended, reading: {!channel.StartReading(CreateIncarnation())}");

        await channel.NotifyReadingStoppedAsync(hasThrown).WaitAsync(Timeout);

        calls.ShouldBe(["aborted, reading: True", "ended, reading: True"]);
        incarnation.ChunkedMessages.IsEmpty.ShouldBeTrue();
    }

    private static BufferedChunkedMessage AddChunkedMessage(ChannelIncarnation incarnation, TimeProvider timeProvider)
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services =>
            services
                .AddSingleton(Substitute.For<IHostApplicationLifetime>())
                .AddSingleton(timeProvider)
                .AddFakeLogger()
                .AddSilverback()
                .WithConnectionToMessageBroker());

        ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(
            serviceProvider: serviceProvider,
            transactionManager: Substitute.For<IConsumerTransactionManager>(),
            consumer: RequestHandlingConsumer.CreateSubstitute<ChunkAssemblingConsumer>());

        BufferedChunkedMessage message = new(new ChunkedMessageKey("topic", "key"), 2, context, Substitute.For<ISilverbackLogger>());
        incarnation.ChunkedMessages.Add(message);

        return message;
    }

    private static TaskCompletionSource<bool> NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static ISequence CreatePendingSequence(
        ConsumerChannel<TestMessage> channel,
        string sequenceId,
        Task processingTask,
        Action onConsumerAborted)
    {
        ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(sequenceStore: channel.SequenceStore);
        context.ProcessingTask = processingTask;

        ISequence sequence = Substitute.For<ISequence>();
        sequence.SequenceId.Returns(sequenceId);
        sequence.IsPending.Returns(true);
        sequence.Context.Returns(context);
        sequence.AbortAsync(SequenceAbortReason.ConsumerAborted, Arg.Any<Exception?>()).Returns(_ =>
        {
            onConsumerAborted.Invoke();

            return Task.CompletedTask;
        });

        return sequence;
    }

    private static ISequence CreateSequenceAddingSequenceWhenAwaited(
        ConsumerChannel<TestMessage> channel,
        ISequence sequenceToAdd,
        TaskCompletionSource<bool> addedSignal)
    {
        ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(sequenceStore: channel.SequenceStore);
        int added = 0;

        ISequence sequence = Substitute.For<ISequence>();
        sequence.SequenceId.Returns("stored");
        sequence.Context.Returns(_ =>
        {
            if (Interlocked.Exchange(ref added, 1) == 0)
            {
                channel.SequenceStore.AddAsync(sequenceToAdd).SafeWait();
                addedSignal.TrySetResult(true);
            }

            return context;
        });

        return sequence;
    }

    private static ChannelIncarnation CreateIncarnation() => new(RequestHandlingConsumer.CreateSubstitute());

    private record TestMessage;

    private sealed class NotifiedConsumerChannel : ConsumerChannel<TestMessage>
    {
        public NotifiedConsumerChannel()
            : base(10, "test", Substitute.For<ISilverbackLogger>())
        {
        }

        public Action? OnReadingInterruptedCallback { get; set; }

        public Action? OnReadingEndedCallback { get; set; }

        protected override void OnReadingEnded() => OnReadingEndedCallback?.Invoke();

        protected override void OnReadingInterrupted() => OnReadingInterruptedCallback?.Invoke();
    }
}
