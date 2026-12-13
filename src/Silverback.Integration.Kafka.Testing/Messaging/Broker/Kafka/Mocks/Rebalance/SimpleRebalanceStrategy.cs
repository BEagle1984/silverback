// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Collections.Generic;
using System.Linq;
using Confluent.Kafka;
using Silverback.Util;

namespace Silverback.Messaging.Broker.Kafka.Mocks.Rebalance;

internal class SimpleRebalanceStrategy : IRebalanceStrategy
{
    public RebalanceResult Rebalance(
        IReadOnlyList<TopicPartition> partitionsToAssign,
        IReadOnlyList<SubscriptionPartitionAssignment> partitionAssignments)
    {
        Dictionary<IMockedConfluentConsumer, IReadOnlyCollection<TopicPartition>> revokedPartitions = [];

        foreach (SubscriptionPartitionAssignment assignment in partitionAssignments)
        {
            if (assignment.Partitions.Count > 0)
                revokedPartitions[assignment.Consumer] = [.. assignment.Partitions]; // Clone via [.. ]

            assignment.Partitions.Clear();
        }

        IEnumerable<IGrouping<string, TopicPartition>> partitionsByTopic =
            partitionsToAssign.GroupBy(topicPartition => topicPartition.Topic);

        foreach (IGrouping<string, TopicPartition> topicPartitions in partitionsByTopic)
        {
            List<SubscriptionPartitionAssignment> partitionAssignmentsForTopic =
                [.. partitionAssignments.Where(assignment => assignment.IsSubscribedTo(topicPartitions.Key))];

            // The consumers might be changing their subscription, which triggers another rebalance
            if (partitionAssignmentsForTopic.Count == 0)
                continue;

            AssignTopicPartitions(topicPartitions, partitionAssignmentsForTopic);
        }

        Dictionary<IMockedConfluentConsumer, IReadOnlyCollection<TopicPartition>> assignedPartitions =
            partitionAssignments
                .Where(assignment => assignment.Partitions.Count > 0)
                .ToDictionary(
                    assignment => assignment.Consumer,
                    assignment => assignment.Partitions.AsReadOnlyCollection());

        return new RebalanceResult(assignedPartitions, revokedPartitions);
    }

    private static void AssignTopicPartitions(
        IEnumerable<TopicPartition> topicPartitions,
        List<SubscriptionPartitionAssignment> partitionAssignments)
    {
        int index = -1;

        foreach (TopicPartition topicPartition in topicPartitions)
        {
            if (++index >= partitionAssignments.Count)
                index = 0;

            partitionAssignments[index].Partitions.Add(topicPartition);
        }
    }
}
