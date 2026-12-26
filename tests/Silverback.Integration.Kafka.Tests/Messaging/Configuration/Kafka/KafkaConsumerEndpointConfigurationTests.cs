// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Linq;
using System.Threading.Tasks;
using Confluent.Kafka;
using Shouldly;
using Silverback.Collections;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Configuration.Kafka;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Messaging.Configuration.Kafka;

public class KafkaConsumerEndpointConfigurationTests
{
    [Fact]
    public void IsStaticAssignment_ShouldBeFalse_WhenSubscribedToAnyPartition()
    {
        KafkaConsumerEndpointConfiguration configuration = new()
        {
            TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>(
            [
                new TopicPartitionOffset("topic", Partition.Any, Offset.Unset)
            ]),
            PartitionOffsetsProvider = null
        };

        configuration.IsStaticAssignment.ShouldBe(false);
    }

    [Fact]
    public void IsStaticAssignment_ShouldBeTrue_WhenSubscribedToSpecificPartitions()
    {
        KafkaConsumerEndpointConfiguration configuration = new()
        {
            TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>(
            [
                new TopicPartitionOffset("topic", 1, Offset.Unset),
                new TopicPartitionOffset("topic", 2, Offset.Unset)
            ]),
            PartitionOffsetsProvider = null
        };

        configuration.IsStaticAssignment.ShouldBe(true);
    }

    [Fact]
    public void IsStaticAssignment_ShouldBeTrue_WhenPartitionOffsetsProviderIsSet()
    {
        KafkaConsumerEndpointConfiguration configuration = new()
        {
            TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>(
            [
                new TopicPartitionOffset("topic", Partition.Any, Offset.Unset)
            ]),
            PartitionOffsetsProvider = _ => ValueTask.FromResult(Enumerable.Empty<TopicPartitionOffset>())
        };

        configuration.IsStaticAssignment.ShouldBe(true);
    }

    [Fact]
    public void RawName_ShouldReturnTopicName_WhenSubscribedToSingleTopic()
    {
        KafkaConsumerEndpointConfiguration configuration = new()
        {
            TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>(
            [
                new TopicPartitionOffset("topic", Partition.Any, Offset.Unset)
            ]),
            PartitionOffsetsProvider = null
        };

        configuration.RawName.ShouldBe("topic");
    }

    [Fact]
    public void RawName_ShouldReturnTopicNames_WhenSubscribedToMultipleTopics()
    {
        KafkaConsumerEndpointConfiguration configuration = new()
        {
            TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>(
            [
                new TopicPartitionOffset("topic1", Partition.Any, Offset.Unset),
                new TopicPartitionOffset("topic2", Partition.Any, Offset.Unset),
                new TopicPartitionOffset("topic3", Partition.Any, Offset.Unset)
            ]),
            PartitionOffsetsProvider = null
        };
        configuration.RawName.ShouldBe("topic1,topic2,topic3");
    }

    [Fact]
    public void RawName_ShouldReturnTopicNamesAndPartitions_WhenSubscribedToStaticPartitions()
    {
        KafkaConsumerEndpointConfiguration configuration = new()
        {
            TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>(
            [
                new TopicPartitionOffset("topic1", 3, Offset.Unset),
                new TopicPartitionOffset("topic1", 4, Offset.Unset),
                new TopicPartitionOffset("topic2", 1, Offset.Unset)
            ]),
            PartitionOffsetsProvider = null
        };

        configuration.RawName.ShouldBe("topic1[3],topic1[4],topic2[1]");
    }

    [Fact]
    public void Validate_ShouldNotThrow_WhenIsValid()
    {
        KafkaConsumerEndpointConfiguration configuration = GetValidConfiguration();
        Action act = configuration.Validate;
        act.ShouldNotThrow();
    }

    [Fact]
    public void Validate_ShouldThrow_WhenTopicPartitionsIsNull()
    {
        KafkaConsumerEndpointConfiguration configuration = GetValidConfiguration() with { TopicPartitions = null! };
        Action act = configuration.Validate;
        act.ShouldThrow<BrokerConfigurationException>();
    }

    [Fact]
    public void Validate_ShouldThrow_WhenTopicPartitionsIsEmpty()
    {
        KafkaConsumerEndpointConfiguration configuration = GetValidConfiguration() with
        {
            TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>([])
        };
        Action act = configuration.Validate;
        act.ShouldThrow<BrokerConfigurationException>();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Validate_ShouldThrow_WhenTopicNameIsNotValid(string? topicName)
    {
        KafkaConsumerEndpointConfiguration configuration = GetValidConfiguration() with
        {
            TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>(
            [
                new TopicPartitionOffset(topicName, Partition.Any, Offset.Unset)
            ])
        };
        Action act = configuration.Validate;
        act.ShouldThrow<BrokerConfigurationException>();
    }

    [Fact]
    public void Validate_ShouldThrow_WhenPartitionIsNotInvalid()
    {
        KafkaConsumerEndpointConfiguration configuration = GetValidConfiguration() with
        {
            TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>(
            [
                new TopicPartitionOffset("topic1", Partition.Any, Offset.Unset),
                new TopicPartitionOffset("topic3", -42, Offset.Unset)
            ])
        };

        Action act = configuration.Validate;

        act.ShouldThrow<BrokerConfigurationException>();
    }

    [Fact]
    public void Validate_ShouldThrow_WhenBothPartitionAndPartitionOffsetsProviderAreSpecified()
    {
        KafkaConsumerEndpointConfiguration configuration = GetValidConfiguration() with
        {
            TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>(
            [
                new TopicPartitionOffset("topic", 3, Offset.Unset)
            ]),
            PartitionOffsetsProvider = _ => ValueTask.FromResult(Enumerable.Empty<TopicPartitionOffset>())
        };

        Action act = configuration.Validate;

        act.ShouldThrow<BrokerConfigurationException>();
    }

    [Fact]
    public void Validate_ShouldThrow_WhenPartitionIsDuplicated()
    {
        KafkaConsumerEndpointConfiguration configuration = GetValidConfiguration() with
        {
            TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>(
            [
                new TopicPartitionOffset("topic1", 1, Offset.Unset),
                new TopicPartitionOffset("topic1", 1, Offset.Beginning)
            ])
        };

        Action act = configuration.Validate;

        act.ShouldThrow<BrokerConfigurationException>();
    }

    [Fact]
    public void Validate_ShouldThrow_WhenMixingSubscriptionsAndStaticAssignments()
    {
        KafkaConsumerEndpointConfiguration configuration = GetValidConfiguration() with
        {
            TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>(
            [
                new TopicPartitionOffset("topic1", 1, Offset.Unset),
                new TopicPartitionOffset("topic1", Partition.Any, Offset.Unset)
            ])
        };
        Action act = configuration.Validate;
        Exception exception = act.ShouldThrow<BrokerConfigurationException>();
        exception.Message.ShouldMatch("Cannot mix Partition.Any with a specific partition assignment.*");
    }

    [Fact]
    public void Validate_ShouldThrow_WhenMixingSubscriptionsAndStaticAssignmentsOfDifferentTopics()
    {
        KafkaConsumerEndpointConfiguration configuration = GetValidConfiguration() with
        {
            TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>(
            [
                new TopicPartitionOffset("topic1", Partition.Any, Offset.Unset),
                new TopicPartitionOffset("topic2", 1, Offset.Unset)
            ])
        };

        Action act = configuration.Validate;

        Exception exception = act.ShouldThrow<BrokerConfigurationException>();
        exception.Message.ShouldEndWith(
            "Cannot mix Partition.Any with specific partitions. Use Partition.Any for all topics, or specific partitions for all topics.");
    }

    [Fact]
    public void Validate_ShouldNotThrow_WhenMultipleUniquePartitionsAreSpecified()
    {
        KafkaConsumerEndpointConfiguration configuration = GetValidConfiguration() with
        {
            TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>(
            [
                new TopicPartitionOffset("topic1", 1, Offset.Unset),
                new TopicPartitionOffset("topic1", 2, Offset.Unset),
                new TopicPartitionOffset("topic1", 3, Offset.Unset),
                new TopicPartitionOffset("topic2", 1, Offset.Unset),
                new TopicPartitionOffset("topic2", 2, Offset.Unset)
            ])
        };
        Action act = configuration.Validate;
        act.ShouldNotThrow();
    }

    [Fact]
    public void Validate_ShouldNotThrow_WhenSubscribingTopicPattern()
    {
        KafkaConsumerEndpointConfiguration configuration = GetValidConfiguration() with
        {
            TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>(
            [
                new TopicPartitionOffset("topic1", Partition.Any, Offset.Unset),
                new TopicPartitionOffset("^topic-[a-z]+$", Partition.Any, Offset.Unset)
            ])
        };

        Action act = configuration.Validate;

        act.ShouldNotThrow();
    }

    [Fact]
    public void Validate_ShouldThrow_WhenAssigningPartitionOfTopicPattern()
    {
        KafkaConsumerEndpointConfiguration configuration = GetValidConfiguration() with
        {
            TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>(
            [
                new TopicPartitionOffset("^topic-[a-z]+$", 1, Offset.Unset)
            ])
        };

        Action act = configuration.Validate;

        Exception exception = act.ShouldThrow<BrokerConfigurationException>();
        exception.Message.ShouldContain("Cannot assign the partitions of the topic pattern '^topic-[a-z]+$'.");
    }

    [Fact]
    public void Validate_ShouldThrow_WhenSettingPartitionOffsetsProviderForTopicPattern()
    {
        KafkaConsumerEndpointConfiguration configuration = GetValidConfiguration() with
        {
            TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>(
            [
                new TopicPartitionOffset("topic1", Partition.Any, Offset.Unset),
                new TopicPartitionOffset("^topic-[a-z]+$", Partition.Any, Offset.Unset)
            ]),
            PartitionOffsetsProvider = _ => ValueTask.FromResult(Enumerable.Empty<TopicPartitionOffset>())
        };

        Action act = configuration.Validate;

        Exception exception = act.ShouldThrow<BrokerConfigurationException>();
        exception.Message.ShouldContain("Cannot assign the partitions of the topic pattern '^topic-[a-z]+$'.");
    }

    [Fact]
    public void Validate_ShouldThrow_WhenTopicPatternIsInvalid()
    {
        KafkaConsumerEndpointConfiguration configuration = GetValidConfiguration() with
        {
            TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>(
            [
                new TopicPartitionOffset("^topic-[a-z", Partition.Any, Offset.Unset)
            ])
        };

        Action act = configuration.Validate;

        Exception exception = act.ShouldThrow<BrokerConfigurationException>();
        exception.Message.ShouldEndWith("The topic pattern '^topic-[a-z' is not a valid regular expression.");
        exception.GetBaseException().ShouldBeAssignableTo<ArgumentException>();
    }

    [Fact]
    public void Validate_ShouldThrow_WhenDeserializerIsNull()
    {
        KafkaConsumerEndpointConfiguration configuration = GetValidConfiguration() with
        {
            Deserializer = null!
        };
        Action act = configuration.Validate;
        act.ShouldThrow<BrokerConfigurationException>();
    }

    [Fact]
    public void Validate_ShouldThrow_WhenChunkIsNull()
    {
        KafkaConsumerEndpointConfiguration configuration = GetValidConfiguration() with
        {
            Chunk = null!
        };
        Action act = configuration.Validate;
        act.ShouldThrow<BrokerConfigurationException>();
    }

    [Fact]
    public void EffectiveChunkTimeout_ShouldBe30Minutes_WhenTimeoutIsNull() =>
        GetValidConfiguration().EffectiveChunkTimeout.ShouldBe(TimeSpan.FromMinutes(30));

    private static KafkaConsumerEndpointConfiguration GetValidConfiguration() =>
        new()
        {
            TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>(
            [
                new TopicPartitionOffset("topic", 42, Offset.Unset)
            ])
        };
}
