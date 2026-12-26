// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using NSubstitute;
using Shouldly;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Tests.Types;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Broker;

public class ConsumerChannelsManagerTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task StartReading_ShouldRequestStopThenEndChannelThenAbortPending_WhenReadingThrows()
    {
        using CancellationTokenSource processingTokenSource = new();
        CancellationToken processingToken = processingTokenSource.Token;
        RequestHandlingConsumer consumer = RequestHandlingConsumer.CreateSubstitute();
        using ConsumerChannel<int> innerChannel = new(10, "test", Substitute.For<ISilverbackLogger>());
        RecordingChannel channel = new(innerChannel);
        consumer.When(substitute => substitute.RequestStop(Arg.Any<IBrokerMessageIdentifier?>(), Arg.Any<CancellationToken>()))
            .Do(callInfo => channel.Events.Enqueue($"stop requested: {callInfo.ArgAt<CancellationToken>(1) == processingToken}"));
        using TestConsumerChannelsManager manager = new(consumer, channel, _ => throw new InvalidOperationException("test"));
        ChannelIncarnation incarnation = new(consumer, processingToken);

        manager.StartReading(incarnation);

        // The stop isn't awaited
        await incarnation.Dead.WaitAsync(Timeout);
        channel.Events.ShouldBe(["stop requested: True", "ended", "aborted"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StartReading_ShouldEndChannelWithoutRequestingStop_WhenReaderExitsWithoutFailing(bool isChannelClosed)
    {
        RequestHandlingConsumer consumer = RequestHandlingConsumer.CreateSubstitute();
        using ConsumerChannel<int> innerChannel = new(10, "test", Substitute.For<ISilverbackLogger>());
        RecordingChannel channel = new(innerChannel);
        using TestConsumerChannelsManager manager = new(
            consumer,
            channel,
            _ => throw (isChannelClosed ? new ChannelClosedException() : new OperationCanceledException()));
        ChannelIncarnation incarnation = new(consumer, CancellationToken.None);

        manager.StartReading(incarnation);

        await incarnation.Dead.WaitAsync(Timeout);
        channel.Events.ShouldBe(["ended", "aborted"]);
        consumer.DidNotReceive().RequestStop(Arg.Any<IBrokerMessageIdentifier?>(), Arg.Any<CancellationToken>());
    }

    // Whoever started the channel waits for the incarnation to be dead, which requires its reader to be started
    [Fact]
    public async Task StartReading_ShouldStartReaderThatExitsAtOnce_WhenStopOfSpecifiedIncarnationIsAlreadyRequested()
    {
        RequestHandlingConsumer consumer = RequestHandlingConsumer.CreateSubstitute();
        using ConsumerChannel<int> innerChannel = new(10, "test", Substitute.For<ISilverbackLogger>());
        RecordingChannel channel = new(innerChannel);
        using TestConsumerChannelsManager manager = new(consumer, channel, _ => Task.CompletedTask);
        ChannelIncarnation incarnation = new(consumer, new CancellationToken(true));

        manager.StartReading(incarnation);

        await incarnation.Dead.WaitAsync(Timeout);
        channel.Incarnation.ShouldBeSameAs(incarnation);
        manager.ReadCount.ShouldBe(0);
        channel.Events.ShouldBe(["ended", "aborted"]);
    }

    [Fact]
    public async Task StartReading_ShouldStopReading_WhenStopIsRequestedByProcessing()
    {
        RequestHandlingConsumer consumer = RequestHandlingConsumer.CreateSubstitute();
        using ConsumerChannel<int> innerChannel = new(10, "test", Substitute.For<ISilverbackLogger>());
        RecordingChannel channel = new(innerChannel);
        using TestConsumerChannelsManager manager = new(
            consumer,
            channel,
            readChannel =>
            {
                readChannel.Incarnation.ShouldNotBeNull().RequestStop();

                return Task.CompletedTask;
            });
        ChannelIncarnation incarnation = new(consumer);

        manager.StartReading(incarnation);

        // The processing didn't throw: the reader exits without waiting for the stop to cancel the reading
        await incarnation.Dead.WaitAsync(Timeout);
        manager.ReadCount.ShouldBe(1);
        channel.Events.ShouldBe(["ended", "aborted"]);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The function completes before the disposal")]
    public async Task StartReading_ShouldNotFlowContextOfCallerIntoReader()
    {
        RequestHandlingConsumer consumer = RequestHandlingConsumer.CreateSubstitute();
        AsyncLocal<string?> callerValue = new();
        string? valueInReader = "not read";
        ChannelIncarnation? currentInReader = null;
        using ConsumerChannel<int> innerChannel = new(10, "test", Substitute.For<ISilverbackLogger>());
        RecordingChannel channel = new(innerChannel);
        using TestConsumerChannelsManager manager = new(
            consumer,
            channel,
            _ =>
            {
                valueInReader = callerValue.Value;
                currentInReader = ChannelIncarnation.Current;

                throw new OperationCanceledException();
            });
        ChannelIncarnation callerIncarnation = new(Substitute.For<IConsumer>());
        ChannelIncarnation incarnation = new(consumer);

        await callerIncarnation.RunAsync(() =>
        {
            callerValue.Value = "caller";
            manager.StartReading(incarnation);

            return Task.CompletedTask;
        }).WaitAsync(Timeout);

        await incarnation.Dead.WaitAsync(Timeout);
        valueInReader.ShouldBeNull();
        currentInReader.ShouldBeSameAs(incarnation);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The disposal is awaited")]
    public async Task Dispose_ShouldEndChannelsAndWaitForProcessing()
    {
        RequestHandlingConsumer consumer = RequestHandlingConsumer.CreateSubstitute();
        TaskCompletionSource readStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ConsumerChannel<int> innerChannel = new(10, "test", Substitute.For<ISilverbackLogger>());
        RecordingChannel channel = new(innerChannel);
        using TestConsumerChannelsManager manager = new(
            consumer,
            channel,
            _ =>
            {
                readStarted.TrySetResult();

                return releaseRead.Task;
            });
        manager.StartReading(new ChannelIncarnation(consumer));
        await readStarted.Task.WaitAsync(Timeout);

        Task disposing = Task.Run(manager.Dispose);

        try
        {
            await AsyncTestingUtil.WaitAsync(() => !channel.Events.IsEmpty, Timeout);
            channel.Events.ShouldBe(["ended"]);
            disposing.IsCompleted.ShouldBeFalse();
        }
        finally
        {
            releaseRead.TrySetResult();
        }

        await disposing.WaitAsync(Timeout);
        channel.Events.ShouldBe(["ended", "ended", "aborted", "disposed"]);
    }

    [Fact]
    public void Dispose_ShouldNotWait_WhenChannelWasNeverStarted()
    {
        using ConsumerChannel<int> innerChannel = new(10, "test", Substitute.For<ISilverbackLogger>());
        RecordingChannel channel = new(innerChannel);
        TestConsumerChannelsManager manager = new(RequestHandlingConsumer.CreateSubstitute(), channel, _ => Task.CompletedTask);

        manager.Dispose();
        Should.NotThrow(manager.Dispose);

        channel.Events.ShouldBe(["ended", "disposed"]);
    }

    private sealed class RecordingChannel : IConsumerChannel, IDisposable
    {
        private readonly ConsumerChannel<int> _innerChannel;

        public RecordingChannel(ConsumerChannel<int> innerChannel)
        {
            _innerChannel = innerChannel;
        }

        public ConcurrentQueue<string> Events { get; } = new();

        public string Id => _innerChannel.Id;

        public CancellationToken ReadCancellationToken => _innerChannel.ReadCancellationToken;

        public ChannelIncarnation? Incarnation => _innerChannel.Incarnation;

        public void StartReading(ChannelIncarnation incarnation) => _innerChannel.StartReading(incarnation);

        public void CancelReading() => _innerChannel.CancelReading();

        public Task AbortPendingAsync()
        {
            Events.Enqueue("aborted");

            return _innerChannel.AbortPendingAsync();
        }

        public void Dispose() => Events.Enqueue("disposed");
    }

    private sealed class TestConsumerChannelsManager : ConsumerChannelsManager<RecordingChannel>
    {
        private readonly RecordingChannel _channel;

        private readonly Func<RecordingChannel, Task> _onRead;

        public TestConsumerChannelsManager(IConsumer consumer, RecordingChannel channel, Func<RecordingChannel, Task> onRead)
            : base(consumer, Substitute.For<ISilverbackLogger>())
        {
            _channel = channel;
            _onRead = onRead;
        }

        public int ReadCount { get; private set; }

        public void StartReading(ChannelIncarnation incarnation) => StartReading(_channel, incarnation);

        protected override IEnumerable<RecordingChannel> GetChannels() => [_channel];

        protected override void EndChannel(RecordingChannel channel)
        {
            channel.Events.Enqueue("ended");
            channel.CancelReading();
        }

        protected override Task ReadChannelOnceAsync(RecordingChannel channel)
        {
            ReadCount++;

            return _onRead.Invoke(channel);
        }
    }
}
