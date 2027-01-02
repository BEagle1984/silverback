// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Shouldly;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Broker;

// The handlers of the lifecycle events that fail or call the lifecycle methods themselves
public partial class BrokerClientTests
{
    private static readonly string[] Events = ["Initializing", "Initialized", "Disconnecting", "Disconnected"];

    private static readonly string[] Calls = ["connect", "disconnect", "reconnect", "dispose"];

    public static TheoryData<string, string, bool, string> HandlerCalls()
    {
        TheoryData<string, string, bool, string> data = [];

        foreach (string eventName in Events)
        {
            foreach (string handlerCall in Calls)
            {
                foreach (string call in Calls)
                {
                    data.Add(eventName, handlerCall, false, call);
                    data.Add(eventName, handlerCall, true, call);
                }
            }
        }

        return data;
    }

    public static TheoryData<string, bool, string> HandlerFailures()
    {
        TheoryData<string, bool, string> data = [];

        foreach (string eventName in Events)
        {
            foreach (string call in Calls)
            {
                data.Add(eventName, false, call);
                data.Add(eventName, true, call);
            }
        }

        return data;
    }

    public static TheoryData<string, string, string, string> HandlerCallsOnOtherClient()
    {
        TheoryData<string, string, string, string> data = [];

        foreach (string firstEventName in Events)
        {
            foreach (string secondEventName in Events.SkipWhile(eventName => eventName != firstEventName))
            {
                foreach (string handlerCall in Calls)
                {
                    foreach (string call in Calls)
                    {
                        data.Add(firstEventName, secondEventName, handlerCall, call);
                    }
                }
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(HandlerCalls))]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The handler completes before the disposal")]
    public async Task LifecycleCall_ShouldCompleteAndLetLatestRequestWin_WhenHandlerCallsLifecycleMethod(
        string eventName,
        string handlerCall,
        bool isThroughTask,
        string call)
    {
        await using LifecycleHarness harness = new();
        await harness.PrepareAsync(call);
        bool isHandlerInvoked = false;
        Task handlerTask = Task.CompletedTask;

        harness.AddHandler(eventName, () =>
        {
            if (isHandlerInvoked)
                return ValueTask.CompletedTask;

            isHandlerInvoked = true;
            handlerTask = isThroughTask
                ? Task.Run(() => harness.CallAsync(handlerCall))
                : harness.CallAsync(handlerCall);

            return new ValueTask(handlerTask);
        });

        await harness.CallAsync(call).WaitAsync(Timeout);
        await handlerTask.WaitAsync(Timeout);

        List<string> calls = isHandlerInvoked ? [call, handlerCall] : [call];
        await harness.WaitUntilAtRestAsync(GetExpectedStatus(calls));
    }

    [Theory]
    [MemberData(nameof(HandlerFailures))]
    [SuppressMessage("ReSharper", "AccessToModifiedClosure", Justification = "Modified on purpose, between the calls")]
    public async Task LifecycleCall_ShouldCompleteAndThrowFailure_WhenHandlerFails(string eventName, bool isAsync, string call)
    {
        await using LifecycleHarness harness = new();
        await harness.PrepareAsync(call);
        bool isHandlerInvoked = false;

        harness.AddHandler(eventName, () =>
        {
            if (isHandlerInvoked)
                return ValueTask.CompletedTask;

            isHandlerInvoked = true;
            NotSupportedException exception = new("Handler failed.");

            return isAsync ? ValueTask.FromException(exception) : throw exception;
        });

        Exception? failure = await Record.ExceptionAsync(() => harness.CallAsync(call).WaitAsync(Timeout));

        // A reconnection is repeated until it succeeds, and the disposal only logs
        bool isThrowing = isHandlerInvoked && call is "connect" or "disconnect";
        ((failure as AggregateException)?.InnerExceptions.ShouldHaveSingleItem() ?? failure)?.GetType()
            .ShouldBe(isThrowing ? typeof(NotSupportedException) : null);
        (failure != null).ShouldBe(isThrowing);
        bool isConnectFailed = call == "connect" && isHandlerInvoked;
        isHandlerInvoked = true;

        await harness.WaitUntilAtRestAsync(isConnectFailed ? ClientStatus.Disconnected : GetExpectedStatus([call]));

        if (call == "dispose")
            return;

        await harness.CallAsync("connect").WaitAsync(Timeout);
        await harness.WaitUntilAtRestAsync(ClientStatus.Initialized);
    }

    [Theory]
    [InlineData("connect")]
    [InlineData("disconnect")]
    [InlineData("reconnect")]
    [InlineData("dispose")]
    public async Task LifecycleCall_ShouldComplete_WhenInitializedHandlerWaitsForLaterStep(string call)
    {
        await using LifecycleHarness harness = new();
        TaskCompletionSource disconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Gate initializedGate = new();
        bool isHandlerInvoked = false;

        harness.AddHandler("Initialized", async () =>
        {
            if (isHandlerInvoked)
                return;

            isHandlerInvoked = true;
            initializedGate.Open();
            await initializedGate.PassAsync();
            await disconnected.Task;
        });
        harness.AddHandler("Disconnected", () =>
        {
            disconnected.TrySetResult();
            return ValueTask.CompletedTask;
        });

        Task connectTask = harness.CallAsync("connect");
        await initializedGate.WaitUntilEnteredAsync();

        await harness.CallAsync(call).WaitAsync(Timeout);
        await harness.WaitUntilAtRestAsync(GetExpectedStatus(["connect", call]));

        // Nothing disconnects the client otherwise
        if (call == "connect")
            await harness.CallAsync("disconnect").WaitAsync(Timeout);

        await connectTask.WaitAsync(Timeout);
    }

    // No transition waits for the Initialized handlers
    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The handlers complete before the disposal")]
    public async Task DisconnectAsync_ShouldWait_WhenCalledByInitializedHandler()
    {
        await using TestBrokerClient client = new(Substitute.For<ISilverbackLogger>());
        Gate disconnectGate = new();
        client.DisconnectCoreHandler = _ => disconnectGate.PassAsync();
        ClientStatus? statusOnceReturned = null;
        client.Initialized.AddHandler(async _ =>
        {
            await client.DisconnectAsync();
            statusOnceReturned = client.Status;
        });

        Task connectTask = client.ConnectAsync().AsTask();
        await disconnectGate.WaitUntilEnteredAsync();
        await Task.Delay(50);
        statusOnceReturned.ShouldBeNull();
        disconnectGate.Open();
        await connectTask.WaitAsync(Timeout);

        statusOnceReturned.ShouldBe(ClientStatus.Disconnected);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The handlers complete before the disposal")]
    public async Task ConnectAsync_ShouldWait_WhenCalledByTaskThatOutlivesHandler()
    {
        await using TestBrokerClient client = new(Substitute.For<ISilverbackLogger>());
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        TaskCompletionSource disconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<ClientStatus>? startedTask = null;
        client.Disconnected.AddHandler(_ =>
        {
            startedTask ??= Task.Run(async () =>
            {
                await disconnected.Task;
                await client.ConnectAsync();

                return client.Status;
            });

            return ValueTask.CompletedTask;
        });
        await client.DisconnectAsync().AsTask().WaitAsync(Timeout);
        Gate connectGate = new();
        client.ConnectCoreHandler = _ => connectGate.PassAsync();

        disconnected.SetResult();
        await connectGate.WaitUntilEnteredAsync();
        await Task.Delay(50);
        startedTask.ShouldNotBeNull().IsCompleted.ShouldBeFalse();
        connectGate.Open();

        (await startedTask.WaitAsync(Timeout)).ShouldBe(ClientStatus.Initialized);
    }

    [Theory]
    [MemberData(nameof(HandlerCallsOnOtherClient))]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The handlers complete before the disposal")]
    [SuppressMessage("ReSharper", "AccessToModifiedClosure", Justification = "Modified on purpose, between the calls")]
    public async Task LifecycleCalls_ShouldComplete_WhenHandlersOfTwoClientsCallEachOther(
        string firstEventName,
        string secondEventName,
        string handlerCall,
        string call)
    {
        await using LifecycleHarness first = new();
        await using LifecycleHarness second = new();
        await Task.WhenAll(first.PrepareAsync(call), second.PrepareAsync(call));
        using Barrier barrier = new(2);
        ConcurrentBag<Task> handlerTasks = [];
        bool isCalling = true;

        void AddHandler(LifecycleHarness harness, string eventName, LifecycleHarness otherHarness)
        {
            int invocationsCount = 0;
            harness.AddHandler(eventName, () =>
            {
                if (!isCalling || Interlocked.Increment(ref invocationsCount) > 1)
                    return ValueTask.CompletedTask;

                // Both handlers are running, if the events are raised at the same time
                barrier.SignalAndWait(TimeSpan.FromMilliseconds(10));
                Task handlerTask = otherHarness.CallAsync(handlerCall);
                handlerTasks.Add(handlerTask);

                return new ValueTask(handlerTask);
            });
        }

        AddHandler(first, firstEventName, second);
        AddHandler(second, secondEventName, first);

        await Task.WhenAll(first.CallAsync(call), second.CallAsync(call)).WaitAsync(Timeout);
        await Task.WhenAll(handlerTasks).WaitAsync(Timeout);

        // Without the calls of the handlers that weren't invoked yet
        isCalling = false;
        await Task.WhenAll(first.CallAsync("disconnect"), second.CallAsync("disconnect")).WaitAsync(Timeout);
        await first.WaitUntilAtRestAsync(ClientStatus.Disconnected);
        await second.WaitUntilAtRestAsync(ClientStatus.Disconnected);
    }

    // The task is started while disconnecting, and awaited while the client connects again
    [Theory]
    [InlineData("connect")]
    [InlineData("disconnect")]
    [InlineData("reconnect")]
    [InlineData("dispose")]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The handlers complete before the disposal")]
    public async Task LifecycleCall_ShouldNotWait_WhenLaterHandlerWaitsForTaskStartedByEarlierHandler(string taskCall)
    {
        await using LifecycleHarness harness = new();
        await harness.CallAsync("connect").WaitAsync(Timeout);
        TaskCompletionSource nextConnectStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task startedTask = Task.CompletedTask;
        bool isStarted = false;

        harness.AddHandler("Disconnecting", () =>
        {
            if (isStarted)
                return ValueTask.CompletedTask;

            isStarted = true;
            startedTask = Task.Run(async () =>
            {
                await nextConnectStarted.Task;
                await harness.CallAsync(taskCall);
            });

            return ValueTask.CompletedTask;
        });
        harness.AddHandler("Initializing", () =>
        {
            nextConnectStarted.TrySetResult();

            return new ValueTask(startedTask);
        });

        await harness.CallAsync("reconnect").WaitAsync(Timeout);

        await harness.WaitUntilAtRestAsync(GetExpectedStatus(["connect", "reconnect", taskCall]));
    }

    // What the calls are is only known from the seed, which the failure reports
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    [SuppressMessage("Security", "CA5394:Do not use insecure randomness", Justification = "Repeatable test data")]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The calls complete before the disposal")]
    [SuppressMessage("ReSharper", "AccessToModifiedClosure", Justification = "Modified on purpose, between the calls")]
    public async Task LifecycleCalls_ShouldLetLatestRequestWin_WhenCalledRandomly(int seed)
    {
        Random random = new(seed);

        for (int round = 0; round < 40; round++)
        {
            await using LifecycleHarness harness = new();
            bool isCalling = true;
            int runningHandlers = 0;

            foreach (string eventName in Events)
            {
                Random handlerRandom = new(random.Next());
                harness.AddHandler(eventName, async () =>
                {
                    Interlocked.Increment(ref runningHandlers);

                    try
                    {
                        await InvokeHandlerAsync(handlerRandom);
                    }
                    finally
                    {
                        Interlocked.Decrement(ref runningHandlers);
                    }
                });
            }

            async Task InvokeHandlerAsync(Random handlerRandom)
            {
                int action;

                lock (handlerRandom)
                {
                    action = handlerRandom.Next(12);
                }

                if (action < 4)
                    await Task.Yield();

                if (!isCalling)
                    return;

                if (action == 5)
                    throw new InvalidOperationException("Handler failed.");

                if (action < 3)
                    await harness.CallAsync(Calls[action]);
            }

            string[][] callSequences = [.. Enumerable.Range(0, 4).Select(_ => random.GetItems(Calls.AsSpan(0, 3), 8))];

            await Task.WhenAll(
                    callSequences.Select(calls => Task.Run(async () =>
                    {
                        foreach (string call in calls)
                        {
                            _ = await Record.ExceptionAsync(() => harness.CallAsync(call));
                        }
                    })))
                .WaitAsync(Timeout);

            // From now on the handlers neither fail nor call, but the first connect can still join one that failed already. The running ones
            // are counted only after the change: each of them either is counted or sees it.
            Interlocked.Exchange(ref isCalling, false);
            await AsyncTestingUtil.WaitAsync(() => runningHandlers == 0, Timeout);
            _ = await Record.ExceptionAsync(() => harness.CallAsync("connect").WaitAsync(Timeout));

            string lastCall = random.GetItems(Calls, 1)[0];
            await harness.CallAsync("connect").WaitAsync(Timeout);
            await harness.CallAsync(lastCall).WaitAsync(Timeout);
            await harness.WaitUntilAtRestAsync(GetExpectedStatus(["connect", lastCall]));
        }
    }

    // A reconnection restores only a connection that is supposed to exist, and a disposed client isn't connected anymore
    private static ClientStatus GetExpectedStatus(IEnumerable<string> calls)
    {
        bool isConnected = true;
        bool isDisposed = false;

        foreach (string call in calls)
        {
            isDisposed |= call == "dispose";
            isConnected = !isDisposed && (call == "connect" || call == "reconnect" && isConnected);
        }

        return isConnected ? ClientStatus.Initialized : ClientStatus.Disconnected;
    }

    // Checks that the transitions never overlap and that the client is connected only once at a time. The retry delay elapses at once.
    private sealed class LifecycleHarness : IAsyncDisposable
    {
        private readonly FakeTimeProvider _timeProvider = new();

        private readonly TestBrokerClient _client;

        private readonly ConcurrentQueue<string> _violations = new();

        private readonly CancellationTokenSource _clockTokenSource = new();

        private readonly Task _clockTask;

        private int _transitionsCount;

        private bool _isNativeConnected;

        public LifecycleHarness()
        {
            _client = new TestBrokerClient(Substitute.For<ISilverbackLogger>(), _timeProvider)
            {
                ConnectCoreHandler = _ => RunCoreAsync(isConnecting: true),
                DisconnectCoreHandler = _ => RunCoreAsync(isConnecting: false)
            };
            _clockTask = Task.Run(RunClockAsync);
        }

        // The disconnection is tested on a connected client
        public Task PrepareAsync(string call) => call == "connect" ? Task.CompletedTask : CallAsync("connect").WaitAsync(Timeout);

        public void AddHandler(string eventName, Func<ValueTask> handler)
        {
            AsyncEvent<BrokerClient> asyncEvent = eventName switch
            {
                "Initializing" => _client.Initializing,
                "Initialized" => _client.Initialized,
                "Disconnecting" => _client.Disconnecting,
                "Disconnected" => _client.Disconnected,
                _ => throw new ArgumentOutOfRangeException(nameof(eventName))
            };

            asyncEvent.AddHandler(_ => handler.Invoke());
        }

        public Task CallAsync(string call) =>
            call switch
            {
                "connect" => _client.ConnectAsync().AsTask(),
                "disconnect" => _client.DisconnectAsync().AsTask(),
                "reconnect" => _client.ReconnectAsync().AsTask(),
                "dispose" => _client.DisposeAsync().AsTask(),
                _ => throw new ArgumentOutOfRangeException(nameof(call))
            };

        public async Task WaitUntilAtRestAsync(ClientStatus expectedStatus)
        {
            await AsyncTestingUtil.WaitAsync(() => _client.Status == expectedStatus, Timeout);

            // Nothing else must follow
            await Task.Delay(5);
            _client.Status.ShouldBe(expectedStatus);
            _isNativeConnected.ShouldBe(expectedStatus == ClientStatus.Initialized);
            _violations.ShouldBeEmpty();
        }

        public async ValueTask DisposeAsync()
        {
            await _client.DisposeAsync().AsTask().WaitAsync(Timeout);
            _client.Status.ShouldBe(ClientStatus.Disconnected);
            _isNativeConnected.ShouldBeFalse();
            _violations.ShouldBeEmpty();

            await _clockTokenSource.CancelAsync();
            await _clockTask;
            _clockTokenSource.Dispose();
        }

        private async ValueTask RunCoreAsync(bool isConnecting)
        {
            if (Interlocked.Increment(ref _transitionsCount) != 1)
                _violations.Enqueue("The transitions overlap");

            if (_isNativeConnected == isConnecting)
                _violations.Enqueue(isConnecting ? "Connected twice" : "Disconnected twice");

            await Task.Yield();
            _isNativeConnected = isConnecting;
            Interlocked.Decrement(ref _transitionsCount);
        }

        private async Task RunClockAsync()
        {
            while (!_clockTokenSource.IsCancellationRequested)
            {
                _timeProvider.Advance(BrokerConstants.ConsumerReconnectRetryDelay);
                await Task.Delay(1);
            }
        }
    }
}
