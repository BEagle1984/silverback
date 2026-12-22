// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks;
using Confluent.Kafka;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Configuration.Kafka;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Messaging.Broker;

public partial class KafkaConsumerTests
{
    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The function completes before the disposal")]
    public async Task RollbackAsync_ShouldNotFlowCurrentIncarnationIntoRestart()
    {
        await using LifecycleHarness harness = new();
        TaskCompletionSource<ChannelIncarnation?> firstAttempt = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<ChannelIncarnation?> secondAttempt = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<ChannelIncarnation?> seek = new(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Client.When(client => client.Seek(Arg.Any<TopicPartitionOffset>())).Do(_ => seek.TrySetResult(ChannelIncarnation.Current));

        harness.OnMessage = async (offset, _) =>
        {
            if (firstAttempt.TrySetResult(ChannelIncarnation.Current))
                await harness.Consumer.RollbackAsync(offset);
            else
                secondAttempt.TrySetResult(ChannelIncarnation.Current);
        };

        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        ChannelIncarnation? currentInRestart = await seek.Task.WaitAsync(Timeout);
        await LifecycleHarness.WaitUntilAsync(() => !harness.Resumes.IsEmpty);
        await harness.DeliverAsync((0, 0));

        currentInRestart.ShouldBeNull();
        ChannelIncarnation firstIncarnation = (await firstAttempt.Task.WaitAsync(Timeout)).ShouldNotBeNull();
        (await secondAttempt.Task.WaitAsync(Timeout)).ShouldNotBeNull().ShouldNotBe(firstIncarnation);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The function completes before the disposal")]
    public async Task CommitAsync_ShouldNotFlowCurrentIncarnationIntoCaughtUpNotification()
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CatchUpMode = CatchUpMode.KeepConsuming });
        TaskCompletionSource<ChannelIncarnation?> caughtUp = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> releaseCommit = NewSignal();
        ChannelIncarnation? currentInCommit = null;
        harness.CaughtUpCallback.OnConsumerCaughtUpAsync(Arg.Any<KafkaConsumer>()).Returns(_ =>
        {
            caughtUp.TrySetResult(ChannelIncarnation.Current);

            return Task.CompletedTask;
        });

        harness.OnMessage = async (offset, cancellationToken) =>
        {
            await releaseCommit.Task.WaitAsync(Timeout, cancellationToken);
            currentInCommit = ChannelIncarnation.Current;
            await harness.Consumer.CommitAsync(offset);
        };

        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await harness.DeliverEndOfPartitionAsync(0, 1);
        releaseCommit.TrySetResult(true);

        (await caughtUp.Task.WaitAsync(Timeout)).ShouldBeNull();
        currentInCommit.ShouldNotBeNull();
    }
}
