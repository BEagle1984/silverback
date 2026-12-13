// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Collections.Generic;
using System.Linq;
using Confluent.Kafka;
using Silverback.Util;

namespace Silverback.Messaging.Broker.Kafka.Mocks.Rebalance;

internal class CooperativeStickyRebalanceStrategy : IRebalanceStrategy
{
    public RebalanceResult Rebalance(
        IReadOnlyList<TopicPartition> partitionsToAssign,
        IReadOnlyList<SubscriptionPartitionAssignment> partitionAssignments)
    {
        Dictionary<IMockedConfluentConsumer, List<TopicPartition>> assignedPartitions = [];
        Dictionary<IMockedConfluentConsumer, List<TopicPartition>> revokedPartitions = [];

        foreach (SubscriptionPartitionAssignment assignment in partitionAssignments)
        {
            RevokeUnsubscribedPartitions(assignment, revokedPartitions);
        }

        IEnumerable<IGrouping<string, TopicPartition>> partitionsByTopic =
            partitionsToAssign.GroupBy(topicPartition => topicPartition.Topic);

        foreach (IGrouping<string, TopicPartition> topicPartitions in partitionsByTopic)
        {
            List<SubscriptionPartitionAssignment> partitionAssignmentsForTopic = [.. partitionAssignments.Where(assignment => assignment.IsSubscribedTo(topicPartitions.Key))];

            // The consumers might be changing their subscription, which triggers another rebalance
            if (partitionAssignmentsForTopic.Count == 0)
                continue;

            AssignTopicPartitions(
                [.. topicPartitions],
                partitionAssignmentsForTopic,
                assignedPartitions,
                revokedPartitions);
        }

        return new RebalanceResult(
            assignedPartitions.ToDictionary(pair => pair.Key, pair => pair.Value.AsReadOnlyCollection()),
            revokedPartitions.ToDictionary(pair => pair.Key, pair => pair.Value.AsReadOnlyCollection()));
    }

    private static void RevokeUnsubscribedPartitions(
        SubscriptionPartitionAssignment assignment,
        Dictionary<IMockedConfluentConsumer, List<TopicPartition>> revokedPartitions)
    {
        List<TopicPartition> unsubscribedPartitions =
            [.. assignment.Partitions.Where(topicPartition => !assignment.IsSubscribedTo(topicPartition.Topic))];

        if (unsubscribedPartitions.Count == 0)
            return;

        revokedPartitions.GetOrAddDefault(assignment.Consumer).AddRange(unsubscribedPartitions);
        unsubscribedPartitions.ForEach(topicPartition => assignment.Partitions.Remove(topicPartition));
    }

    private static void AssignTopicPartitions(
        IReadOnlyCollection<TopicPartition> topicPartitions,
        List<SubscriptionPartitionAssignment> partitionAssignments,
        Dictionary<IMockedConfluentConsumer, List<TopicPartition>> assignedPartitions,
        Dictionary<IMockedConfluentConsumer, List<TopicPartition>> revokedPartitions)
    {
        HashSet<TopicPartition> topicPartitionsSet = [.. topicPartitions];
        List<TopicPartition> unassignedPartitions =
        [
            .. topicPartitions
                .Where(topicPartition =>
                    partitionAssignments.All(assignment => !assignment.Partitions.Contains(topicPartition)))
        ];

        int partitionsPerConsumer = topicPartitions.Count / partitionAssignments.Count;

        foreach (SubscriptionPartitionAssignment assignment in partitionAssignments)
        {
            while (CountAssignedPartitions(assignment, topicPartitionsSet) < partitionsPerConsumer)
            {
                if (!AssignUnassignedPartition(assignment, unassignedPartitions, assignedPartitions))
                {
                    MoveAssignedPartition(
                        assignment,
                        partitionAssignments,
                        topicPartitionsSet,
                        partitionsPerConsumer,
                        assignedPartitions,
                        revokedPartitions);
                }
            }
        }

        AssignRemainingPartitions(unassignedPartitions, partitionAssignments, assignedPartitions);
    }

    private static bool AssignUnassignedPartition(
        PartitionAssignment assignment,
        List<TopicPartition> unassignedPartitions,
        Dictionary<IMockedConfluentConsumer, List<TopicPartition>> assignedPartitions)
    {
        if (unassignedPartitions.Count > 0)
        {
            TopicPartition topicPartition = unassignedPartitions[0];

            assignment.Partitions.Add(topicPartition);
            assignedPartitions.GetOrAddDefault(assignment.Consumer).Add(topicPartition);
            unassignedPartitions.Remove(topicPartition);

            return true;
        }

        return false;
    }

    // A consumer holding less than its share while no partition is unassigned implies that another consumer holds more than its share
    private static void MoveAssignedPartition(
        PartitionAssignment assignment,
        IReadOnlyList<PartitionAssignment> partitionAssignments,
        IReadOnlySet<TopicPartition> topicPartitions,
        int partitionsPerConsumer,
        Dictionary<IMockedConfluentConsumer, List<TopicPartition>> assignedPartitions,
        Dictionary<IMockedConfluentConsumer, List<TopicPartition>> revokedPartitions)
    {
        PartitionAssignment revokableAssignment = partitionAssignments.First(revokable =>
            CountAssignedPartitions(revokable, topicPartitions) > partitionsPerConsumer);
        TopicPartition topicPartition = revokableAssignment.Partitions.Last(topicPartitions.Contains);

        assignment.Partitions.Add(topicPartition);
        assignedPartitions.GetOrAddDefault(assignment.Consumer).Add(topicPartition);
        revokableAssignment.Partitions.Remove(topicPartition);
        revokedPartitions.GetOrAddDefault(revokableAssignment.Consumer).Add(topicPartition);
    }

    private static int CountAssignedPartitions(
        PartitionAssignment assignment,
        IReadOnlySet<TopicPartition> topicPartitions) =>
        assignment.Partitions.Count(topicPartitions.Contains);

    private static void AssignRemainingPartitions(
        IEnumerable<TopicPartition> topicPartitions,
        List<SubscriptionPartitionAssignment> partitionAssignments,
        Dictionary<IMockedConfluentConsumer, List<TopicPartition>> assignedPartitions)
    {
        // Fewer partitions than consumers are left, since each consumer already holds its share
        int index = 0;

        foreach (TopicPartition topicPartition in topicPartitions)
        {
            SubscriptionPartitionAssignment assignment = partitionAssignments[index++];

            assignment.Partitions.Add(topicPartition);
            assignedPartitions.GetOrAddDefault(assignment.Consumer).Add(topicPartition);
        }
    }
}
