// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Confluent.Kafka;
using Shouldly;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Kafka;
using Silverback.Messaging.Configuration.Kafka;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Messaging.Broker;

public partial class KafkaConsumerTests
{
    // The second record is being processed until it's released
    [Theory]
    [InlineData("pause,rollback,release", true)]
    [InlineData("rollback,pause,release", true)]
    [InlineData("rollback,pause,poll,release", true)]
    [InlineData("rollback,pause,resume,release", false)]
    [InlineData("pause,rollback,resume,release", false)]
    [InlineData("pause,rollback,release,resume", false)]
    [InlineData("pause,seek,release", true)]
    [InlineData("seek,pause,release", true)]
    [InlineData("pause,seek,release,resume", false)]
    [InlineData("pause,seek,resume,release", false)]
    [InlineData("seek,pause,resume,release", false)]
    [InlineData("pause,stop,start,release", true)]
    [InlineData("pause,stop,resume,start,release", false)]
    [InlineData("stop,pause,start,release", true)]
    [InlineData("stop,start,pause,release", true)]
    [InlineData("stop,start,pause,poll,release", true)]
    [InlineData("stop,pause,seek,start,release", true)]
    [InlineData("stop,pause,seek,resume,start,release", false)]
    [InlineData("stop,pause,seek,start,release,resume", false)]
    [InlineData("stop,start,pause,seek,resume,release", false)]
    [InlineData("rollback,seek,release", false)]
    [InlineData("seek,rollback,release", false)]
    [InlineData("pause,rollback,release", true, CatchUpMode.KeepConsuming)]
    [InlineData("pause,seek,release", true, CatchUpMode.KeepConsuming)]
    public async Task Pause_ShouldLastUntilResume_WhenChannelIsRestarted(
        string steps,
        bool isPaused,
        CatchUpMode catchUpMode = CatchUpMode.None)
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CatchUpMode = catchUpMode });
        TopicPartition partition = LifecycleHarness.ToTopicPartition(0);
        Gate processing = HoldFirstDelivery(harness, 0, 1);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0), (0, 1), (0, 2));
        await processing.Started.Task.WaitAsync(Timeout);

        foreach (string step in steps.Split(','))
        {
            switch (step)
            {
                case "pause":
                    harness.Consumer.Pause([partition]);
                    break;
                case "resume":
                    bool isRestarting = harness.GetChannel(0) is { IsEnding: true, IsStopRequested: false };
                    harness.Consumer.Resume([partition]);

                    // Otherwise the records that no channel can take would be fetched
                    if (isRestarting)
                        harness.Paused.ShouldBe([partition]);

                    break;
                case "rollback":
                    await harness.Consumer.RollbackAsync(harness.Handled.Last());
                    break;
                case "seek":
                    harness.Seek(ToOffset(0, 1));
                    break;
                case "stop":
                    await harness.Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);
                    break;
                case "start":
                    await StartAndPollAsync(harness);
                    break;
                case "poll":
                    // Returned right before the partition was paused
                    await harness.PollAsync(() => CreatePolledResult(0, 3));
                    break;
                case "release":
                    processing.Release.TrySetResult(true);
                    await harness.WaitUntilRestartedAsync();
                    break;
            }
        }

        harness.Paused.ShouldBe(isPaused ? [partition] : []);

        if (isPaused)
        {
            harness.Consumer.Resume([partition]);
            harness.Paused.ShouldBeEmpty();
        }

        harness.Seeks.Last().ShouldBe(ToOffset(0, 1));

        await harness.DeliverAsync((0, 1), (0, 2));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 3);

        harness.Handled.Select(offset => offset.Offset.Value).ShouldBe([0L, 1L, 1L, 2L]);
        harness.Errors.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(End)]
    [InlineData(Beginning)]
    public async Task Pause_ShouldLastUntilResume_WhenPartitionIsSoughtToOffsetLookedUpByClient(long offset)
    {
        await using LifecycleHarness harness = new();
        TopicPartition partition = LifecycleHarness.ToTopicPartition(0);
        await harness.StartAsync(0);
        await harness.DeliverAsync((0, 0));
        await LifecycleHarness.WaitUntilAsync(() => harness.HandlerCommits.Count == 1);
        harness.Consumer.Pause([partition]);

        harness.Seek(ToOffset(0, offset));
        await harness.WaitUntilRestartedAsync();

        harness.Paused.ShouldBe([partition]);
        harness.Resumes.ShouldBeEmpty();

        harness.Consumer.Resume([partition]);

        harness.Paused.ShouldBeEmpty();
        harness.Errors.ShouldBeEmpty();
    }

    [Fact]
    public async Task Pause_ShouldLastUntilResume_WhenPartitionIsReassigned()
    {
        await using LifecycleHarness harness = new();
        TopicPartition partition = LifecycleHarness.ToTopicPartition(0);
        await harness.StartAsync(0, 1);

        harness.Consumer.Pause([partition]);
        await harness.PollAsync(() =>
        {
            harness.Revoke(0, 1);
            harness.AssignOffsets([ToOffset(0, 5), ToOffset(1, 5)]);

            return null;
        });

        harness.Paused.ShouldBe([partition]);
    }

    [Fact]
    public async Task Resume_ShouldResumePartition_WhenItWasPausedViaClient()
    {
        await using LifecycleHarness harness = new();
        TopicPartition partition = LifecycleHarness.ToTopicPartition(0);
        await harness.StartAsync(0);
        harness.Consumer.Client.Pause([partition]);

        harness.Consumer.Resume([partition]);

        harness.Resumes.ShouldBe([partition]);
        harness.Paused.ShouldBeEmpty();
    }

    [Fact]
    public async Task PauseAndResume_ShouldThrow_WhenClientIsDisconnected()
    {
        await using LifecycleHarness harness = new();
        TopicPartition partition = LifecycleHarness.ToTopicPartition(0);
        await harness.StartAsync(0);
        harness.Consumer.Pause([partition]);
        harness.Status = ClientStatus.Disconnected;

        // Even if there's nothing to pause or resume: the pause is lost by the next connection
        Should.Throw<InvalidOperationException>(() => harness.Consumer.Pause([partition]));
        Should.Throw<InvalidOperationException>(() => harness.Consumer.Pause([]));
        Should.Throw<InvalidOperationException>(() => harness.Consumer.Resume([partition]));
        Should.Throw<InvalidOperationException>(() => harness.Consumer.Resume([]));

        GetPauses(harness.Consumer).GetReasons(partition).ShouldBe(PauseReasons.User);
    }

    [Fact]
    public async Task PauseAndResume_ShouldIgnoreRepeatedPartitions()
    {
        await using LifecycleHarness harness = new();
        TopicPartition partition = LifecycleHarness.ToTopicPartition(0);
        await harness.StartAsync(0);

        harness.Consumer.Pause([partition, partition]);
        harness.Paused.ShouldBe([partition]);

        harness.Consumer.Resume([partition, partition]);
        harness.Paused.ShouldBeEmpty();
    }

    [Fact]
    public async Task PauseAndResume_ShouldBeForwardedToClient_WhenPartitionIsNotAssigned()
    {
        await using LifecycleHarness harness = new();
        TopicPartition partition = LifecycleHarness.ToTopicPartition(1);
        await harness.StartAsync(0);

        harness.Consumer.Pause([partition]);
        harness.Paused.ShouldBe([partition]);

        harness.Consumer.Resume([partition]);
        harness.Paused.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("rollback")]
    [InlineData("rollback,seek")]
    [InlineData("seek")]
    [InlineData("stop")]
    [InlineData("")]
    public async Task Resume_ShouldLiftPauseAtEnd(string steps)
    {
        await using LifecycleHarness harness = new(configuration => configuration with { CatchUpMode = CatchUpMode.Disconnect });
        TopicPartition partition = LifecycleHarness.ToTopicPartition(0);
        Gate processing = HoldFirstDelivery(harness, 0, 1);
        await harness.StartAsync(0, 1);
        await harness.DeliverAsync((0, 0), (0, 1));
        await harness.DeliverEndOfPartitionAsync(0, 2);
        await processing.Started.Task.WaitAsync(Timeout);
        PartitionPauses pauses = GetPauses(harness.Consumer);

        pauses.GetReasons(partition).ShouldBe(PauseReasons.End);

        foreach (string step in steps.Split(','))
        {
            switch (step)
            {
                case "rollback":
                    await harness.Consumer.RollbackAsync(harness.Handled.Last());
                    break;
                case "seek":
                    harness.Seek(ToOffset(0, 0));
                    break;
                case "stop":
                    await harness.Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);
                    break;
            }
        }

        harness.Consumer.Resume([partition]);

        pauses.GetReasons(partition).HasFlag(PauseReasons.End).ShouldBeFalse();

        processing.Release.TrySetResult(true);
    }

    [Fact]
    public async Task Resume_ShouldResumeCaughtUpPartition_WhenMessageOfSharedChannelIsRetried()
    {
        await using LifecycleHarness harness = new(configuration => configuration with
        {
            CatchUpMode = CatchUpMode.Disconnect,
            ProcessPartitionsIndependently = false
        });
        TopicPartition caughtUpPartition = LifecycleHarness.ToTopicPartition(1);
        Gate processing = HoldFirstDelivery(harness, 0, 0);
        await harness.StartAsync(0, 1);
        await harness.DeliverEndOfPartitionAsync(1, 0);
        await LifecycleHarness.WaitUntilAsync(() => harness.Paused.Contains(caughtUpPartition));
        await harness.DeliverAsync((0, 0));
        await processing.Started.Task.WaitAsync(Timeout);
        await harness.Consumer.RollbackAsync(harness.Handled.Single());

        harness.Consumer.Resume([caughtUpPartition]);
        processing.Release.TrySetResult(true);
        await harness.WaitUntilRestartedAsync();

        // It has nothing to be consumed again, so it doesn't reach its end again either
        harness.IsPartitionCaughtUp(1).ShouldBeTrue();
        harness.Paused.ShouldBeEmpty();
        harness.Errors.ShouldBeEmpty();
    }

    private static PartitionPauses GetPauses(KafkaConsumer consumer) => typeof(KafkaConsumer)
        .GetField("_pauses", BindingFlags.Instance | BindingFlags.NonPublic)
        .ShouldNotBeNull()
        .GetValue(consumer)
        .ShouldBeOfType<PartitionPauses>();
}
