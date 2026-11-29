// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Collections.Generic;
using Confluent.Kafka;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Broker.Kafka.Mocks;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Testing.Messaging.Broker.Kafka.Mocks;

public class RebalanceResultTests
{
    [Fact]
    public void Empty_ShouldHaveNoAssignedOrRevokedPartitions()
    {
        RebalanceResult.Empty.AssignedPartitions.ShouldBeEmpty();
        RebalanceResult.Empty.RevokedPartitions.ShouldBeEmpty();
    }

    [Fact]
    public void Constructor_ShouldSetAssignedAndRevokedPartitions()
    {
        IMockedConfluentConsumer consumer = Substitute.For<IMockedConfluentConsumer>();
        Dictionary<IMockedConfluentConsumer, IReadOnlyCollection<TopicPartition>> assignedPartitions = new()
        {
            [consumer] = [new TopicPartition("topic", 0)]
        };
        Dictionary<IMockedConfluentConsumer, IReadOnlyCollection<TopicPartition>> revokedPartitions = new()
        {
            [consumer] = [new TopicPartition("topic", 1)]
        };

        RebalanceResult result = new(assignedPartitions, revokedPartitions);

        result.AssignedPartitions.ShouldBeSameAs(assignedPartitions);
        result.RevokedPartitions.ShouldBeSameAs(revokedPartitions);
    }
}
