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
    private readonly PartitionState _partition1 = new(new TopicPartition("topic", 1), false);

    private readonly PartitionState _partition2 = new(new TopicPartition("topic", 2), false);

    private readonly PartitionState _partition3 = new(new TopicPartition("topic", 3), false);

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
        _pauses.Pause([_partition1, _partition1], PauseReasons.Restart);
        _pauses.Pause([_partition1, _partition2], PauseReasons.End);
        _pauses.Pause([_partition1], PauseReasons.End);

        _calls.ShouldBe(["pause 1", "pause 2"]);
        _partition1.PauseReasons.ShouldBe(PauseReasons.Restart | PauseReasons.End);
        _partition2.PauseReasons.ShouldBe(PauseReasons.End);
        _partition3.PauseReasons.ShouldBe(PauseReasons.None);
    }

    [Fact]
    public void Resume_ShouldResumeClient_WhenLastReasonIsRemoved()
    {
        _pauses.Pause([_partition1, _partition2], PauseReasons.Restart);
        _pauses.Pause([_partition1], PauseReasons.End);
        _calls.Clear();

        _pauses.Resume(ToDictionary(PauseReasons.Restart, _partition1)).ShouldBeEmpty();

        _calls.ShouldBeEmpty();
        _partition1.PauseReasons.ShouldBe(PauseReasons.End);

        _pauses.Resume(ToDictionary(PauseReasons.Restart | PauseReasons.End, _partition1, _partition2)).ShouldBe([_partition1, _partition2]);

        _calls.ShouldBe(["resume 1,2"]);
        _partition1.PauseReasons.ShouldBe(PauseReasons.None);
        _partition2.PauseReasons.ShouldBe(PauseReasons.None);
    }

    [Fact]
    public void PauseAndResume_ShouldNotCallClient_WhenNativePauseDoesNotChange()
    {
        _pauses.Pause([_partition1], PauseReasons.Restart);
        _calls.Clear();

        _pauses.Pause([_partition1], PauseReasons.User);
        _pauses.Resume(ToDictionary(PauseReasons.User, _partition1)).ShouldBeEmpty();
        _pauses.Pause([], PauseReasons.User);
        _pauses.Resume(ToDictionary(PauseReasons.User)).ShouldBeEmpty();

        _calls.ShouldBeEmpty();
        _partition1.PauseReasons.ShouldBe(PauseReasons.Restart);
    }

    [Fact]
    public void Resume_ShouldResumeClient_WhenPartitionIsNotPaused()
    {
        _pauses.Resume(ToDictionary(PauseReasons.User, _partition1)).ShouldBe([_partition1]);

        _calls.ShouldBe(["resume 1"]);
    }

    [Fact]
    public void PauseAndResume_ShouldNotChangeReasons_WhenClientFails()
    {
        _pauses.Pause([_partition1], PauseReasons.Restart);
        _exception = new KafkaException(ErrorCode.Local_Fail);

        Should.Throw<KafkaException>(() => _pauses.Pause([_partition1, _partition2], PauseReasons.End));
        Should.Throw<KafkaException>(() => _pauses.Resume(ToDictionary(PauseReasons.Restart, _partition1)));

        _partition1.PauseReasons.ShouldBe(PauseReasons.Restart);
        _partition2.PauseReasons.ShouldBe(PauseReasons.None);
    }

    [Fact]
    public void PauseAndResume_ShouldChangeReasonsOfOtherPartitions_WhenClientFailsForOnePartition()
    {
        _pauses.Pause([_partition3], PauseReasons.Restart);
        _exception = CreatePartitionException(_partition1, _partition2);

        Should.Throw<TopicPartitionException>(() => _pauses.Pause([_partition1, _partition2, _partition3], PauseReasons.End));

        _partition1.PauseReasons.ShouldBe(PauseReasons.End);
        _partition2.PauseReasons.ShouldBe(PauseReasons.None);
        _partition3.PauseReasons.ShouldBe(PauseReasons.Restart | PauseReasons.End);

        _exception = CreatePartitionException(_partition1, _partition3);

        Should.Throw<TopicPartitionException>(() =>
            _pauses.Resume(ToDictionary(PauseReasons.Restart | PauseReasons.End, _partition1, _partition3)));

        _partition1.PauseReasons.ShouldBe(PauseReasons.None);
        _partition3.PauseReasons.ShouldBe(PauseReasons.Restart | PauseReasons.End);
    }

    [Theory]
    [InlineData("None", "Restart", "pause 1")]
    [InlineData("User", "User, Restart", "")]
    [InlineData("User", "User", "")]
    [InlineData("None", "None", "")]
    [InlineData("User, Restart, End", "User", "")]
    [InlineData("Restart, End", "None", "resume 1")]
    public void Change_ShouldReplaceReasons(string reasons, string newReasons, string expectedCall)
    {
        _partition1.PauseReasons = Enum.Parse<PauseReasons>(reasons);

        _pauses.Change(_partition1, Enum.Parse<PauseReasons>(newReasons));

        string.Join(';', _calls).ShouldBe(expectedCall);
        _partition1.PauseReasons.ShouldBe(Enum.Parse<PauseReasons>(newReasons));
    }

    private static Dictionary<PartitionState, PauseReasons> ToDictionary(PauseReasons reasons, params PartitionState[] partitions) =>
        partitions.ToDictionary(partition => partition, _ => reasons);

    private static TopicPartitionException CreatePartitionException(PartitionState partition, PartitionState failedPartition) =>
        new(
        [
            new TopicPartitionError(partition.TopicPartition, new Error(ErrorCode.NoError)),
            new TopicPartitionError(failedPartition.TopicPartition, new Error(ErrorCode.Local_UnknownPartition))
        ]);

    private void OnCall(string name, IEnumerable<TopicPartition> partitions)
    {
        _calls.Add($"{name} {string.Join(',', partitions.Select(partition => partition.Partition.Value))}");

        if (_exception != null)
            throw _exception;
    }
}
