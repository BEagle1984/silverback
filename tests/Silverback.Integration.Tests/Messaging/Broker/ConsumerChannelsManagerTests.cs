// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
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
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Invoked only before the disposal")]
    public async Task StartReading_ShouldRequestStopBeforeNotifyingReadingStopped_WhenReadingThrows()
    {
        using ConsumerChannel<int> innerChannel = new(10, "test", Substitute.For<ISilverbackLogger>());
        RecordingChannel channel = new(innerChannel);
        using CancellationTokenSource processingTokenSource = new();
        RequestHandlingConsumer consumer = Substitute.For<RequestHandlingConsumer>();
        consumer.ProcessingToken.Returns(processingTokenSource.Token);
        consumer.When(substitute => substitute.RequestStop(Arg.Any<IBrokerMessageIdentifier?>(), Arg.Any<CancellationToken>()))
            .Do(callInfo =>
            {
                channel.Events.Enqueue($"RequestStop({callInfo.ArgAt<CancellationToken>(1) == processingTokenSource.Token})");
                processingTokenSource.Cancel();
            });

        using FailingOnceConsumerChannelsManager manager = new(consumer, channel);

        manager.StartReading();

        // The stop isn't awaited
        await channel.ReadTask.WaitAsync(Timeout).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        channel.Events.ShouldBe(["RequestStop(True)", "ReaderExiting", "NotifyReadingStopped(True)"]);
        channel.ReadTask.IsCompleted.ShouldBeTrue();

        // Carry out the request and start again
        await manager.StopReadingAsync().WaitAsync(Timeout);
        consumer.ProcessingToken.Returns(CancellationToken.None);
        manager.StartReading();
        await manager.Restarted.Task.WaitAsync(Timeout);

        channel.ReadTask.IsCompleted.ShouldBeFalse();

        await manager.StopReadingAsync().WaitAsync(Timeout);

        channel.Events.ShouldBe(
        [
            "RequestStop(True)",
            "ReaderExiting",
            "NotifyReadingStopped(True)",
            "ReaderExiting",
            "NotifyReadingStopped(False)"
        ]);
    }

    // Whoever registered the channel waits for the incarnation to be dead, which requires its reader to be started
    [Fact]
    public async Task StartReading_ShouldStartReaderThatExitsAtOnce_WhenStopOfSpecifiedIncarnationIsAlreadyRequested()
    {
        using ConsumerChannel<int> channel = new(10, "test", Substitute.For<ISilverbackLogger>());
        RequestHandlingConsumer consumer = RequestHandlingConsumer.CreateSubstitute();
        using StopRequestingConsumerChannelsManager manager = new(consumer, channel);
        ChannelIncarnation incarnation = new(consumer, new CancellationToken(true));

        manager.StartReading(incarnation);

        await incarnation.Dead.WaitAsync(Timeout);
        channel.Incarnation.ShouldBeSameAs(incarnation);
        channel.ReadTask.IsCompleted.ShouldBeTrue();
        manager.ReadCount.ShouldBe(0);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Invoked only before the disposal")]
    public async Task StartReading_ShouldReadAgainOnlyOnceStopped_WhenStopIsRequestedByProcessing()
    {
        using ConsumerChannel<int> channel = new(10, "test", Substitute.For<ISilverbackLogger>());
        RequestHandlingConsumer consumer = RequestHandlingConsumer.CreateSubstitute();
        using StopRequestingConsumerChannelsManager manager = new(consumer, channel);

        manager.StartReading();
        await channel.ReadTask.WaitAsync(Timeout);

        // The processing didn't throw: the reader ends without waiting for the stop to cancel the reading
        manager.ReadCount.ShouldBe(1);
        channel.ReadCancellationToken.IsCancellationRequested.ShouldBeFalse();

        // Started again in the meantime (e.g. because another partition of the channel was assigned), it would skip the failed message
        ChannelIncarnation? incarnation = channel.Incarnation;
        manager.StartReading();
        await channel.ReadTask.WaitAsync(Timeout);
        channel.Incarnation.ShouldBeSameAs(incarnation);
        manager.ReadCount.ShouldBe(1);

        await manager.StopReadingAsync().WaitAsync(Timeout);

        // Started again
        using CancellationTokenSource processingTokenSource = new();
        consumer.ProcessingToken.Returns(processingTokenSource.Token);
        consumer.When(substitute => substitute.RequestStop(Arg.Any<IBrokerMessageIdentifier?>(), Arg.Any<CancellationToken>()))
            .Do(_ => processingTokenSource.Cancel());
        manager.StartReading();
        await channel.ReadTask.WaitAsync(Timeout);
        manager.ReadCount.ShouldBe(2);
    }

    [Fact]
    public async Task StartReading_ShouldNotRestartReading_WhenStoppedAgainWhileRestartIsDeferred()
    {
        using ConsumerChannel<int> innerChannel = new(10, "test", Substitute.For<ISilverbackLogger>());
        RecordingChannel channel = new(innerChannel);
        using BlockingConsumerChannelsManager manager = new(Substitute.For<IConsumer>(), channel);

        try
        {
            manager.StartReading();
            await manager.FirstReadStarted.Task.WaitAsync(Timeout);

            Task stopping = manager.StopReadingAsync();

            // Created without RunContinuationsAsynchronously, so that the deferred restart resumes synchronously when it completes
            TaskCompletionSource readTask = new();
            channel.ReadTaskOverride = readTask.Task;

            // Like a start deferred while the loop is still handling a message after a non-blocking stop, followed by another stop
            manager.StartReading();
            Task stoppingAgain = manager.StopReadingAsync();

            manager.ReleaseFirstRead();
            await Task.WhenAll(stopping, stoppingAgain).WaitAsync(Timeout);

            // The deferred restart runs within this call (on a thread pool thread, where the continuation is inlined)
            await Task.Run(readTask.SetResult);

            channel.ReadCancellationToken.IsCancellationRequested.ShouldBeTrue();
            innerChannel.ReadTask.IsCompleted.ShouldBeTrue();
            manager.ReadCount.ShouldBe(1);
        }
        finally
        {
            manager.ReleaseFirstRead();
        }
    }

    [Fact]
    public async Task StartReading_ShouldRestartReadingAfterStop_WhenStartedWhileStopping()
    {
        using ConsumerChannel<int> innerChannel = new(10, "test", Substitute.For<ISilverbackLogger>());
        RecordingChannel channel = new(innerChannel);
        using BlockingConsumerChannelsManager manager = new(Substitute.For<IConsumer>(), channel);

        try
        {
            manager.StartReading();
            await manager.FirstReadStarted.Task.WaitAsync(Timeout);

            Task stopping = manager.StopReadingAsync();

            // Like a start requested after a non-blocking stop, while the loop is still handling a message
            manager.StartReading();

            manager.ReleaseFirstRead();
            await stopping.WaitAsync(Timeout);
            await manager.ReadRestarted.Task.WaitAsync(Timeout);

            channel.ReadCancellationToken.IsCancellationRequested.ShouldBeFalse();
            channel.Events.ShouldBe(["NotifyReadingStopped(False)"]);
            manager.ReadCount.ShouldBe(2);
        }
        finally
        {
            manager.ReleaseFirstRead();
        }
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The function completes before the disposal")]
    public async Task StartReading_ShouldNotFlowCurrentIncarnationIntoDeferredRestart()
    {
        using ConsumerChannel<int> innerChannel = new(10, "test", Substitute.For<ISilverbackLogger>());
        RecordingChannel channel = new(innerChannel);
        RequestHandlingConsumer consumer = Substitute.For<RequestHandlingConsumer>();
        using BlockingConsumerChannelsManager manager = new(consumer, channel);
        ChannelIncarnation callerIncarnation = new(Substitute.For<IConsumer>());
        ChannelIncarnation? currentInRestart = callerIncarnation;

        try
        {
            manager.StartReading();
            await manager.FirstReadStarted.Task.WaitAsync(Timeout);

            // Read by the restart, to create the new incarnation
            consumer.ProcessingToken.Returns(_ =>
            {
                currentInRestart = ChannelIncarnation.Current;

                return CancellationToken.None;
            });

            Task stopping = manager.StopReadingAsync();
            await callerIncarnation.RunAsync(() =>
            {
                manager.StartReading();

                return Task.CompletedTask;
            }).WaitAsync(Timeout);
            currentInRestart.ShouldBe(callerIncarnation);

            manager.ReleaseFirstRead();
            await stopping.WaitAsync(Timeout);
            await manager.ReadRestarted.Task.WaitAsync(Timeout);

            currentInRestart.ShouldBeNull();
        }
        finally
        {
            manager.ReleaseFirstRead();
        }
    }

    [Fact]
    public void Dispose_ShouldNotThrow_WhenAlreadyDisposed()
    {
        using ConsumerChannel<int> innerChannel = new(10, "test", Substitute.For<ISilverbackLogger>());
        BlockingConsumerChannelsManager manager = new(Substitute.For<IConsumer>(), new RecordingChannel(innerChannel));
        manager.Dispose();

        Should.NotThrow(manager.Dispose);
    }

    private sealed class RecordingChannel : IConsumerChannel
    {
        private readonly ConsumerChannel<int> _innerChannel;

        public RecordingChannel(ConsumerChannel<int> innerChannel)
        {
            _innerChannel = innerChannel;
        }

        public ConcurrentQueue<string> Events { get; } = new();

        // Replaces the read task awaited by the channels manager, to control when its deferred restart resumes
        public Task? ReadTaskOverride { get; set; }

        public string Id => _innerChannel.Id;

        public CancellationToken ReadCancellationToken => _innerChannel.ReadCancellationToken;

        public Task ReadTask => ReadTaskOverride ?? _innerChannel.ReadTask;

        public void Complete() => _innerChannel.Complete();

        public void Reset() => _innerChannel.Reset();

        public bool StartReading(ChannelIncarnation incarnation) => _innerChannel.StartReading(incarnation);

        public Task StopReadingAsync() => _innerChannel.StopReadingAsync();

        public Task NotifyReadingStoppedAsync(bool hasThrown)
        {
            Events.Enqueue($"NotifyReadingStopped({hasThrown})");
            return _innerChannel.NotifyReadingStoppedAsync(hasThrown);
        }

        public ValueTask<int> ReadAsync() => _innerChannel.ReadAsync();
    }

    private sealed class FailingOnceConsumerChannelsManager : ConsumerChannelsManager<RecordingChannel>
    {
        private readonly RecordingChannel _channel;

        private int _readCount;

        public FailingOnceConsumerChannelsManager(IConsumer consumer, RecordingChannel channel)
            : base(consumer, Substitute.For<ISilverbackLogger>())
        {
            _channel = channel;
        }

        public TaskCompletionSource<bool> Restarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void StartReading() => StartReading(_channel);

        protected override IEnumerable<RecordingChannel> GetChannels() => [_channel];

        protected override void OnReaderExiting(RecordingChannel channel) => channel.Events.Enqueue("ReaderExiting");

        // The first read fails, the next ones wait for a message until the reading is stopped
        protected override async Task ReadChannelOnceAsync(RecordingChannel channel)
        {
            if (Interlocked.Increment(ref _readCount) == 1)
                throw new InvalidOperationException("test");

            Restarted.TrySetResult(true);
            await channel.ReadAsync();
        }
    }

    private sealed class StopRequestingConsumerChannelsManager : ConsumerChannelsManager<ConsumerChannel<int>>
    {
        private readonly ConsumerChannel<int> _channel;

        public StopRequestingConsumerChannelsManager(IConsumer consumer, ConsumerChannel<int> channel)
            : base(consumer, Substitute.For<ISilverbackLogger>())
        {
            _channel = channel;
        }

        public int ReadCount { get; private set; }

        public void StartReading() => StartReading(_channel);

        public void StartReading(ChannelIncarnation incarnation) => StartReading(_channel, incarnation);

        protected override IEnumerable<ConsumerChannel<int>> GetChannels() => [_channel];

        protected override Task ReadChannelOnceAsync(ConsumerChannel<int> channel)
        {
            ReadCount++;
            channel.Incarnation.ShouldNotBeNull().RequestStop();

            return Task.CompletedTask;
        }
    }

    private sealed class BlockingConsumerChannelsManager : ConsumerChannelsManager<RecordingChannel>
    {
        private readonly RecordingChannel _channel;

        private readonly TaskCompletionSource<bool> _releaseFirstRead = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private int _readCount;

        public BlockingConsumerChannelsManager(IConsumer consumer, RecordingChannel channel)
            : base(consumer, Substitute.For<ISilverbackLogger>())
        {
            _channel = channel;
        }

        public TaskCompletionSource<bool> FirstReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<bool> ReadRestarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int ReadCount => _readCount;

        public void StartReading() => StartReading(_channel);

        public void ReleaseFirstRead() => _releaseFirstRead.TrySetResult(true);

        protected override IEnumerable<RecordingChannel> GetChannels() => [_channel];

        // The first read handles a message until released, ignoring the cancellation, the next ones wait for a message until the
        // reading is stopped
        protected override async Task ReadChannelOnceAsync(RecordingChannel channel)
        {
            if (Interlocked.Increment(ref _readCount) == 1)
            {
                FirstReadStarted.TrySetResult(true);
                await _releaseFirstRead.Task;
                return;
            }

            ReadRestarted.TrySetResult(true);
            await channel.ReadAsync();
        }
    }
}
