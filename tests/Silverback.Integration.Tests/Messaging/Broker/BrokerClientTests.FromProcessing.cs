// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using NSubstitute;
using Shouldly;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Tests.Types;
using Silverback.Util;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Broker;

// The lifecycle calls made by the code processing the messages, which the disconnection waits for
public partial class BrokerClientTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisconnectAsyncAndReconnectAsync_ShouldDisconnectWithoutWaiting_WhenCalledByProcessing(bool isReconnect)
    {
        await using ProcessingHarness harness = await ProcessingHarness.CreateAsync();

        await harness.ProcessAsync(async () =>
        {
            if (isReconnect)
                await harness.Client.ReconnectAsync();
            else
                await harness.Client.DisconnectAsync();

            // No further message is processed, even if the client isn't disconnected yet
            harness.Consumer.Received(1).CancelProcessing(harness.ProcessingToken);
            harness.Client.DisconnectCount.ShouldBe(0);
        });

        await harness.WaitForAsync(isReconnect ? ClientStatus.Initialized : ClientStatus.Disconnected, isReconnect ? 2 : 1);
        harness.Client.DisconnectCount.ShouldBe(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisconnectAsyncAndReconnectAsync_ShouldBeCarriedOutWithoutCurrentIncarnation_WhenCalledByProcessing(bool isReconnect)
    {
        await using ProcessingHarness harness = await ProcessingHarness.CreateAsync();
        ChannelIncarnation? currentInDisconnect = harness.Incarnation;
        ChannelIncarnation? currentInConnect = harness.Incarnation;

        harness.Client.DisconnectCoreHandler = _ =>
        {
            currentInDisconnect = ChannelIncarnation.Current;
            return ValueTask.CompletedTask;
        };

        harness.Client.Initialized.AddHandler(_ =>
        {
            currentInConnect = ChannelIncarnation.Current;
            return ValueTask.CompletedTask;
        });

        await harness.ProcessAsync(async () =>
        {
            if (isReconnect)
                await harness.Client.ReconnectAsync();
            else
                await harness.Client.DisconnectAsync();
        });

        await harness.WaitForAsync(isReconnect ? ClientStatus.Initialized : ClientStatus.Disconnected, isReconnect ? 2 : 1);
        currentInDisconnect.ShouldBeNull();
        (isReconnect ? currentInConnect : null).ShouldBeNull();
    }

    [Fact]
    public async Task ConnectAsync_ShouldConnectWithoutCurrentIncarnation_WhenCalledByProcessing()
    {
        await using ProcessingHarness harness = await ProcessingHarness.CreateAsync();
        await harness.Client.DisconnectAsync();
        ChannelIncarnation? currentInConnect = harness.Incarnation;

        harness.Client.Initialized.AddHandler(_ =>
        {
            currentInConnect = ChannelIncarnation.Current;
            return ValueTask.CompletedTask;
        });

        await harness.ProcessAsync(async () => await harness.Client.ConnectAsync());

        await harness.WaitForAsync(ClientStatus.Initialized, 2);
        currentInConnect.ShouldBeNull();
    }

    [Theory]
    [InlineData("disconnect,connect", ClientStatus.Initialized, 2)]
    [InlineData("disconnect,connect,disconnect", ClientStatus.Disconnected, 1)]
    [InlineData("reconnect,disconnect", ClientStatus.Disconnected, 1)]
    [InlineData("disconnect,reconnect", ClientStatus.Disconnected, 1)]
    [InlineData("reconnect,connect", ClientStatus.Initialized, 2)]
    [InlineData("connect,disconnect", ClientStatus.Disconnected, 1)]
    [InlineData("connect", ClientStatus.Initialized, 1)]
    [InlineData("dispose", ClientStatus.Disconnected, 1)]
    [InlineData("dispose,connect", ClientStatus.Disconnected, 1)]
    [InlineData("disconnect,connect,dispose", ClientStatus.Disconnected, 1)]
    public async Task LifecycleCalls_ShouldBeCarriedOut_WhenCalledByProcessing(
        string calls,
        ClientStatus expectedStatus,
        int expectedConnections)
    {
        await using ProcessingHarness harness = await ProcessingHarness.CreateAsync();

        await harness.ProcessAsync(async () => await harness.CallAsync(calls));

        await harness.WaitForAsync(expectedStatus, expectedConnections);
    }

    [Theory]
    [InlineData("disconnect", "connect", ClientStatus.Initialized, 2)]
    [InlineData("disconnect", "disconnect,connect", ClientStatus.Initialized, 2)]
    [InlineData("disconnect", "disconnect", ClientStatus.Disconnected, 1)]
    [InlineData("reconnect", "connect", ClientStatus.Initialized, 2)]
    [InlineData("reconnect", "disconnect", ClientStatus.Disconnected, 1)]
    [InlineData("reconnect", "disconnect,connect", ClientStatus.Initialized, 2)]
    [InlineData("disconnect", "connect,dispose", ClientStatus.Disconnected, 1)]
    [InlineData("reconnect", "dispose", ClientStatus.Disconnected, 1)]
    [InlineData("dispose", "disconnect,connect", ClientStatus.Disconnected, 1)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The task completes before the disposal")]
    public async Task LifecycleCalls_ShouldBeCarriedOut_WhenCalledByProcessingThatOngoingDisconnectWaitsFor(
        string ongoingCall,
        string calls,
        ClientStatus expectedStatus,
        int expectedConnections)
    {
        await using ProcessingHarness harness = await ProcessingHarness.CreateAsync();
        Task ongoingTask = Task.CompletedTask;

        await harness.ProcessAsync(async () =>
        {
            // By other code, not by the processing
            ongoingTask = DetachedTask.RunAsync(() => harness.CallAsync(ongoingCall).AsTask());
            await AsyncTestingUtil.WaitAsync(() => harness.Client.Status == ClientStatus.Disconnecting, Timeout);
            harness.Client.Status.ShouldBe(ClientStatus.Disconnecting);

            await harness.CallAsync(calls);
        });
        await ongoingTask.WaitAsync(Timeout);

        await harness.WaitForAsync(expectedStatus, expectedConnections);
    }

    // The handler doesn't return to its caller while it waits
    [Theory]
    [InlineData("disconnect", ClientStatus.Disconnected, 1)]
    [InlineData("reconnect", ClientStatus.Initialized, 2)]
    [InlineData("dispose", ClientStatus.Disconnected, 1)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The handlers complete before the disposal")]
    public async Task LifecycleCalls_ShouldBeCarriedOut_WhenDisconnectingHandlerBlocksUntilCallingProcessingReturns(
        string call,
        ClientStatus expectedStatus,
        int expectedConnections)
    {
        await using ProcessingHarness harness = await ProcessingHarness.CreateAsync();
        using ManualResetEventSlim processingReturned = new();
        bool isReleased = false;
        harness.Client.Disconnecting.AddHandler(_ =>
        {
            isReleased = processingReturned.Wait(Timeout);

            return ValueTask.CompletedTask;
        });

        await harness.ProcessAsync(async () =>
        {
            await harness.CallAsync(call);
            processingReturned.Set();
        });

        await harness.WaitForAsync(expectedStatus, expectedConnections);
        isReleased.ShouldBeTrue();
    }

    [Theory]
    [InlineData("disconnect,connect", "disconnect", ClientStatus.Disconnected, 1)]
    [InlineData("reconnect", "disconnect", ClientStatus.Disconnected, 1)]
    [InlineData("reconnect,disconnect", "connect", ClientStatus.Initialized, 2)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The handlers complete before the disposal")]
    public async Task LifecycleCalls_ShouldPrecedeLaterCallByOtherCode_WhenCalledByProcessing(
        string calls,
        string laterCall,
        ClientStatus expectedStatus,
        int expectedConnections)
    {
        await using ProcessingHarness harness = await ProcessingHarness.CreateAsync();
        Task laterTask = Task.CompletedTask;

        await harness.ProcessAsync(async () =>
        {
            await harness.CallAsync(calls);

            // By other code, which waits for the processing to complete: the call must be accepted before that
            TaskCompletionSource accepted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            laterTask = DetachedTask.RunAsync(async () =>
            {
                ValueTask call = harness.CallAsync(laterCall);
                accepted.SetResult();
                await call;
            });
            await accepted.Task;
        });
        await laterTask.WaitAsync(Timeout);

        await harness.WaitForAsync(expectedStatus, expectedConnections);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The function completes before the disposal")]
    public async Task LifecycleCalls_ShouldWait_WhenCalledByWorkOutlivingProcessing()
    {
        await using ProcessingHarness harness = await ProcessingHarness.CreateAsync();
        TaskCompletionSource releaseWork = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ConcurrentQueue<ClientStatus> statuses = new();
        Task work = Task.CompletedTask;

        await harness.ProcessAsync(() =>
        {
            work = Task.Run(async () =>
            {
                await releaseWork.Task;

                foreach (string call in new[] { "disconnect", "connect", "reconnect", "disconnect" })
                {
                    await harness.CallAsync(call);
                    statuses.Enqueue(harness.Client.Status);
                }
            });

            return Task.CompletedTask;
        });
        await harness.Incarnation.Dead.WaitAsync(Timeout);

        releaseWork.SetResult();
        await work.WaitAsync(Timeout);

        statuses.ShouldBe([ClientStatus.Disconnected, ClientStatus.Initialized, ClientStatus.Initialized, ClientStatus.Disconnected]);
        harness.Consumer.DidNotReceive().CancelProcessing(Arg.Any<CancellationToken>());
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The function completes before the disposal")]
    public async Task ConnectAsync_ShouldWaitForDisconnection_WhenCalledByWorkOutlivingProcessing()
    {
        await using ProcessingHarness harness = await ProcessingHarness.CreateAsync();
        Gate disconnectingGate = new();
        harness.Client.Disconnecting.AddHandler(_ => disconnectingGate.PassAsync());
        Task work = Task.CompletedTask;

        await harness.ProcessAsync(async () =>
        {
            await harness.Client.DisconnectAsync();
            work = Task.Run(async () =>
            {
                await harness.Incarnation.Dead;
                await harness.Client.ConnectAsync();
            });
        });
        await disconnectingGate.WaitUntilEnteredAsync();
        await harness.Incarnation.Dead.WaitAsync(Timeout);
        await Task.Delay(50);
        work.IsCompleted.ShouldBeFalse();

        disconnectingGate.Open();
        await work.WaitAsync(Timeout);

        harness.Client.Status.ShouldBe(ClientStatus.Initialized);
        harness.Client.ConnectCount.ShouldBe(2);
    }

    [Fact]
    public async Task DisconnectAsync_ShouldWait_WhenCalledByProcessingOfAnotherConsumer()
    {
        await using ProcessingHarness harness = await ProcessingHarness.CreateAsync();
        await using TestBrokerClient otherClient = new(Substitute.For<ISilverbackLogger>());
        await otherClient.ConnectAsync();
        ClientStatus? status = null;

        await harness.ProcessAsync(async () =>
        {
            await otherClient.DisconnectAsync();
            status = otherClient.Status;
        });

        status.ShouldBe(ClientStatus.Disconnected);
        harness.Client.Status.ShouldBe(ClientStatus.Initialized);
    }

    // The client of a consumer whose processing is awaited by the Disconnecting handler, like the one of the actual consumers
    private sealed class ProcessingHarness : IAsyncDisposable
    {
        private readonly CancellationTokenSource _processingTokenSource = new();

        private Task _processing = Task.CompletedTask;

        private ProcessingHarness()
        {
            Client = new TestBrokerClient(Substitute.For<ISilverbackLogger>());
            Client.Disconnecting.AddHandler(_ => new ValueTask(_processing.WaitAsync(Timeout)));
            ProcessingToken = _processingTokenSource.Token;
            Consumer = Substitute.For<RequestHandlingConsumer>();
            Consumer.Client.Returns(Client);
            Consumer.ProcessingToken.Returns(ProcessingToken);
            Incarnation = new ChannelIncarnation(Consumer);
        }

        public TestBrokerClient Client { get; }

        public RequestHandlingConsumer Consumer { get; }

        public CancellationToken ProcessingToken { get; }

        public ChannelIncarnation Incarnation { get; }

        public static async Task<ProcessingHarness> CreateAsync()
        {
            ProcessingHarness harness = new();
            await harness.Client.ConnectAsync();

            return harness;
        }

        public Task ProcessAsync(Func<Task> function)
        {
            TaskCompletionSource processingSet = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _processing = Incarnation.RunAsync(async () =>
            {
                await processingSet.Task;
                await function.Invoke();
            });
            processingSet.SetResult();

            return _processing.WaitAsync(Timeout);
        }

        public async ValueTask CallAsync(string calls)
        {
            foreach (string call in calls.Split(','))
            {
                await (call switch
                {
                    "connect" => Client.ConnectAsync(),
                    "disconnect" => Client.DisconnectAsync(),
                    "reconnect" => Client.ReconnectAsync(),
                    "dispose" => Client.DisposeAsync(),
                    _ => throw new ArgumentOutOfRangeException(nameof(calls))
                });
            }
        }

        public async Task WaitForAsync(ClientStatus expectedStatus, int expectedConnections)
        {
            await AsyncTestingUtil.WaitAsync(IsReached, Timeout);

            // Nothing tells when all the calls were carried out, since the processing doesn't wait for them
            await Task.Delay(50);
            Client.Status.ShouldBe(expectedStatus);
            Client.ConnectCount.ShouldBe(expectedConnections);

            bool IsReached() => Client.Status == expectedStatus && Client.ConnectCount == expectedConnections;
        }

        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync().AsTask().WaitAsync(Timeout);
            _processingTokenSource.Dispose();
        }
    }
}
