// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Linq;
using Confluent.Kafka;
using Shouldly;
using Silverback.Messaging.Broker.Kafka;
using Silverback.Messaging.Broker.Kafka.Mocks;
using Silverback.Messaging.Configuration.Kafka;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Testing.Messaging.Broker.Kafka;

public class MockedConfluentConsumerBuilderTests
{
    private static readonly TopicPartition Partition0 = new("topic", 0);

    private static readonly TopicPartition Partition1 = new("topic", 1);

    [Fact]
    public void Build_ShouldThrow_WhenConfigIsNotSet()
    {
        MockedConfluentConsumerBuilder builder = GetBuilder();

        Action act = () => builder.Build();

        act.ShouldThrow<InvalidOperationException>();
    }

    [Fact]
    public void Build_ShouldReturnConsumerWithConfigAndHandlers()
    {
        MockedConfluentConsumerBuilder builder = GetBuilder();
        ConsumerConfig config = GetConfig();
        Action<IConsumer<byte[]?, byte[]?>, string> statisticsHandler = (_, _) => { };
        Action<IConsumer<byte[]?, byte[]?>, Error> errorHandler = (_, _) => { };
        Func<IConsumer<byte[]?, byte[]?>, List<TopicPartition>, IEnumerable<TopicPartitionOffset>> partitionsAssignedHandler =
            (_, partitions) => partitions.Select(partition => new TopicPartitionOffset(partition, Offset.Beginning));
        Func<IConsumer<byte[]?, byte[]?>, List<TopicPartitionOffset>, IEnumerable<TopicPartitionOffset>> partitionsRevokedHandler =
            (_, partitions) => partitions;
        Action<IConsumer<byte[]?, byte[]?>, List<TopicPartitionOffset>> partitionsLostHandler = (_, _) => { };
        Action<IConsumer<byte[]?, byte[]?>, CommittedOffsets> offsetsCommittedHandler = (_, _) => { };

        builder.SetConfig(config).ShouldBeSameAs(builder);
        builder.SetStatisticsHandler(statisticsHandler).ShouldBeSameAs(builder);
        builder.SetErrorHandler(errorHandler).ShouldBeSameAs(builder);
        builder.SetPartitionsAssignedHandler(partitionsAssignedHandler).ShouldBeSameAs(builder);
        builder.SetPartitionsRevokedHandler(partitionsRevokedHandler).ShouldBeSameAs(builder);
        builder.SetPartitionsLostHandler(partitionsLostHandler).ShouldBeSameAs(builder);
        builder.SetOffsetsCommittedHandler(offsetsCommittedHandler).ShouldBeSameAs(builder);
        builder.SetLogHandler((_, _) => { }).ShouldBeSameAs(builder);

        using IConsumer<byte[]?, byte[]?> consumer = builder.Build();

        MockedConfluentConsumer mockedConsumer = consumer.ShouldBeOfType<MockedConfluentConsumer>();
        mockedConsumer.Config.ShouldBeSameAs(config);
        mockedConsumer.StatisticsHandler.ShouldBeSameAs(statisticsHandler);
        mockedConsumer.ErrorHandler.ShouldBeSameAs(errorHandler);
        mockedConsumer.PartitionsAssignedHandler.ShouldBeSameAs(partitionsAssignedHandler);
        mockedConsumer.PartitionsRevokedHandler.ShouldBeSameAs(partitionsRevokedHandler);
        mockedConsumer.PartitionsLostHandler.ShouldBeSameAs(partitionsLostHandler);
        mockedConsumer.OffsetsCommittedHandler.ShouldBeSameAs(offsetsCommittedHandler);
    }

    [Fact]
    public void SetPartitionsAssignedHandler_ShouldAssignPartitionsWithUnsetOffset_WhenHandlerReturnsNoOffsets()
    {
        MockedConfluentConsumerBuilder builder = GetBuilder();
        List<TopicPartition>? handledPartitions = null;
        builder.SetConfig(GetConfig()).SetPartitionsAssignedHandler((_, partitions) => { handledPartitions = partitions; });
        using IConsumer<byte[]?, byte[]?> consumer = builder.Build();
        MockedConfluentConsumer mockedConsumer = consumer.ShouldBeOfType<MockedConfluentConsumer>();
        List<TopicPartition> partitions = [Partition0, Partition1];

        mockedConsumer.PartitionsAssignedHandler.ShouldNotBeNull();
        IEnumerable<TopicPartitionOffset> offsets = mockedConsumer.PartitionsAssignedHandler.Invoke(consumer, partitions);

        handledPartitions.ShouldBeSameAs(partitions);
        offsets.ShouldBe([new TopicPartitionOffset(Partition0, Offset.Unset), new TopicPartitionOffset(Partition1, Offset.Unset)]);
    }

    [Fact]
    public void SetPartitionsRevokedHandler_ShouldReturnNoOffsets_WhenHandlerReturnsNoOffsets()
    {
        MockedConfluentConsumerBuilder builder = GetBuilder();
        List<TopicPartitionOffset>? handledPartitions = null;
        builder.SetConfig(GetConfig()).SetPartitionsRevokedHandler((_, partitions) => { handledPartitions = partitions; });
        using IConsumer<byte[]?, byte[]?> consumer = builder.Build();
        MockedConfluentConsumer mockedConsumer = consumer.ShouldBeOfType<MockedConfluentConsumer>();
        List<TopicPartitionOffset> partitions = [new(Partition0, 1), new(Partition1, 2)];

        mockedConsumer.PartitionsRevokedHandler.ShouldNotBeNull();
        IEnumerable<TopicPartitionOffset> offsets = mockedConsumer.PartitionsRevokedHandler.Invoke(consumer, partitions);

        handledPartitions.ShouldBeSameAs(partitions);
        offsets.ShouldBeEmpty();
    }

    private static MockedConfluentConsumerBuilder GetBuilder()
    {
        MockedKafkaOptions options = new();
        InMemoryTopicCollection topics = new(options, TimeProvider.System);

        return new MockedConfluentConsumerBuilder(topics, new MockedConsumerGroupsCollection(topics), options);
    }

    private static ConsumerConfig GetConfig() =>
        new()
        {
            BootstrapServers = "PLAINTEXT://mock",
            EnableAutoCommit = false,
            GroupId = "group"
        };
}
