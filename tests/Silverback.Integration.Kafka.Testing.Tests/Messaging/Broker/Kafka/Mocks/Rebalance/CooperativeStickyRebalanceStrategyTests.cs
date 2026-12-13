// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Collections.Generic;
using Confluent.Kafka;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Broker.Kafka.Mocks;
using Silverback.Messaging.Broker.Kafka.Mocks.Rebalance;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Testing.Messaging.Broker.Kafka.Mocks.Rebalance;

public class CooperativeStickyRebalanceStrategyTests
{
    [Fact]
    public void Rebalance_ShouldAssignPartitionsAtFirstRebalance()
    {
        List<TopicPartition> partitions =
        [
            new("topic1", 0),
            new("topic1", 1),
            new("topic1", 2),
            new("topic1", 3),
            new("topic1", 4),
            new("topic2", 0),
            new("topic2", 1),
            new("topic2", 2)
        ];

        IMockedConfluentConsumer consumer1 = GetMockedConsumer("topic1", "topic2");
        IMockedConfluentConsumer consumer2 = GetMockedConsumer("topic1", "topic2");

        List<SubscriptionPartitionAssignment> partitionAssignments =
        [
            new(consumer1),
            new(consumer2)
        ];

        RebalanceResult result = new CooperativeStickyRebalanceStrategy().Rebalance(partitions, partitionAssignments);

        result.RevokedPartitions.ShouldBeEmpty();

        result.AssignedPartitions.Count.ShouldBe(2);
        result.AssignedPartitions[consumer1].ShouldBe(partitionAssignments[0].Partitions);
        result.AssignedPartitions[consumer2].ShouldBe(partitionAssignments[1].Partitions);

        partitionAssignments[0].Partitions.ShouldBe(
            new[]
            {
                new TopicPartition("topic1", 0),
                new TopicPartition("topic1", 1),
                new TopicPartition("topic1", 4),
                new TopicPartition("topic2", 0),
                new TopicPartition("topic2", 2)
            });

        partitionAssignments[1].Partitions.ShouldBe(
            new[]
            {
                new TopicPartition("topic1", 2),
                new TopicPartition("topic1", 3),
                new TopicPartition("topic2", 1)
            });
    }

    [Fact]
    public void Rebalance_ShouldAssignPartitionsAtFirstRebalanceWithMixedSubscriptions()
    {
        List<TopicPartition> partitions =
        [
            new("topic1", 0),
            new("topic1", 1),
            new("topic1", 2),
            new("topic1", 3),
            new("topic1", 4),
            new("topic2", 0),
            new("topic2", 1),
            new("topic2", 2)
        ];

        IMockedConfluentConsumer consumer1 = GetMockedConsumer("topic1", "topic2");
        IMockedConfluentConsumer consumer2 = GetMockedConsumer("topic1", "topic2");
        IMockedConfluentConsumer consumer3 = GetMockedConsumer("topic1");

        List<SubscriptionPartitionAssignment> partitionAssignments =
        [
            new(consumer1),
            new(consumer2),
            new(consumer3)
        ];

        RebalanceResult result = new CooperativeStickyRebalanceStrategy().Rebalance(partitions, partitionAssignments);

        result.RevokedPartitions.ShouldBeEmpty();

        result.AssignedPartitions.Count.ShouldBe(3);
        result.AssignedPartitions[consumer1].ShouldBe(partitionAssignments[0].Partitions);
        result.AssignedPartitions[consumer2].ShouldBe(partitionAssignments[1].Partitions);
        result.AssignedPartitions[consumer3].ShouldBe(partitionAssignments[2].Partitions);

        partitionAssignments[0].Partitions.ShouldBe(
            new[]
            {
                new TopicPartition("topic1", 0),
                new TopicPartition("topic1", 3),
                new TopicPartition("topic2", 0),
                new TopicPartition("topic2", 2)
            });

        partitionAssignments[1].Partitions.ShouldBe(
            new[]
            {
                new TopicPartition("topic1", 1),
                new TopicPartition("topic1", 4),
                new TopicPartition("topic2", 1)
            });

        partitionAssignments[2].Partitions.ShouldBe(
            new[]
            {
                new TopicPartition("topic1", 2)
            });
    }

    [Fact]
    public void Rebalance_ShouldRevokePartitionsOfUnsubscribedTopic()
    {
        IMockedConfluentConsumer consumer1 = GetMockedConsumer("topic2");
        IMockedConfluentConsumer consumer2 = GetMockedConsumer("topic1", "topic2");

        List<SubscriptionPartitionAssignment> partitionAssignments =
        [
            new(consumer1) { Partitions = { new TopicPartition("topic1", 0), new TopicPartition("topic2", 0) } },
            new(consumer2) { Partitions = { new TopicPartition("topic1", 1), new TopicPartition("topic2", 1) } }
        ];

        List<TopicPartition> partitionsToAssign =
        [
            new("topic1", 0),
            new("topic1", 1),
            new("topic2", 0),
            new("topic2", 1)
        ];

        RebalanceResult result = new CooperativeStickyRebalanceStrategy().Rebalance(partitionsToAssign, partitionAssignments);

        result.RevokedPartitions.ShouldHaveSingleItem();
        result.RevokedPartitions[consumer1].ShouldBe([new TopicPartition("topic1", 0)]);

        result.AssignedPartitions.ShouldHaveSingleItem();
        result.AssignedPartitions[consumer2].ShouldBe([new TopicPartition("topic1", 0)]);

        partitionAssignments[0].Partitions.ShouldBe([new TopicPartition("topic2", 0)]);
        partitionAssignments[1].Partitions.ShouldBe(
        [
            new TopicPartition("topic1", 1),
            new TopicPartition("topic2", 1),
            new TopicPartition("topic1", 0)
        ]);
    }

    [Fact]
    public void Rebalance_ShouldBalancePartitionsAcrossEligibleConsumers_WhenSubscriptionsAreMixed()
    {
        List<TopicPartition> partitions =
        [
            new("topic1", 0),
            new("topic1", 1),
            new("topic1", 2),
            new("topic1", 3),
            new("topic2", 0),
            new("topic2", 1),
            new("topic2", 2),
            new("topic2", 3),
            new("topic3", 0),
            new("topic3", 1),
            new("topic3", 2),
            new("topic3", 3)
        ];

        IMockedConfluentConsumer consumer1 = GetMockedConsumer("topic1", "topic2");
        IMockedConfluentConsumer consumer2 = GetMockedConsumer("topic2", "topic3");
        IMockedConfluentConsumer consumer3 = GetMockedConsumer("topic1", "topic3");

        List<SubscriptionPartitionAssignment> partitionAssignments =
        [
            new(consumer1),
            new(consumer2),
            new(consumer3)
        ];

        RebalanceResult result = new CooperativeStickyRebalanceStrategy().Rebalance(partitions, partitionAssignments);

        result.RevokedPartitions.ShouldBeEmpty();

        partitionAssignments[0].Partitions.ShouldBe(
        [
            new TopicPartition("topic1", 0),
            new TopicPartition("topic1", 1),
            new TopicPartition("topic2", 0),
            new TopicPartition("topic2", 1)
        ]);
        partitionAssignments[1].Partitions.ShouldBe(
        [
            new TopicPartition("topic2", 2),
            new TopicPartition("topic2", 3),
            new TopicPartition("topic3", 0),
            new TopicPartition("topic3", 1)
        ]);
        partitionAssignments[2].Partitions.ShouldBe(
        [
            new TopicPartition("topic1", 2),
            new TopicPartition("topic1", 3),
            new TopicPartition("topic3", 2),
            new TopicPartition("topic3", 3)
        ]);
    }

    [Fact]
    public void Rebalance_ShouldMovePartitionsFromEligibleTopics_WhenAddingConsumerWithMixedSubscriptions()
    {
        List<TopicPartition> partitions =
        [
            new("topic1", 0),
            new("topic1", 1),
            new("topic1", 2),
            new("topic1", 3),
            new("topic2", 0),
            new("topic2", 1),
            new("topic2", 2),
            new("topic2", 3),
            new("topic3", 0),
            new("topic3", 1),
            new("topic3", 2),
            new("topic3", 3)
        ];

        IMockedConfluentConsumer consumer1 = GetMockedConsumer("topic1", "topic2");
        IMockedConfluentConsumer consumer2 = GetMockedConsumer("topic2", "topic3");
        IMockedConfluentConsumer consumer3 = GetMockedConsumer("topic1", "topic3");

        List<SubscriptionPartitionAssignment> partitionAssignments =
        [
            new(consumer1),
            new(consumer2),
            new(consumer3)
        ];

        partitionAssignments[0].Partitions.AddRange(
        [
            new TopicPartition("topic1", 0),
            new TopicPartition("topic1", 1),
            new TopicPartition("topic1", 2),
            new TopicPartition("topic1", 3),
            new TopicPartition("topic2", 0),
            new TopicPartition("topic2", 1)
        ]);
        partitionAssignments[1].Partitions.AddRange(
        [
            new TopicPartition("topic2", 2),
            new TopicPartition("topic2", 3),
            new TopicPartition("topic3", 0),
            new TopicPartition("topic3", 1),
            new TopicPartition("topic3", 2),
            new TopicPartition("topic3", 3)
        ]);

        RebalanceResult result = new CooperativeStickyRebalanceStrategy().Rebalance(partitions, partitionAssignments);

        result.RevokedPartitions[consumer1].ShouldBe(
            [
                new TopicPartition("topic1", 2),
                new TopicPartition("topic1", 3)
            ],
            true);

        result.RevokedPartitions[consumer2].ShouldBe(
            [
                new TopicPartition("topic3", 2),
                new TopicPartition("topic3", 3)
            ],
            true);

        result.AssignedPartitions[consumer3].ShouldBe(
            [
                new TopicPartition("topic1", 2),
                new TopicPartition("topic1", 3),
                new TopicPartition("topic3", 2),
                new TopicPartition("topic3", 3)
            ],
            true);

        partitionAssignments[0].Partitions.ShouldBe(
            [
                new TopicPartition("topic1", 0),
                new TopicPartition("topic1", 1),
                new TopicPartition("topic2", 0),
                new TopicPartition("topic2", 1)
            ],
            true);

        partitionAssignments[1].Partitions.ShouldBe(
            [
                new TopicPartition("topic2", 2),
                new TopicPartition("topic2", 3),
                new TopicPartition("topic3", 0),
                new TopicPartition("topic3", 1)
            ],
            true);

        partitionAssignments[2].Partitions.ShouldBe(
            [
                new TopicPartition("topic1", 2),
                new TopicPartition("topic1", 3),
                new TopicPartition("topic3", 2),
                new TopicPartition("topic3", 3)
            ],
            true);
    }

    [Fact]
    public void Rebalance_ShouldReassignPartitions_WhenAddingOneConsumer()
    {
        List<TopicPartition> partitions =
        [
            new("topic1", 0),
            new("topic1", 1),
            new("topic1", 2),
            new("topic1", 3),
            new("topic1", 4),
            new("topic1", 5),
            new("topic1", 6),
            new("topic1", 7),
            new("topic1", 8),
            new("topic1", 9)
        ];

        IMockedConfluentConsumer consumer1 = GetMockedConsumer("topic1");
        IMockedConfluentConsumer consumer2 = GetMockedConsumer("topic1");
        IMockedConfluentConsumer consumer3 = GetMockedConsumer("topic1");

        List<SubscriptionPartitionAssignment> partitionAssignments =
        [
            new(consumer1),
            new(consumer2),
            new(consumer3)
        ];

        partitionAssignments[0].Partitions.AddRange(
        [
            new TopicPartition("topic1", 0),
            new TopicPartition("topic1", 1),
            new TopicPartition("topic1", 2),
            new TopicPartition("topic1", 3),
            new TopicPartition("topic1", 4)
        ]);
        partitionAssignments[1].Partitions.AddRange(
        [
            new TopicPartition("topic1", 5),
            new TopicPartition("topic1", 6),
            new TopicPartition("topic1", 7),
            new TopicPartition("topic1", 8),
            new TopicPartition("topic1", 9)
        ]);

        RebalanceResult result = new CooperativeStickyRebalanceStrategy().Rebalance(partitions, partitionAssignments);

        result.RevokedPartitions.Count.ShouldBe(2);
        result.RevokedPartitions[consumer1].ShouldBe(
            [
                new TopicPartition("topic1", 3),
                new TopicPartition("topic1", 4)
            ],
            true);

        result.RevokedPartitions[consumer2].ShouldBe(
        [
            new TopicPartition("topic1", 9)
        ]);

        result.AssignedPartitions.Count.ShouldBe(1);
        result.AssignedPartitions[consumer3].ShouldBe(partitionAssignments[2].Partitions);

        partitionAssignments[2].Partitions.ShouldBe(
            [
                new TopicPartition("topic1", 3),
                new TopicPartition("topic1", 4),
                new TopicPartition("topic1", 9)
            ],
            true);
    }

    [Fact]
    public void Rebalance_ShouldReassignPartitions_WhenRemovingOneConsumer()
    {
        List<TopicPartition> partitions =
        [
            new("topic1", 0),
            new("topic1", 1),
            new("topic1", 2),
            new("topic1", 3),
            new("topic1", 4)
        ];

        IMockedConfluentConsumer consumer1 = GetMockedConsumer("topic1");
        IMockedConfluentConsumer consumer2 = GetMockedConsumer("topic1");

        List<SubscriptionPartitionAssignment> partitionAssignments =
        [
            new(consumer1),
            new(consumer2)
        ];

        partitionAssignments[0].Partitions.AddRange(
        [
            new TopicPartition("topic1", 0),
            new TopicPartition("topic1", 1)
        ]);
        partitionAssignments[1].Partitions.AddRange(
        [
            new TopicPartition("topic1", 2),
            new TopicPartition("topic1", 3)
        ]);

        RebalanceResult result = new CooperativeStickyRebalanceStrategy().Rebalance(partitions, partitionAssignments);

        result.RevokedPartitions.ShouldBeEmpty();

        result.AssignedPartitions.Count.ShouldBe(1);
        result.AssignedPartitions[consumer1].ShouldBe(
        [
            new TopicPartition("topic1", 4)
        ]);

        partitionAssignments[0].Partitions.ShouldBe(
            new[]
            {
                new TopicPartition("topic1", 0),
                new TopicPartition("topic1", 1),
                new TopicPartition("topic1", 4)
            });

        partitionAssignments[1].Partitions.ShouldBe(
            new[]
            {
                new TopicPartition("topic1", 2),
                new TopicPartition("topic1", 3)
            });
    }

    [Fact]
    public void Rebalance_ShouldAssignPartitionsToConsumersSubscribedToMatchingPattern()
    {
        List<TopicPartition> partitions =
        [
            new("topic-a", 0),
            new("topic-a", 1),
            new("topic-b", 0),
            new("other", 0)
        ];

        IMockedConfluentConsumer consumer1 = GetMockedConsumer("^topic-");
        IMockedConfluentConsumer consumer2 = GetMockedConsumer("other", "^topic-a$");

        List<SubscriptionPartitionAssignment> partitionAssignments =
        [
            new(consumer1),
            new(consumer2)
        ];

        new CooperativeStickyRebalanceStrategy().Rebalance(partitions, partitionAssignments);

        partitionAssignments[0].Partitions.ShouldBe(
            [
                new TopicPartition("topic-a", 0),
                new TopicPartition("topic-b", 0)
            ],
            true);
        partitionAssignments[1].Partitions.ShouldBe(
            [
                new TopicPartition("topic-a", 1),
                new TopicPartition("other", 0)
            ],
            true);
    }

    [Fact]
    public void Rebalance_ShouldRevokePartitions_WhenTopicHasNoSubscriber()
    {
        IMockedConfluentConsumer consumer = GetMockedConsumer("topic2");
        SubscriptionPartitionAssignment partitionAssignment = new(consumer) { Partitions = { new TopicPartition("topic1", 0) } };
        List<TopicPartition> partitionsToAssign = [new("topic1", 0)];

        RebalanceResult result = new CooperativeStickyRebalanceStrategy().Rebalance(partitionsToAssign, [partitionAssignment]);

        result.RevokedPartitions.ShouldHaveSingleItem();
        result.RevokedPartitions[consumer].ShouldBe([new TopicPartition("topic1", 0)]);
        result.AssignedPartitions.ShouldBeEmpty();
        partitionAssignment.Partitions.ShouldBeEmpty();
    }

    private static IMockedConfluentConsumer GetMockedConsumer(params string[] topics)
    {
        IMockedConfluentConsumer? consumer = Substitute.For<IMockedConfluentConsumer>();
        consumer.Subscription.Returns<List<string>>([.. topics]);
        consumer.Config.Returns(new ConsumerConfig());
        return consumer;
    }
}
