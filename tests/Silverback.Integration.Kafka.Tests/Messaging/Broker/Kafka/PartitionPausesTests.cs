// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Linq;
using Confluent.Kafka;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Broker.Kafka;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Messaging.Broker.Kafka;

public class PartitionPausesTests
{
    private static readonly TopicPartition Partition1 = new("topic", 1);

    private static readonly TopicPartition Partition2 = new("topic", 2);

    private static readonly TopicPartition Partition3 = new("topic", 3);

    private readonly IConfluentConsumerWrapper _client = Substitute.For<IConfluentConsumerWrapper>();

    private readonly List<string> _calls = [];

    private readonly PartitionPauses _pauses;

    private Exception? _exception;

    public PartitionPausesTests()
    {
        _client.When(client => client.Pause(Arg.Any<IEnumerable<TopicPartition>>()))
            .Do(call => OnCall("pause", call.Arg<IEnumerable<TopicPartition>>()));
        _client.When(client => client.Resume(Arg.Any<IEnumerable<TopicPartition>>()))
            .Do(call => OnCall("resume", call.Arg<IEnumerable<TopicPartition>>()));

        _pauses = new PartitionPauses(_client);
    }

    [Fact]
    public void Pause_ShouldPauseClientOnlyOnce_WhenPartitionIsPausedForManyReasons()
    {
        _pauses.Pause([Partition1, Partition1], PauseReasons.Restart);
        _pauses.Pause([Partition1, Partition2], PauseReasons.End);
        _pauses.Pause([Partition1], PauseReasons.End);

        _calls.ShouldBe(["pause 1", "pause 2"]);
        _pauses.GetReasons(Partition1).ShouldBe(PauseReasons.Restart | PauseReasons.End);
        _pauses.GetReasons(Partition2).ShouldBe(PauseReasons.End);
        _pauses.GetReasons(Partition3).ShouldBe(PauseReasons.None);
    }

    [Fact]
    public void Resume_ShouldResumeClient_WhenLastReasonIsRemoved()
    {
        _pauses.Pause([Partition1, Partition2], PauseReasons.Restart);
        _pauses.Pause([Partition1], PauseReasons.End);
        _calls.Clear();

        _pauses.Resume(ToDictionary(PauseReasons.Restart, Partition1)).ShouldBeEmpty();

        _calls.ShouldBeEmpty();
        _pauses.GetReasons(Partition1).ShouldBe(PauseReasons.End);

        _pauses.Resume(ToDictionary(PauseReasons.Restart | PauseReasons.End, Partition1, Partition2)).ShouldBe([Partition1, Partition2]);

        _calls.ShouldBe(["resume 1,2"]);
        _pauses.GetReasons(Partition1).ShouldBe(PauseReasons.None);
        _pauses.GetReasons(Partition2).ShouldBe(PauseReasons.None);
    }

    [Fact]
    public void PauseAndResume_ShouldNotCallClient_WhenNativePauseDoesNotChange()
    {
        _pauses.Pause([Partition1], PauseReasons.Restart);
        _calls.Clear();

        _pauses.Pause([Partition1], PauseReasons.User);
        _pauses.Resume(ToDictionary(PauseReasons.User, Partition1)).ShouldBeEmpty();
        _pauses.Pause([], PauseReasons.User);
        _pauses.Resume(ToDictionary(PauseReasons.User)).ShouldBeEmpty();

        _calls.ShouldBeEmpty();
        _pauses.GetReasons(Partition1).ShouldBe(PauseReasons.Restart);
    }

    [Fact]
    public void Resume_ShouldResumeClient_WhenPartitionIsNotPaused()
    {
        _pauses.Resume(ToDictionary(PauseReasons.User, Partition1)).ShouldBe([Partition1]);

        _calls.ShouldBe(["resume 1"]);
    }

    [Fact]
    public void PauseAndResume_ShouldNotChangeReasons_WhenClientFails()
    {
        _pauses.Pause([Partition1], PauseReasons.Restart);
        _exception = new KafkaException(ErrorCode.Local_Fail);

        Should.Throw<KafkaException>(() => _pauses.Pause([Partition1, Partition2], PauseReasons.End));
        Should.Throw<KafkaException>(() => _pauses.Resume(ToDictionary(PauseReasons.Restart, Partition1)));

        _pauses.GetReasons(Partition1).ShouldBe(PauseReasons.Restart);
        _pauses.GetReasons(Partition2).ShouldBe(PauseReasons.None);
    }

    [Fact]
    public void PauseAndResume_ShouldChangeReasonsOfOtherPartitions_WhenClientFailsForOnePartition()
    {
        _pauses.Pause([Partition3], PauseReasons.Restart);
        _exception = CreatePartitionException(Partition1, Partition2);

        Should.Throw<TopicPartitionException>(() => _pauses.Pause([Partition1, Partition2, Partition3], PauseReasons.End));

        _pauses.GetReasons(Partition1).ShouldBe(PauseReasons.End);
        _pauses.GetReasons(Partition2).ShouldBe(PauseReasons.None);
        _pauses.GetReasons(Partition3).ShouldBe(PauseReasons.Restart | PauseReasons.End);

        _exception = CreatePartitionException(Partition1, Partition3);

        Should.Throw<TopicPartitionException>(() =>
            _pauses.Resume(ToDictionary(PauseReasons.Restart | PauseReasons.End, Partition1, Partition3)));

        _pauses.GetReasons(Partition1).ShouldBe(PauseReasons.None);
        _pauses.GetReasons(Partition3).ShouldBe(PauseReasons.Restart | PauseReasons.End);
    }

    [Fact]
    public void Clear_ShouldForgetReasonsWithoutResuming()
    {
        _pauses.Pause([Partition1], PauseReasons.User);
        _calls.Clear();

        _pauses.Clear();

        _pauses.GetReasons(Partition1).ShouldBe(PauseReasons.None);
        _calls.ShouldBeEmpty();
    }

    private static Dictionary<TopicPartition, PauseReasons> ToDictionary(PauseReasons reasons, params TopicPartition[] partitions) =>
        partitions.ToDictionary(partition => partition, _ => reasons);

    private static TopicPartitionException CreatePartitionException(TopicPartition partition, TopicPartition failedPartition) =>
        new(
        [
            new TopicPartitionError(partition, new Error(ErrorCode.NoError)),
            new TopicPartitionError(failedPartition, new Error(ErrorCode.Local_UnknownPartition))
        ]);

    private void OnCall(string name, IEnumerable<TopicPartition> partitions)
    {
        _calls.Add($"{name} {string.Join(',', partitions.Select(partition => partition.Partition.Value))}");

        if (_exception != null)
            throw _exception;
    }
}
