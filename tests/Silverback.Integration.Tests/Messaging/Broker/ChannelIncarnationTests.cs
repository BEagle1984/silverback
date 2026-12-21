// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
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

        incarnation.GetPendingTasks().ShouldBe([task1, task2], true);

        release1.SetResult();
        await AsyncTestingUtil.WaitAsync(() => incarnation.GetPendingTasks().Count == 1, Timeout);
        incarnation.GetPendingTasks().ShouldBe([task2]);

        // A failed task is completed as well
        release2.SetException(new InvalidOperationException("test"));
        await Should.ThrowAsync<InvalidOperationException>(task2.WaitAsync(Timeout));
        await AsyncTestingUtil.WaitAsync(() => incarnation.GetPendingTasks().Count == 0, Timeout);
        incarnation.GetPendingTasks().ShouldBeEmpty();
    }

    [Fact]
    public async Task RunAsync_ShouldTrackTaskBeforeStartingIt()
    {
        ChannelIncarnation incarnation = new(Substitute.For<IConsumer>());
        int untrackedCount = 0;

        // Repeated, since a task tracked too late would only sometimes be executed before
        for (int i = 0; i < 10_000; i++)
        {
            await incarnation.RunAsync(() =>
            {
                if (incarnation.GetPendingTasks().Count == 0)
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

        await AsyncTestingUtil.WaitAsync(() => incarnation.GetPendingTasks().Count == 0, Timeout);
        incarnation.GetPendingTasks().ShouldBeEmpty();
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
}
