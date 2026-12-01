// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Confluent.Kafka;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Configuration.Kafka;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Messaging.Configuration.Kafka;

public class KafkaConsumerEndpointConfigurationBuilderTests
{
    [Fact]
    public void Build_ShouldThrow_WhenConfigurationIsNotValid()
    {
        KafkaConsumerEndpointConfigurationBuilder<object> builder = new(Substitute.For<IServiceProvider>());

        Action act = () => builder.Build();

        act.ShouldThrow<BrokerConfigurationException>();
    }

    [Fact]
    public void ConsumeFrom_ShouldSetTopicPartitionsFromSingleTopicName()
    {
        KafkaConsumerEndpointConfigurationBuilder<object> builder = new(Substitute.For<IServiceProvider>());

        builder.ConsumeFrom("topic");

        KafkaConsumerEndpointConfiguration configuration = builder.Build();
        configuration.TopicPartitions.ShouldBe(
        [
            new TopicPartitionOffset("topic", Partition.Any, Offset.Unset)
        ]);
    }

    [Fact]
    public void ConsumeFrom_ShouldSetTopicPartitionsFromMultipleTopicNames()
    {
        KafkaConsumerEndpointConfigurationBuilder<object> builder = new(Substitute.For<IServiceProvider>());

        builder.ConsumeFrom("topic1", "topic2");

        KafkaConsumerEndpointConfiguration configuration = builder.Build();
        configuration.TopicPartitions.ShouldBe(
        [
            new TopicPartitionOffset("topic1", Partition.Any, Offset.Unset),
            new TopicPartitionOffset("topic2", Partition.Any, Offset.Unset)
        ]);
    }

    [Fact]
    public void ConsumeFrom_ShouldSetTopicPartitionsFromSingleTopicNameAndSinglePartition()
    {
        KafkaConsumerEndpointConfigurationBuilder<object> builder = new(Substitute.For<IServiceProvider>());

        builder.ConsumeFrom("topic", 1);

        KafkaConsumerEndpointConfiguration configuration = builder.Build();
        configuration.TopicPartitions.ShouldBe(
        [
            new TopicPartitionOffset("topic", 1, Offset.Unset)
        ]);
    }

    [Fact]
    public void ConsumeFrom_ShouldSetTopicPartitionsFromSingleTopicNameAndMultiplePartitions()
    {
        KafkaConsumerEndpointConfigurationBuilder<object> builder = new(Substitute.For<IServiceProvider>());

        builder.ConsumeFrom("topic", 1, 2, 3);

        KafkaConsumerEndpointConfiguration configuration = builder.Build();
        configuration.TopicPartitions.ShouldBe(
        [
            new TopicPartitionOffset("topic", 1, Offset.Unset),
            new TopicPartitionOffset("topic", 2, Offset.Unset),
            new TopicPartitionOffset("topic", 3, Offset.Unset)
        ]);
    }

    [Fact]
    public void ConsumeFrom_ShouldSetTopicPartitionsFromMultipleTopicPartitions()
    {
        KafkaConsumerEndpointConfigurationBuilder<object> builder = new(Substitute.For<IServiceProvider>());

        builder.ConsumeFrom(
            new TopicPartition("topic1", 0),
            new TopicPartition("topic1", 1),
            new TopicPartition("topic2", 2),
            new TopicPartition("topic2", 3));

        KafkaConsumerEndpointConfiguration configuration = builder.Build();
        configuration.TopicPartitions.ShouldBe(
        [
            new TopicPartitionOffset("topic1", 0, Offset.Unset),
            new TopicPartitionOffset("topic1", 1, Offset.Unset),
            new TopicPartitionOffset("topic2", 2, Offset.Unset),
            new TopicPartitionOffset("topic2", 3, Offset.Unset)
        ]);
    }

    [Fact]
    public void ConsumeFrom_ShouldSetTopicPartitionsFromMultipleTopicPartitionOffsets()
    {
        KafkaConsumerEndpointConfigurationBuilder<object> builder = new(Substitute.For<IServiceProvider>());

        builder.ConsumeFrom(
            new TopicPartitionOffset("topic1", 0, Offset.Beginning),
            new TopicPartitionOffset("topic1", 1, Offset.End),
            new TopicPartitionOffset("topic2", 2, 42),
            new TopicPartitionOffset("topic2", 3, Offset.Unset));

        KafkaConsumerEndpointConfiguration configuration = builder.Build();
        configuration.TopicPartitions.ShouldBe(
        [
            new TopicPartitionOffset("topic1", 0, Offset.Beginning),
            new TopicPartitionOffset("topic1", 1, Offset.End),
            new TopicPartitionOffset("topic2", 2, 42),
            new TopicPartitionOffset("topic2", 3, Offset.Unset)
        ]);
    }

    [Fact]
    public void ConsumeFrom_ShouldSetTopicPartitionsFromSingleTopicAndPartitionsProvider()
    {
        KafkaConsumerEndpointConfigurationBuilder<object> builder = new(Substitute.For<IServiceProvider>());

        builder.ConsumeFrom("topic1", partitions => partitions);

        KafkaConsumerEndpointConfiguration configuration = builder.Build();
        configuration.TopicPartitions.ShouldBe(
        [
            new TopicPartitionOffset("topic1", Partition.Any, Offset.Unset)
        ]);
        configuration.PartitionOffsetsProvider.ShouldNotBeNull();
        configuration.PartitionOffsetsProvider.ShouldBeOfType<Func<IReadOnlyCollection<TopicPartition>, ValueTask<IEnumerable<TopicPartitionOffset>>>>();
    }

    [Fact]
    public void ConsumeFrom_ShouldSetTopicPartitionsFromMultipleTopicsAndPartitionsProvider()
    {
        KafkaConsumerEndpointConfigurationBuilder<object> builder = new(Substitute.For<IServiceProvider>());

        builder.ConsumeFrom(["topic1", "topic2"], partitions => partitions);

        KafkaConsumerEndpointConfiguration configuration = builder.Build();
        configuration.TopicPartitions.ShouldBe(
        [
            new TopicPartitionOffset("topic1", Partition.Any, Offset.Unset),
            new TopicPartitionOffset("topic2", Partition.Any, Offset.Unset)
        ]);
        configuration.PartitionOffsetsProvider.ShouldNotBeNull();
        configuration.PartitionOffsetsProvider.ShouldBeOfType<Func<IReadOnlyCollection<TopicPartition>, ValueTask<IEnumerable<TopicPartitionOffset>>>>();
    }

    [Fact]
    public void ConsumeFrom_ShouldSetTopicPartitionsFromSingleTopicAndPartitionOffsetsProvider()
    {
        KafkaConsumerEndpointConfigurationBuilder<object> builder = new(Substitute.For<IServiceProvider>());

        builder
            .ConsumeFrom(
                "topic1",
                partitions => partitions.Select(partition =>
                    new TopicPartitionOffset(partition, Offset.Beginning)));

        KafkaConsumerEndpointConfiguration configuration = builder.Build();
        configuration.TopicPartitions.ShouldBe(
        [
            new TopicPartitionOffset("topic1", Partition.Any, Offset.Unset)
        ]);
        configuration.PartitionOffsetsProvider.ShouldNotBeNull();
        configuration.PartitionOffsetsProvider.ShouldBeOfType<Func<IReadOnlyCollection<TopicPartition>, ValueTask<IEnumerable<TopicPartitionOffset>>>>();
    }

    [Fact]
    public void ConsumeFrom_ShouldSetTopicPartitionsFromMultipleTopicsAndPartitionOffsetsProvider()
    {
        KafkaConsumerEndpointConfigurationBuilder<object> builder = new(Substitute.For<IServiceProvider>());

        builder
            .ConsumeFrom(
                ["topic1", "topic2"],
                topicPartitions => topicPartitions.Select(partition =>
                    new TopicPartitionOffset(partition, Offset.Beginning)));

        KafkaConsumerEndpointConfiguration configuration = builder.Build();
        configuration.TopicPartitions.ShouldBe(
        [
            new TopicPartitionOffset("topic1", Partition.Any, Offset.Unset),
            new TopicPartitionOffset("topic2", Partition.Any, Offset.Unset)
        ]);
        configuration.PartitionOffsetsProvider.ShouldNotBeNull();
        configuration.PartitionOffsetsProvider.ShouldBeOfType<Func<IReadOnlyCollection<TopicPartition>, ValueTask<IEnumerable<TopicPartitionOffset>>>>();
    }

    [Fact]
    public async Task ConsumeFromBeginning_ShouldAssignAllPartitionsFromBeginning_WhenSingleTopicNameIsSpecified()
    {
        KafkaConsumerEndpointConfigurationBuilder<object> builder = new(Substitute.For<IServiceProvider>());

        builder.ConsumeFromBeginning("topic1");

        KafkaConsumerEndpointConfiguration configuration = builder.Build();
        configuration.TopicPartitions.ShouldBe(
        [
            new TopicPartitionOffset("topic1", Partition.Any, Offset.Unset)
        ]);
        configuration.PartitionOffsetsProvider.ShouldNotBeNull();
        IEnumerable<TopicPartitionOffset> partitionOffsets = await configuration.PartitionOffsetsProvider.Invoke(
        [
            new TopicPartition("topic1", 0),
            new TopicPartition("topic1", 1)
        ]);
        partitionOffsets.ShouldBe(
        [
            new TopicPartitionOffset("topic1", 0, Offset.Beginning),
            new TopicPartitionOffset("topic1", 1, Offset.Beginning)
        ]);
    }

    [Fact]
    public async Task ConsumeFromBeginning_ShouldAssignAllPartitionsFromBeginning_WhenMultipleTopicNamesAreSpecified()
    {
        KafkaConsumerEndpointConfigurationBuilder<object> builder = new(Substitute.For<IServiceProvider>());

        builder.ConsumeFromBeginning("topic1", "topic2");

        KafkaConsumerEndpointConfiguration configuration = builder.Build();
        configuration.TopicPartitions.ShouldBe(
        [
            new TopicPartitionOffset("topic1", Partition.Any, Offset.Unset),
            new TopicPartitionOffset("topic2", Partition.Any, Offset.Unset)
        ]);
        configuration.PartitionOffsetsProvider.ShouldNotBeNull();
        IEnumerable<TopicPartitionOffset> partitionOffsets = await configuration.PartitionOffsetsProvider.Invoke(
        [
            new TopicPartition("topic1", 0),
            new TopicPartition("topic2", 0)
        ]);
        partitionOffsets.ShouldBe(
        [
            new TopicPartitionOffset("topic1", 0, Offset.Beginning),
            new TopicPartitionOffset("topic2", 0, Offset.Beginning)
        ]);
    }

    [Fact]
    public void ConsumeFromBeginning_ShouldSetTopicPartitionOffsets_WhenTopicNameAndPartitionsAreSpecified()
    {
        KafkaConsumerEndpointConfigurationBuilder<object> builder = new(Substitute.For<IServiceProvider>());

        builder.ConsumeFromBeginning("topic1", 1, 2);

        KafkaConsumerEndpointConfiguration configuration = builder.Build();
        configuration.TopicPartitions.ShouldBe(
        [
            new TopicPartitionOffset("topic1", 1, Offset.Beginning),
            new TopicPartitionOffset("topic1", 2, Offset.Beginning)
        ]);
        configuration.PartitionOffsetsProvider.ShouldBeNull();
    }

    [Fact]
    public void ConsumeFromBeginning_ShouldThrow_WhenPartitionIsNegative()
    {
        KafkaConsumerEndpointConfigurationBuilder<object> builder = new(Substitute.For<IServiceProvider>());

        Action act = () => builder.ConsumeFromBeginning("topic1", 1, Partition.Any.Value);

        act.ShouldThrow<ArgumentOutOfRangeException>().ParamName.ShouldBe("partitions");
    }

    [Fact]
    public void ConsumeFromBeginning_ShouldSetTopicPartitionOffsets_WhenTopicPartitionsAreSpecified()
    {
        KafkaConsumerEndpointConfigurationBuilder<object> builder = new(Substitute.For<IServiceProvider>());

        builder.ConsumeFromBeginning(new TopicPartition("topic1", 1), new TopicPartition("topic2", 2));

        KafkaConsumerEndpointConfiguration configuration = builder.Build();
        configuration.TopicPartitions.ShouldBe(
        [
            new TopicPartitionOffset("topic1", 1, Offset.Beginning),
            new TopicPartitionOffset("topic2", 2, Offset.Beginning)
        ]);
        configuration.PartitionOffsetsProvider.ShouldBeNull();
    }

    [Fact]
    public void ConsumeFromBeginning_ShouldThrow_WhenTopicPartitionIsAny()
    {
        KafkaConsumerEndpointConfigurationBuilder<object> builder = new(Substitute.For<IServiceProvider>());

        Action act = () => builder.ConsumeFromBeginning(new TopicPartition("topic1", 1), new TopicPartition("topic2", Partition.Any));

        act.ShouldThrow<ArgumentOutOfRangeException>().ParamName.ShouldBe("topicPartitions");
    }

    [Fact]
    public async Task ConsumeFromBeginning_ShouldAssignProvidedPartitionsFromBeginning_WhenSingleTopicAndPartitionsProviderAreSpecified()
    {
        KafkaConsumerEndpointConfigurationBuilder<object> builder = new(Substitute.For<IServiceProvider>());

        builder.ConsumeFromBeginning("topic1", topicPartitions => topicPartitions.Where(topicPartition => topicPartition.Partition == 1));

        KafkaConsumerEndpointConfiguration configuration = builder.Build();
        configuration.TopicPartitions.ShouldBe(
        [
            new TopicPartitionOffset("topic1", Partition.Any, Offset.Unset)
        ]);
        configuration.PartitionOffsetsProvider.ShouldNotBeNull();
        IEnumerable<TopicPartitionOffset> partitionOffsets = await configuration.PartitionOffsetsProvider.Invoke(
        [
            new TopicPartition("topic1", 0),
            new TopicPartition("topic1", 1)
        ]);
        partitionOffsets.ShouldBe(
        [
            new TopicPartitionOffset("topic1", 1, Offset.Beginning)
        ]);
    }
}
