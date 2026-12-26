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
    public void StartReading_ShouldSetIncarnation()
    {
        using ConsumerChannel<TestMessage> channel = new(10, "test", Substitute.For<ISilverbackLogger>());
        ChannelIncarnation incarnation = CreateIncarnation();

        channel.Incarnation.ShouldBeNull();
        channel.IsStopRequested.ShouldBeFalse();
        channel.IsReadingStopping.ShouldBeFalse();

        channel.StartReading(incarnation);

        channel.Incarnation.ShouldBeSameAs(incarnation);
        incarnation.ReadCancellationToken.ShouldBe(channel.ReadCancellationToken);
        SequenceStore sequenceStore = channel.SequenceStore.ShouldBeOfType<SequenceStore>();
        sequenceStore.Incarnation.ShouldBeSameAs(incarnation);
        sequenceStore.IsReadingCanceled.ShouldBeFalse();

        // The messages being processed must not start new sequences
        incarnation.RequestStop();

        channel.IsStopRequested.ShouldBeTrue();
        channel.IsReadCanceled.ShouldBeFalse();
        channel.IsReadingStopping.ShouldBeTrue();
        sequenceStore.IsReadingCanceled.ShouldBeTrue();
    }

    [Fact]
    public void StartReading_ShouldNotShareStateWithPreviousIncarnation()
    {
        using ConsumerChannel<TestMessage> channel = new(10, "test", Substitute.For<ISilverbackLogger>());
        ChannelIncarnation incarnation1 = CreateIncarnation();
        ChannelIncarnation incarnation2 = CreateIncarnation();
        Guid instanceId = channel.InstanceId;

        channel.StartReading(incarnation1);
        SequenceStore sequenceStore1 = channel.SequenceStore.ShouldBeOfType<SequenceStore>();
        incarnation1.RequestStop();
        channel.CancelReading();

        channel.StartReading(incarnation2);

        channel.Incarnation.ShouldBeSameAs(incarnation2);
        channel.InstanceId.ShouldBe(instanceId);
        channel.IsReadingStopping.ShouldBeFalse();
        incarnation1.IsEnding.ShouldBeTrue();
        incarnation2.IsEnding.ShouldBeFalse();
        incarnation2.ReadCancellationToken.ShouldBe(channel.ReadCancellationToken);

        // The late work of the previous incarnation must not affect the sequences of the next one
        SequenceStore sequenceStore2 = channel.SequenceStore.ShouldBeOfType<SequenceStore>();
        sequenceStore2.ShouldNotBeSameAs(sequenceStore1);
        sequenceStore2.Incarnation.ShouldBeSameAs(incarnation2);
        sequenceStore2.IsReadingCanceled.ShouldBeFalse();
        sequenceStore1.Incarnation.ShouldBeSameAs(incarnation1);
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
        }

        (await pendingWrite.WaitAsync(Timeout)).ShouldBeFalse();
        (await channel.WriteAsync(3)).ShouldBe(scenario == "reset");

        // The messages buffered before the reset are consumed again
        if (scenario == "reset")
            (await channel.ReadAsync().AsTask().WaitAsync(Timeout)).ShouldBe(3);
    }

    // The channel can outlive the incarnation: the next one reads the message
    [Fact]
    public async Task WriteAsync_ShouldKeepWaitingForRoom_WhenReadingIsCanceled()
    {
        using ConsumerChannel<int> channel = new(1, "test", Substitute.For<ISilverbackLogger>());
        channel.StartReading(CreateIncarnation());
        await channel.WriteAsync(1);
        Task<bool> pendingWrite = channel.WriteAsync(2).AsTask();

        channel.CancelReading();

        pendingWrite.IsCompleted.ShouldBeFalse();

        channel.StartReading(CreateIncarnation());
        (await channel.ReadAsync().AsTask().WaitAsync(Timeout)).ShouldBe(1);
        (await pendingWrite.WaitAsync(Timeout)).ShouldBeTrue();
        (await channel.ReadAsync().AsTask().WaitAsync(Timeout)).ShouldBe(2);
    }

    [Fact]
    public async Task ReopenIfCompleted_ShouldAllowWritingAgainAndKeepUnreadMessages_WhenCompleted()
    {
        using ConsumerChannel<int> channel = new(3, "test", Substitute.For<ISilverbackLogger>());

        foreach (int value in new[] { 1, 2, 3 })
        {
            await channel.WriteAsync(value);
        }

        channel.Complete();
        channel.ReopenIfCompleted();

        (await channel.ReadAsync()).ShouldBe(1);
        (await channel.WriteAsync(4)).ShouldBeTrue();
        (await channel.ReadAsync()).ShouldBe(2);
        (await channel.ReadAsync()).ShouldBe(3);
        (await channel.ReadAsync()).ShouldBe(4);

        // Can be completed again
        channel.Complete();
        (await channel.WriteAsync(5)).ShouldBeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReopenIfCompleted_ShouldDoNothing_WhenNotCompleted(bool isReset)
    {
        using ConsumerChannel<int> channel = new(1, "test", Substitute.For<ISilverbackLogger>());

        if (isReset)
        {
            channel.Complete();
            channel.Reset();
        }

        await channel.WriteAsync(1);
        Task<bool> pendingWrite = channel.WriteAsync(2).AsTask();

        channel.ReopenIfCompleted();

        // The writer isn't released
        pendingWrite.IsCompleted.ShouldBeFalse();
        (await channel.ReadAsync()).ShouldBe(1);
        (await pendingWrite.WaitAsync(Timeout)).ShouldBeTrue();
        (await channel.ReadAsync()).ShouldBe(2);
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
        channel.StartReading(incarnation);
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
        await Should.ThrowAsync<OperationCanceledException>(pendingRead.WaitAsync(Timeout));

        // Can be repeated
        Should.NotThrow(channel.CancelReading);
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
            channel.CancelReading();
        }
    }

    [Fact]
    public async Task ReadAsync_ShouldCancel_WhenReadingIsCanceledWhileWaiting()
    {
        using ConsumerChannel<TestMessage> channel = new(1, "test", Substitute.For<ISilverbackLogger>());
        Task<TestMessage> pendingRead = channel.ReadAsync().AsTask();

        channel.CancelReading();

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
            channel.CancelReading();
        }
    }

    [Fact]
    public async Task AbortPendingAsync_ShouldAbortSequencesAndAwaitTheirProcessing()
    {
        using ConsumerChannel<TestMessage> channel = new(10, "test", Substitute.For<ISilverbackLogger>());
        channel.StartReading(CreateIncarnation());
        TaskCompletionSource<bool> processing = NewSignal();
        TaskCompletionSource<bool> aborting = NewSignal();
        await channel.SequenceStore.AddAsync(CreatePendingSequence(channel, processing.Task, () => aborting.TrySetResult(true)));

        try
        {
            Task abort = channel.AbortPendingAsync();
            await aborting.Task.WaitAsync(Timeout);

            abort.IsCompleted.ShouldBeFalse();

            processing.TrySetResult(true);
            await abort.WaitAsync(Timeout);
        }
        finally
        {
            // Disposing the channel awaits the processing of the stored sequences
            processing.TrySetResult(true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AbortPendingAsync_ShouldAbortChunkedMessagesAfterSequences(bool isSequenceAbortFailing)
    {
        using ConsumerChannel<TestMessage> channel = new(10, "test", Substitute.For<ISilverbackLogger>());
        ChannelIncarnation incarnation = CreateIncarnation();
        channel.StartReading(incarnation);
        List<string> calls = [];
        await channel.SequenceStore.AddAsync(
            CreatePendingSequence(
                channel,
                Task.CompletedTask,
                () =>
                {
                    calls.Add("sequence");

                    if (isSequenceAbortFailing)
                        throw new InvalidOperationException("test");
                }));
        BufferedChunkedMessage message = AddChunkedMessage(incarnation, new FakeTimeProvider());
        message.Context.TransactionManager.RollbackAsync(null, false, false, false).Returns(_ =>
        {
            calls.Add("chunked message");

            return Task.FromResult(true);
        });

        Task abort = channel.AbortPendingAsync();

        if (isSequenceAbortFailing)
            await Should.ThrowAsync<Exception>(abort.WaitAsync(Timeout));
        else
            await abort.WaitAsync(Timeout);

        calls.ShouldBe(["sequence", "chunked message"]);
        incarnation.ChunkedMessages.IsEmpty.ShouldBeTrue();
    }

    [Fact]
    public void Dispose_ShouldNotThrow_WhenAlreadyDisposed()
    {
        ConsumerChannel<TestMessage> channel = new(10, "test", Substitute.For<ISilverbackLogger>());
        channel.Dispose();

        Should.NotThrow(channel.Dispose);
    }

    [Fact]
    public async Task ReadAsync_ShouldReturnMessage_WhenReceivedWhileChunkedMessageIsIncomplete()
    {
        using ConsumerChannel<TestMessage> channel = new(1, "test", Substitute.For<ISilverbackLogger>());
        ChannelIncarnation incarnation = CreateIncarnation();
        channel.StartReading(incarnation);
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
        channel.StartReading(incarnation);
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
        channel.StartReading(incarnation);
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
        channel.StartReading(incarnation);
        BufferedChunkedMessage message = AddChunkedMessage(incarnation, new FakeTimeProvider());
        message.ReduceRemainingTime(message.RemainingTime);
        incarnation.RequestStop();

        await Should.ThrowAsync<OperationCanceledException>(() => channel.ReadAsync().AsTask().WaitAsync(Timeout));

        message.Context.TransactionManager.ReceivedCalls().ShouldBeEmpty();
        incarnation.ChunkedMessages.IsEmpty.ShouldBeFalse();
    }

    [Fact]
    public async Task ReadAsync_ShouldCancel_WhenReadingIsCanceledWhileChunkedMessageIsIncomplete()
    {
        using ConsumerChannel<TestMessage> channel = new(1, "test", Substitute.For<ISilverbackLogger>());
        ChannelIncarnation incarnation = CreateIncarnation();
        channel.StartReading(incarnation);
        BufferedChunkedMessage message = AddChunkedMessage(incarnation, new FakeTimeProvider());
        Task<TestMessage> readTask = channel.ReadAsync().AsTask();

        channel.CancelReading();

        await Should.ThrowAsync<OperationCanceledException>(() => readTask.WaitAsync(Timeout));
        message.Context.TransactionManager.ReceivedCalls().ShouldBeEmpty();
        incarnation.ChunkedMessages.IsEmpty.ShouldBeFalse();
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
        Task processingTask,
        Action onConsumerAborted)
    {
        ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(sequenceStore: channel.SequenceStore);
        context.ProcessingTask = processingTask;

        ISequence sequence = Substitute.For<ISequence>();
        sequence.SequenceId.Returns("pending");
        sequence.IsPending.Returns(true);
        sequence.Context.Returns(context);
        sequence.AbortAsync(SequenceAbortReason.ConsumerAborted, Arg.Any<Exception?>()).Returns(_ =>
        {
            onConsumerAborted.Invoke();

            return Task.CompletedTask;
        });

        return sequence;
    }

    private static ChannelIncarnation CreateIncarnation() => new(RequestHandlingConsumer.CreateSubstitute());

    private record TestMessage;
}
