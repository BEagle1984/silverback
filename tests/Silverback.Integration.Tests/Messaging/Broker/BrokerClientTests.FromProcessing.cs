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
        harness.Incarnation.IsDisconnectRequested.ShouldBeTrue();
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
        ClientStatus? status = null;

        harness.Client.Initialized.AddHandler(_ =>
        {
            currentInConnect = ChannelIncarnation.Current;
            return ValueTask.CompletedTask;
        });

        await harness.ProcessAsync(async () =>
        {
            await harness.Client.ConnectAsync();
            status = harness.Client.Status;
        });

        status.ShouldBe(ClientStatus.Initialized);
        currentInConnect.ShouldBeNull();
    }

    [Theory]
    [InlineData("disconnect,connect", ClientStatus.Disconnected, 1)]
    [InlineData("disconnect,connect,disconnect", ClientStatus.Disconnected, 1)]
    [InlineData("reconnect,disconnect", ClientStatus.Disconnected, 1)]
    [InlineData("disconnect,reconnect", ClientStatus.Disconnected, 1)]
    [InlineData("reconnect,connect", ClientStatus.Initialized, 2)]
    [InlineData("connect,disconnect", ClientStatus.Disconnected, 1)]
    [InlineData("connect", ClientStatus.Initialized, 1)]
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
    [InlineData("disconnect", "connect", ClientStatus.Disconnected, 1)]
    [InlineData("disconnect", "disconnect,connect", ClientStatus.Disconnected, 1)]
    [InlineData("disconnect", "disconnect", ClientStatus.Disconnected, 1)]
    [InlineData("reconnect", "connect", ClientStatus.Initialized, 2)]
    [InlineData("reconnect", "disconnect", ClientStatus.Disconnected, 1)]
    [InlineData("reconnect", "disconnect,connect", ClientStatus.Initialized, 2)]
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

    [Theory]
    [InlineData("disconnect,connect", "disconnect", ClientStatus.Disconnected, 1)]
    [InlineData("reconnect", "disconnect", ClientStatus.Disconnected, 1)]
    [InlineData("reconnect,disconnect", "connect", ClientStatus.Initialized, 2)]
    public async Task LifecycleCalls_ShouldPrecedeLaterCallByOtherCode_WhenCalledByProcessing(
        string calls,
        string laterCall,
        ClientStatus expectedStatus,
        int expectedConnections)
    {
        await using ProcessingHarness harness = await ProcessingHarness.CreateAsync();

        await harness.ProcessAsync(async () =>
        {
            await harness.CallAsync(calls);

            // By other code, not by the processing
            await DetachedTask.RunAsync(() => harness.CallAsync(laterCall).AsTask());
        });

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
        await AsyncTestingUtil.WaitAsync(() => !harness.Incarnation.HasPendingTasks, Timeout);
        harness.Incarnation.HasPendingTasks.ShouldBeFalse();

        releaseWork.SetResult();
        await work.WaitAsync(Timeout);

        statuses.ShouldBe([ClientStatus.Disconnected, ClientStatus.Initialized, ClientStatus.Initialized, ClientStatus.Disconnected]);
        harness.Consumer.DidNotReceive().CancelProcessing(Arg.Any<CancellationToken>());
        harness.Incarnation.IsDisconnectRequested.ShouldBeFalse();
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The function completes before the disposal")]
    public async Task ConnectAsync_ShouldBeIgnored_WhenCalledByWorkOutlivingProcessingThatDisconnectingHandlerWaitsFor()
    {
        await using ProcessingHarness harness = await ProcessingHarness.CreateAsync();
        TaskCompletionSource releaseWork = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task work = Task.CompletedTask;

        // User code, waiting for the work started by the processing
        harness.Client.Disconnecting.AddHandler(_ => new ValueTask(work.WaitAsync(Timeout)));

        await harness.ProcessAsync(async () =>
        {
            TaskCompletionSource disconnectCalled = new(TaskCreationOptions.RunContinuationsAsynchronously);
            work = Task.Run(async () =>
            {
                await harness.Client.DisconnectAsync();
                disconnectCalled.SetResult();

                await releaseWork.Task;
                await harness.Client.ConnectAsync();
            });
            await disconnectCalled.Task;
        });
        await AsyncTestingUtil.WaitAsync(() => !harness.Incarnation.HasPendingTasks, Timeout);
        harness.Incarnation.HasPendingTasks.ShouldBeFalse();

        releaseWork.SetResult();
        await work.WaitAsync(Timeout);

        await harness.WaitForAsync(ClientStatus.Disconnected, 1);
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
            await Client.DisposeAsync();
            _processingTokenSource.Dispose();
        }
    }
}
