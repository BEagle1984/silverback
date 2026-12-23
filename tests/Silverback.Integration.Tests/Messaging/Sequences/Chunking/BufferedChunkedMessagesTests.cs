// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Shouldly;
using Silverback.Configuration;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Consuming.Transaction;
using Silverback.Messaging.Sequences.Chunking;
using Silverback.Tests.Integration.TestTypes;
using Silverback.Tests.Logging;
using Silverback.Tests.Types;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Sequences.Chunking;

public class BufferedChunkedMessagesTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly FakeTimeProvider _timeProvider = new();

    [Fact]
    public void Find_ShouldReturnMessageWithSameSourceAndKey()
    {
        BufferedChunkedMessages messages = new();
        messages.IsEmpty.ShouldBeTrue();
        BufferedChunkedMessage message1 = CreateMessage("topic1", "key");
        BufferedChunkedMessage message2 = CreateMessage("topic2", "key");

        messages.Add(message1);
        messages.Add(message2);

        messages.IsEmpty.ShouldBeFalse();
        messages.Find(new ChunkedMessageKey("topic1", "key")).ShouldBeSameAs(message1);
        messages.Find(new ChunkedMessageKey("topic2", "key")).ShouldBeSameAs(message2);
        messages.Find(new ChunkedMessageKey("topic1", "KEY")).ShouldBeNull();

        messages.Remove(message1);

        messages.Find(new ChunkedMessageKey("topic1", "key")).ShouldBeNull();
        messages.IsEmpty.ShouldBeFalse();
    }

    [Fact]
    public void FindBySource_ShouldReturnMessageWithSameSource()
    {
        BufferedChunkedMessages messages = new();
        messages.FindBySource("topic1").ShouldBeNull();
        BufferedChunkedMessage message1 = CreateMessage("topic1", "key");
        BufferedChunkedMessage message2 = CreateMessage("topic2", "key");

        messages.Add(message1);
        messages.Add(message2);

        messages.FindBySource("topic1").ShouldBeSameAs(message1);
        messages.FindBySource("topic2").ShouldBeSameAs(message2);
        messages.FindBySource("topic3").ShouldBeNull();
    }

    [Fact]
    public async Task WaitAsync_ShouldReduceRemainingTimeOfAllMessagesByWaitedTime_WhenTaskCompletes()
    {
        BufferedChunkedMessages messages = new();
        BufferedChunkedMessage message1 = CreateMessage("topic", "1", TimeSpan.FromMinutes(2));
        BufferedChunkedMessage message2 = CreateMessage("topic", "2", TimeSpan.FromMinutes(3));
        messages.Add(message1);
        messages.Add(message2);
        TaskCompletionSource taskCompletionSource = new();

        // Not spent waiting
        _timeProvider.Advance(TimeSpan.FromMinutes(10));

        Task<bool> waitTask = messages.WaitAsync(taskCompletionSource.Task, CancellationToken.None);
        _timeProvider.Advance(TimeSpan.FromSeconds(30));
        waitTask.IsCompleted.ShouldBeFalse();
        taskCompletionSource.SetResult();

        (await waitTask.WaitAsync(Timeout)).ShouldBeTrue();
        message1.RemainingTime.ShouldBe(TimeSpan.FromSeconds(90));
        message2.RemainingTime.ShouldBe(TimeSpan.FromSeconds(150));
        messages.HasTimedOut.ShouldBeFalse();
    }

    [Fact]
    public async Task WaitAsync_ShouldNotCountTimeBetweenWaits()
    {
        BufferedChunkedMessages messages = new();
        BufferedChunkedMessage message = CreateMessage("topic", "1", TimeSpan.FromMinutes(2));
        messages.Add(message);
        (await messages.WaitAsync(Task.CompletedTask, CancellationToken.None).WaitAsync(Timeout)).ShouldBeTrue();

        // Spent processing another message
        _timeProvider.Advance(TimeSpan.FromMinutes(10));

        (await messages.WaitAsync(Task.CompletedTask, CancellationToken.None).WaitAsync(Timeout)).ShouldBeTrue();
        message.RemainingTime.ShouldBe(TimeSpan.FromMinutes(2));
    }

    [Fact]
    public async Task WaitAsync_ShouldReturnFalse_WhenFirstTimeoutElapses()
    {
        BufferedChunkedMessages messages = new();
        BufferedChunkedMessage message1 = CreateMessage("topic", "1", TimeSpan.FromMinutes(3));
        BufferedChunkedMessage message2 = CreateMessage("topic", "2", TimeSpan.FromMinutes(2));
        messages.Add(message1);
        messages.Add(message2);

        Task<bool> waitTask = messages.WaitAsync(new TaskCompletionSource().Task, CancellationToken.None);
        _timeProvider.Advance(TimeSpan.FromMinutes(2));

        (await waitTask.WaitAsync(Timeout)).ShouldBeFalse();
        message2.RemainingTime.ShouldBe(TimeSpan.Zero);
        messages.HasTimedOut.ShouldBeTrue();
    }

    [Fact]
    public async Task WaitAsync_ShouldRoundUpTimerAndReleaseIt_WhenCanceled()
    {
        RecordingTimeProvider timeProvider = new();
        BufferedChunkedMessages messages = new();
        messages.Add(CreateMessage("topic", "1", TimeSpan.FromMilliseconds(10.5), timeProvider));
        using CancellationTokenSource cancellationTokenSource = new();
        TaskCompletionSource taskCompletionSource = new();

        Task<bool> waitTask = messages.WaitAsync(taskCompletionSource.Task, cancellationTokenSource.Token);
        timeProvider.DueTimes.ShouldBe([TimeSpan.FromMilliseconds(11)]);
        timeProvider.ActiveTimersCount.ShouldBe(1);

        taskCompletionSource.SetResult();
        (await waitTask.WaitAsync(Timeout)).ShouldBeTrue();
        await cancellationTokenSource.CancelAsync();

        await AsyncTestingUtil.WaitAsync(() => timeProvider.ActiveTimersCount == 0, Timeout);
        timeProvider.ActiveTimersCount.ShouldBe(0);
    }

    [Fact]
    public async Task WaitAsync_ShouldReturnFalse_WhenClockAdvancesBeforeTimerIsStarted()
    {
        RacingTimeProvider timeProvider = new() { AdvanceBeforeTimer = TimeSpan.FromMinutes(2) };
        BufferedChunkedMessages messages = new();
        messages.Add(CreateMessage("topic", "1", TimeSpan.FromMinutes(2), timeProvider));

        bool result = await messages.WaitAsync(new TaskCompletionSource().Task, CancellationToken.None).WaitAsync(Timeout);

        result.ShouldBeFalse();
        messages.HasTimedOut.ShouldBeTrue();
    }

    [Fact]
    public async Task SkipTimedOutAsync_ShouldSkipOnlyMessagesTimedOut()
    {
        BufferedChunkedMessages messages = new();
        BufferedChunkedMessage[] timedOutMessages = [CreateMessage("topic", "1"), CreateMessage("topic", "2")];
        BufferedChunkedMessage otherMessage = CreateMessage("topic", "3");
        messages.Add(timedOutMessages[0]);
        messages.Add(otherMessage);
        messages.Add(timedOutMessages[1]);
        timedOutMessages.ShouldAllBe(message => !messages.HasTimedOut);
        timedOutMessages[0].ReduceRemainingTime(timedOutMessages[0].RemainingTime);
        timedOutMessages[1].ReduceRemainingTime(timedOutMessages[1].RemainingTime);

        await messages.SkipTimedOutAsync().WaitAsync(Timeout);

        await timedOutMessages[0].Context.TransactionManager.Received(1).RollbackAsync(null, true);
        await timedOutMessages[1].Context.TransactionManager.Received(1).RollbackAsync(null, true);
        otherMessage.Context.TransactionManager.ReceivedCalls().ShouldBeEmpty();
        messages.HasTimedOut.ShouldBeFalse();
        messages.Find(otherMessage.Key).ShouldBeSameAs(otherMessage);
        messages.Find(timedOutMessages[0].Key).ShouldBeNull();
        messages.Find(timedOutMessages[1].Key).ShouldBeNull();
    }

    [Fact]
    public async Task AbortAllAsync_ShouldRollbackAllMessages_WhenOneFails()
    {
        BufferedChunkedMessages messages = new();
        BufferedChunkedMessage[] openMessages = [CreateMessage("topic", "1"), CreateMessage("topic", "2")];
        openMessages[0].Context.TransactionManager.RollbackAsync(null, false, false, false)
            .Returns(Task.FromException<bool>(new InvalidOperationException("Rollback failed.")));
        messages.Add(openMessages[0]);
        messages.Add(openMessages[1]);

        await messages.AbortAllAsync().WaitAsync(Timeout);

        await openMessages[0].Context.TransactionManager.Received(1).RollbackAsync(null, false, false, false);
        await openMessages[1].Context.TransactionManager.Received(1).RollbackAsync(null, false, false, false);
        messages.IsEmpty.ShouldBeTrue();
    }

    private BufferedChunkedMessage CreateMessage(
        string source,
        string key,
        TimeSpan? timeout = null,
        TimeProvider? timeProvider = null)
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services =>
            services
                .AddSingleton(Substitute.For<IHostApplicationLifetime>())
                .AddSingleton(timeProvider ?? _timeProvider)
                .AddFakeLogger()
                .AddSilverback()
                .WithConnectionToMessageBroker());

        TestConsumerEndpointConfiguration endpointConfiguration = TestConsumerEndpointConfiguration.GetDefault();

        if (timeout != null)
        {
            endpointConfiguration = endpointConfiguration with
            {
                Chunk = new ConsumerChunkSettings { Timeout = timeout.Value }
            };
        }

        ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(
            serviceProvider: serviceProvider,
            transactionManager: Substitute.For<IConsumerTransactionManager>(),
            consumer: RequestHandlingConsumer.CreateSubstitute<ChunkAssemblingConsumer>(),
            endpoint: endpointConfiguration.GetDefaultEndpoint());

        return new BufferedChunkedMessage(new ChunkedMessageKey(source, key), 3, context, Substitute.For<ISilverbackLogger>());
    }

    // The clock advances after the start of the wait was recorded, but before the timer is created
    private sealed class RacingTimeProvider : FakeTimeProvider
    {
        public TimeSpan AdvanceBeforeTimer { get; init; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Advance(AdvanceBeforeTimer);
            return base.CreateTimer(callback, state, dueTime, period);
        }
    }

    private sealed class RecordingTimeProvider : FakeTimeProvider
    {
        private int _activeTimersCount;

        public ConcurrentQueue<TimeSpan> DueTimes { get; } = new();

        public int ActiveTimersCount => _activeTimersCount;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            DueTimes.Enqueue(dueTime);
            Interlocked.Increment(ref _activeTimersCount);

            return new RecordingTimer(base.CreateTimer(callback, state, dueTime, period), () => Interlocked.Decrement(ref _activeTimersCount));
        }
    }

    private sealed class RecordingTimer : ITimer
    {
        private readonly ITimer _timer;

        private readonly Action _onDisposed;

        private int _isDisposed;

        public RecordingTimer(ITimer timer, Action onDisposed)
        {
            _timer = timer;
            _onDisposed = onDisposed;
        }

        public bool Change(TimeSpan dueTime, TimeSpan period) => _timer.Change(dueTime, period);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _isDisposed, 1) == 1)
                return;

            _timer.Dispose();
            _onDisposed.Invoke();
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return default;
        }
    }
}
