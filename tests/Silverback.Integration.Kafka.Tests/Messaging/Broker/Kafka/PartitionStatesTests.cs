// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Linq;
using Confluent.Kafka;
using Shouldly;
using Silverback.Messaging.Broker.Kafka;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Messaging.Broker.Kafka;

public class PartitionStatesTests
{
    private static readonly TopicPartition Partition0 = new("topic", 0);

    private static readonly TopicPartition Partition1 = new("topic", 1);

    private static readonly TopicPartition Partition2 = new("topic", 2);

    [Fact]
    public void GetOrAdd_ShouldReturnSameState_UntilCleared()
    {
        PartitionStates partitions = new(true);
        PartitionState partition = partitions.GetOrAdd(Partition0);

        partition.TopicPartition.ShouldBe(Partition0);
        partitions.GetOrAdd(new TopicPartition("topic", 0)).ShouldBeSameAs(partition);
        partitions.GetOrAdd(Partition1).ShouldNotBeSameAs(partition);
        partitions.All.Select(state => state.TopicPartition).ShouldBe([Partition0, Partition1]);

        partitions.Clear();

        partitions.All.ShouldBeEmpty();
        partitions.GetOrAdd(Partition0).ShouldNotBeSameAs(partition);
    }

    [Fact]
    public void Assigned_ShouldReturnCopy()
    {
        PartitionStates partitions = CreateWithAssignedPartitions(true);

        foreach (PartitionState partition in partitions.Assigned)
        {
            partition.Unassign();
            partitions.GetOrAdd(new TopicPartition("other", partition.TopicPartition.Partition));
        }

        partitions.Assigned.ShouldBeEmpty();
        partitions.All.Count.ShouldBe(5);
    }

    [Theory]
    [InlineData(true, 0, "0")]
    [InlineData(true, 2, "")]
    [InlineData(false, 0, "0,1")]
    [InlineData(false, 2, "0,1")]
    public void GetAssigned_ShouldReturnPartitionsReadBySameChannel(bool processPartitionsIndependently, int partition, string expectedPartitions)
    {
        PartitionStates partitions = CreateWithAssignedPartitions(processPartitionsIndependently);

        string.Join(',', partitions.GetAssigned(new TopicPartition("topic", partition)).Select(state => state.TopicPartition.Partition.Value))
            .ShouldBe(expectedPartitions);
    }

    // The third one is known, but not assigned
    private static PartitionStates CreateWithAssignedPartitions(bool processPartitionsIndependently)
    {
        PartitionStates partitions = new(processPartitionsIndependently);
        partitions.GetOrAdd(Partition0).Assign(0);
        partitions.GetOrAdd(Partition1).Assign(0);
        partitions.GetOrAdd(Partition2);

        return partitions;
    }
}
