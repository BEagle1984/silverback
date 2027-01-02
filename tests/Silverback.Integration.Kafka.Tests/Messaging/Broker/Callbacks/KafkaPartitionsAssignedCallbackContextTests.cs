// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using Confluent.Kafka;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Callbacks;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Messaging.Broker.Callbacks;

public class KafkaPartitionsAssignedCallbackContextTests
{
    private static readonly TopicPartition Partition = new("topic1", 1);

    [Fact]
    public void Offsets_ShouldBeUnsetInitially()
    {
        KafkaPartitionsAssignedCallbackContext context = new([Partition], Substitute.For<IKafkaConsumer>());

        context.Offsets.ShouldBe([new TopicPartitionOffset(Partition, Offset.Unset)]);
    }

    [Fact]
    public void Offsets_ShouldNotChange_WhenCollectionSetIsModified()
    {
        List<TopicPartitionOffset> offsets = [new(Partition, 42)];
        KafkaPartitionsAssignedCallbackContext context = new([Partition], Substitute.For<IKafkaConsumer>()) { Offsets = offsets };

        offsets.Clear();

        context.Offsets.ShouldBe([new TopicPartitionOffset(Partition, 42)]);
    }

    [Fact]
    public void Offsets_ShouldThrow_WhenNull()
    {
        KafkaPartitionsAssignedCallbackContext context = new([Partition], Substitute.For<IKafkaConsumer>());

        Action act = () => context.Offsets = null!;

        act.ShouldThrow<ArgumentNullException>();
    }
}
