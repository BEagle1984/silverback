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
using Silverback.Messaging.Consuming.KafkaOffsetStore;
using Silverback.Messaging.Sequences.Batch;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Messaging.Configuration.Kafka;

public class KafkaConsumerConfigurationTests
{
    [Fact]
    public void CloneConstructor_ShouldCloneWrappedClientConfig()
    {
        KafkaConsumerConfiguration configuration1 = new()
        {
            BootstrapServers = "config1",
            GroupId = "group"
        };

        KafkaConsumerConfiguration configuration2 = configuration1 with
        {
            BootstrapServers = "config2"
        };

        configuration1.ToConfluentConfig().BootstrapServers.ShouldBe("config1");
        configuration2.ToConfluentConfig().BootstrapServers.ShouldBe("config2");

        configuration1.ToConfluentConfig().GroupId.ShouldBe("group");
        configuration2.ToConfluentConfig().GroupId.ShouldBe("group");
    }

    [Fact]
    public void CloneConstructor_ShouldCloneCustomProperties()
    {
        KafkaConsumerConfiguration configuration1 = new()
        {
            CommitOffsetEach = 42
        };

        KafkaConsumerConfiguration configuration2 = configuration1 with
        {
        };

        configuration1.CommitOffsetEach.ShouldBe(42);
        configuration2.CommitOffsetEach.ShouldBe(42);
    }

    [Fact]
    public void CommitOffsets_ShouldDisableAutoCommitAndCommitOffsetEach_WhenDisabled()
    {
        KafkaConsumerConfiguration configuration = new()
        {
            EnableAutoCommit = true,
            CommitOffsetEach = 42
        };

        configuration = configuration with { CommitOffsets = false };

        configuration.EnableAutoCommit.ShouldBe(false);
        configuration.CommitOffsetEach.ShouldBeNull();
    }

    [Fact]
    public void SendOffsetsToTransaction_ShouldDisableCommitOffsets_WhenEnabled()
    {
        KafkaConsumerConfiguration configuration = new()
        {
            CommitOffsets = true
        };

        configuration = configuration with { SendOffsetsToTransaction = true };

        configuration.CommitOffsets.ShouldBe(false);
    }

    [Fact]
    public void ProcessPartitionsIndependently_ShouldSetMaxDegreeOfParallelismToOne_WhenSetToFalse()
    {
        KafkaConsumerConfiguration configuration = new()
        {
            MaxDegreeOfParallelism = 42
        };

        configuration = configuration with { ProcessPartitionsIndependently = false };

        configuration.MaxDegreeOfParallelism.ShouldBe(1);
    }

    [Fact]
    public void Validate_ShouldNotThrow_WhenIsValid()
    {
        KafkaConsumerConfiguration configuration = GetValidConfiguration();

        Action act = configuration.Validate;

        act.ShouldNotThrow();
    }

    [Fact]
    public void Validate_ShouldThrow_WhenEndpointsIsNull()
    {
        KafkaConsumerConfiguration configuration = GetValidConfiguration() with { Endpoints = null! };

        Action act = configuration.Validate;

        act.ShouldThrow<BrokerConfigurationException>();
    }

    [Fact]
    public void Validate_ShouldThrow_WhenEndpointsIsEmpty()
    {
        KafkaConsumerConfiguration configuration = GetValidConfiguration() with
        {
            Endpoints = new ValueReadOnlyCollection<KafkaConsumerEndpointConfiguration>([])
        };

        Action act = configuration.Validate;

        Exception exception = act.ShouldThrow<BrokerConfigurationException>();
        exception.Message.ShouldBe("At least one endpoint is required.");
    }

    [Fact]
    public void Validate_ShouldThrow_WhenEndpointIsNotValid()
    {
        KafkaConsumerConfiguration configuration = GetValidConfiguration() with
        {
            Endpoints = new ValueReadOnlyCollection<KafkaConsumerEndpointConfiguration>(
            [
                new KafkaConsumerEndpointConfiguration
                {
                    TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>(
                    [
                        new TopicPartitionOffset("", -42, Offset.Unset)
                    ])
                }
            ])
        };

        Action act = configuration.Validate;

        act.ShouldThrow<BrokerConfigurationException>();
    }

    [Fact]
    public void Validate_ShouldThrow_WhenMixingSubscriptionsWithStaticAssignments()
    {
        KafkaConsumerConfiguration configuration = GetValidConfiguration() with
        {
            Endpoints = new ValueReadOnlyCollection<KafkaConsumerEndpointConfiguration>(
            [
                new KafkaConsumerEndpointConfiguration
                {
                    TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>(
                    [
                        new TopicPartitionOffset("topic1", 1, Offset.Unset)
                    ])
                },
                new KafkaConsumerEndpointConfiguration
                {
                    TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>(
                    [
                        new TopicPartitionOffset("topic2", Partition.Any, Offset.Unset)
                    ])
                }
            ])
        };

        Action act = configuration.Validate;

        Exception exception = act.ShouldThrow<BrokerConfigurationException>();
        exception.Message.ShouldMatch("Cannot mix static partition assignments and subscriptions.*");
    }

    [Fact]
    public void Validate_ShouldNotThrow_WhenMixingConstantStaticAssignmentsAndPartitionOffsetProvider()
    {
        KafkaConsumerConfiguration configuration = GetValidConfiguration() with
        {
            Endpoints = new ValueReadOnlyCollection<KafkaConsumerEndpointConfiguration>(
            [
                new KafkaConsumerEndpointConfiguration
                {
                    TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>(
                    [
                        new TopicPartitionOffset("topic1", 1, Offset.Unset)
                    ])
                },
                new KafkaConsumerEndpointConfiguration
                {
                    TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>(
                    [
                        new TopicPartitionOffset("topic2", Partition.Any, Offset.Unset)
                    ]),
                    PartitionOffsetsProvider = _ => ValueTask.FromResult(Enumerable.Empty<TopicPartitionOffset>())
                }
            ])
        };

        Action act = configuration.Validate;

        act.ShouldNotThrow();
    }

    [Fact]
    public void Validate_ShouldThrow_WhenTopicIsSpecifiedMoreThanOnce()
    {
        KafkaConsumerConfiguration configuration = GetValidConfiguration() with
        {
            Endpoints = new ValueReadOnlyCollection<KafkaConsumerEndpointConfiguration>(
            [
                new KafkaConsumerEndpointConfiguration
                {
                    TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>(
                    [
                        new TopicPartitionOffset("topic1", 1, Offset.Unset)
                    ])
                },
                new KafkaConsumerEndpointConfiguration
                {
                    TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>(
                    [
                        new TopicPartitionOffset("topic1", 2, Offset.Unset)
                    ])
                }
            ])
        };
        Action act = configuration.Validate;

        Exception exception = act.ShouldThrow<BrokerConfigurationException>();
        exception.Message.ShouldMatch("Cannot connect to the same topic in different endpoints.*");
    }

    [Fact]
    public void Validate_ShouldThrow_WhenTopicPatternIsSpecifiedMoreThanOnce()
    {
        KafkaConsumerConfiguration configuration = GetValidConfiguration() with
        {
            Endpoints = new ValueReadOnlyCollection<KafkaConsumerEndpointConfiguration>(
            [
                new KafkaConsumerEndpointConfiguration
                {
                    TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>(
                    [
                        new TopicPartitionOffset("^topic-", Partition.Any, Offset.Unset)
                    ])
                },
                new KafkaConsumerEndpointConfiguration
                {
                    TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>(
                    [
                        new TopicPartitionOffset("^topic-", Partition.Any, Offset.Unset)
                    ])
                }
            ])
        };

        Action act = configuration.Validate;

        Exception exception = act.ShouldThrow<BrokerConfigurationException>();
        exception.Message.ShouldMatch("Cannot connect to the same topic in different endpoints.*");
    }

    [Fact]
    public void Validate_ShouldNotThrow_WhenTopicPatternMatchesTopicOfOtherEndpoint()
    {
        KafkaConsumerConfiguration configuration = GetValidConfiguration() with
        {
            Endpoints = new ValueReadOnlyCollection<KafkaConsumerEndpointConfiguration>(
            [
                new KafkaConsumerEndpointConfiguration
                {
                    TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>(
                    [
                        new TopicPartitionOffset("^topic-", Partition.Any, Offset.Unset)
                    ])
                },
                new KafkaConsumerEndpointConfiguration
                {
                    TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>(
                    [
                        new TopicPartitionOffset("topic-1", Partition.Any, Offset.Unset)
                    ])
                }
            ])
        };

        Action act = configuration.Validate;

        act.ShouldNotThrow();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Validate_ShouldThrow_WhenSubscribingWithoutGroupId(string? groupId)
    {
        KafkaConsumerConfiguration configuration = GetValidConfiguration() with
        {
            GroupId = groupId!,
            Endpoints = new ValueReadOnlyCollection<KafkaConsumerEndpointConfiguration>(
            [
                new KafkaConsumerEndpointConfiguration
                {
                    TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>(
                    [
                        new TopicPartitionOffset("topic1", Partition.Any, Offset.Unset)
                    ])
                }
            ])
        };

        Action act = configuration.Validate;

        Exception exception = act.ShouldThrow<BrokerConfigurationException>();
        exception.Message.ShouldMatch("GroupId is required when the partitions are assigned dynamically. .*");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Validate_ShouldThrow_WhenCommittingWithNoGroupId(string? groupId)
    {
        KafkaConsumerConfiguration configuration = GetValidConfiguration() with
        {
            GroupId = groupId!,
            CommitOffsets = true,
            Endpoints = new ValueReadOnlyCollection<KafkaConsumerEndpointConfiguration>(
            [
                new KafkaConsumerEndpointConfiguration
                {
                    TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>(
                    [
                        new TopicPartitionOffset("topic1", 1, Offset.Unset)
                    ])
                }
            ])
        };

        Action act = configuration.Validate;

        Exception exception = act.ShouldThrow<BrokerConfigurationException>();
        exception.Message.ShouldMatch("GroupId is required when CommitOffsets is true. .*");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Validate_ShouldThrow_WhenSpecifyingOffsetStoreWithNoGroupId(string? groupId)
    {
        KafkaConsumerConfiguration configuration = GetValidConfiguration() with
        {
            GroupId = groupId!,
            CommitOffsets = false,
            ClientSideOffsetStore = new InMemoryKafkaOffsetStoreSettings(),
            Endpoints = new ValueReadOnlyCollection<KafkaConsumerEndpointConfiguration>(
            [
                new KafkaConsumerEndpointConfiguration
                {
                    TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>(
                    [
                        new TopicPartitionOffset("topic1", 1, Offset.Unset)
                    ])
                }
            ])
        };

        Action act = configuration.Validate;

        Exception exception = act.ShouldThrow<BrokerConfigurationException>();
        exception.Message.ShouldBe("GroupId is required when ClientSideOffsetStore is set.");
    }

    [Fact]
    public void Validate_ShouldNotThrow_WhenStaticAssignmentAndNotCommittingWithoutGroupId()
    {
        KafkaConsumerConfiguration configuration = GetValidConfiguration() with
        {
            GroupId = null!,
            CommitOffsets = false,
            Endpoints = new ValueReadOnlyCollection<KafkaConsumerEndpointConfiguration>(
            [
                new KafkaConsumerEndpointConfiguration
                {
                    TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>(
                    [
                        new TopicPartitionOffset("topic1", 1, Offset.Unset)
                    ])
                }
            ])
        };

        Action act = configuration.Validate;

        act.ShouldNotThrow();
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public void Validate_ShouldThrow_WhenBootstrapServersIsNull(string? bootstrapServers)
    {
        KafkaConsumerConfiguration configuration = GetValidConfiguration() with
        {
            BootstrapServers = bootstrapServers
        };

        Action act = configuration.Validate;

        act.ShouldThrow<BrokerConfigurationException>();
    }

    [Theory]
    [InlineData(true, true, null, true)]
    [InlineData(true, false, 1, true)]
    [InlineData(true, false, 42, true)]
    [InlineData(true, true, 1, false)]
    [InlineData(true, true, 0, false)]
    [InlineData(true, true, 42, false)]
    [InlineData(true, false, null, false)]
    [InlineData(true, false, 0, false)]
    [InlineData(true, false, -1, false)]
    [InlineData(false, false, 42, false)]
    [InlineData(false, true, null, false)]
    [InlineData(false, false, null, true)]
    public void Validate_ShouldValidateCommitSettings(bool commitOffsets, bool enableAutoCommit, int? commitOffsetEach, bool isValid)
    {
        KafkaConsumerConfiguration configuration = GetValidConfiguration() with
        {
            CommitOffsets = commitOffsets,
            EnableAutoCommit = enableAutoCommit,
            CommitOffsetEach = commitOffsetEach
        };

        Action act = configuration.Validate;

        if (isValid)
            act.ShouldNotThrow();
        else
            act.ShouldThrow<BrokerConfigurationException>();
    }

    [Fact]
    public void Validate_ShouldValidateSendOffsetsToTransaction()
    {
        KafkaConsumerConfiguration configuration = GetValidConfiguration() with
        {
            SendOffsetsToTransaction = true,
            CommitOffsets = true,
            EnableAutoCommit = true
        };

        Action act = configuration.Validate;

        Exception exception = act.ShouldThrow<BrokerConfigurationException>();
        exception.Message.ShouldBe("SendOffsetsToTransaction and CommitOffsets cannot both be true.");
    }

    [Theory]
    [InlineData(1, true, true)]
    [InlineData(1, false, true)]
    [InlineData(42, true, true)]
    [InlineData(42, false, false)]
    [InlineData(0, true, false)]
    [InlineData(0, false, false)]
    [InlineData(-1, true, false)]
    [InlineData(-1, false, false)]
    public void Validate_ShouldValidateMaxDegreeOfParallelism(int value, bool processPartitionsIndependently, bool isValid)
    {
        KafkaConsumerConfiguration configuration = GetValidConfiguration() with
        {
            ProcessPartitionsIndependently = processPartitionsIndependently,
            MaxDegreeOfParallelism = value
        };

        Action act = configuration.Validate;

        if (isValid)
        {
            act.ShouldNotThrow();
        }
        else
        {
            Exception exception = act.ShouldThrow<BrokerConfigurationException>();
            exception.Message.ShouldBe(
                value < 1
                    ? "MaxDegreeOfParallelism must be greater than or equal to 1."
                    : "MaxDegreeOfParallelism cannot be greater than 1 when ProcessPartitionsIndependently is false.");
        }
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(42, true)]
    [InlineData(0, false)]
    [InlineData(-1, false)]
    public void Validate_ShouldValidateBackpressureLimit(int value, bool isValid)
    {
        KafkaConsumerConfiguration configuration = GetValidConfiguration() with
        {
            BackpressureLimit = value
        };

        Action act = configuration.Validate;

        if (isValid)
        {
            act.ShouldNotThrow();
        }
        else
        {
            Exception exception = act.ShouldThrow<BrokerConfigurationException>();
            exception.Message.ShouldBe("BackpressureLimit must be greater than or equal to 1.");
        }
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(42, true)]
    [InlineData(0, false)]
    [InlineData(-1, false)]
    public void Validate_ShouldValidateGetMetadataTimeout(int valueInSeconds, bool isValid)
    {
        KafkaConsumerConfiguration configuration = GetValidConfiguration() with
        {
            GetMetadataTimeout = TimeSpan.FromSeconds(valueInSeconds)
        };

        Action act = configuration.Validate;

        if (isValid)
        {
            act.ShouldNotThrow();
        }
        else
        {
            Exception exception = act.ShouldThrow<BrokerConfigurationException>();
            exception.Message.ShouldBe("GetMetadataTimeout must be greater than zero.");
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Validate_ShouldThrow_WhenPollingTimeoutIsNotPositive(int ticks)
    {
        KafkaConsumerConfiguration configuration = GetValidConfiguration() with
        {
            PollingTimeout = TimeSpan.FromTicks(ticks)
        };

        Action act = configuration.Validate;

        act.ShouldThrow<BrokerConfigurationException>().Message.ShouldBe("PollingTimeout must be greater than zero.");
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(1, true)]
    [InlineData(0, false)]
    [InlineData(-1, false)]
    public void Validate_ShouldValidateStallDetectionThreshold(int? ticks, bool isValid)
    {
        KafkaConsumerConfiguration configuration = GetValidConfiguration() with
        {
            StallDetectionThreshold = ticks == null ? null : TimeSpan.FromTicks(ticks.Value)
        };

        Action act = configuration.Validate;

        if (isValid)
            act.ShouldNotThrow();
        else
            act.ShouldThrow<BrokerConfigurationException>().Message.ShouldBe("StallDetectionThreshold must be greater than zero.");
    }

    [Fact]
    public void Validate_ShouldThrow_WhenProcessingPartitionsTogetherWithBatchAndNoBatch()
    {
        KafkaConsumerConfiguration configuration = GetValidConfiguration() with
        {
            ProcessPartitionsIndependently = false,
            Endpoints = new ValueReadOnlyCollection<KafkaConsumerEndpointConfiguration>(
            [
                new KafkaConsumerEndpointConfiguration
                {
                    TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>(
                    [
                        new TopicPartitionOffset("topic1", Partition.Any, Offset.Unset)
                    ]),
                    Batch = new BatchSettings
                    {
                        Size = 42
                    }
                },
                new KafkaConsumerEndpointConfiguration
                {
                    TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>(
                    [
                        new TopicPartitionOffset("topic2", Partition.Any, Offset.Unset)
                    ])
                }
            ])
        };

        Action act = configuration.Validate;

        Exception exception = act.ShouldThrow<BrokerConfigurationException>();
        exception.Message.ShouldBe(
            "All endpoints must use the same batch settings when ProcessPartitionsIndependently is false. " +
            "Use separate consumers for the endpoints with different batch settings.");
    }

    [Fact]
    public void Validate_ShouldThrow_WhenProcessingPartitionsTogetherWithDifferentBatchSettings()
    {
        KafkaConsumerConfiguration configuration = GetValidConfiguration() with
        {
            ProcessPartitionsIndependently = false,
            Endpoints = new ValueReadOnlyCollection<KafkaConsumerEndpointConfiguration>(
            [
                new KafkaConsumerEndpointConfiguration
                {
                    TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>(
                    [
                        new TopicPartitionOffset("topic1", Partition.Any, Offset.Unset)
                    ]),
                    Batch = new BatchSettings
                    {
                        Size = 42
                    }
                },
                new KafkaConsumerEndpointConfiguration
                {
                    TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>(
                    [
                        new TopicPartitionOffset("topic2", Partition.Any, Offset.Unset)
                    ]),
                    Batch = new BatchSettings
                    {
                        Size = 31337
                    }
                }
            ])
        };

        Action act = configuration.Validate;

        Exception exception = act.ShouldThrow<BrokerConfigurationException>();
        exception.Message.ShouldBe(
            "All endpoints must use the same batch settings when ProcessPartitionsIndependently is false. " +
            "Use separate consumers for the endpoints with different batch settings.");
    }

    [Fact]
    public void Validate_ShouldThrow_WhenProcessingPartitionsTogetherWithDifferentBatchMaxWaitTime()
    {
        KafkaConsumerConfiguration configuration = GetValidConfiguration() with
        {
            ProcessPartitionsIndependently = false,
            Endpoints = new ValueReadOnlyCollection<KafkaConsumerEndpointConfiguration>(
            [
                new KafkaConsumerEndpointConfiguration
                {
                    TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>(
                    [
                        new TopicPartitionOffset("topic1", Partition.Any, Offset.Unset)
                    ]),
                    Batch = new BatchSettings
                    {
                        Size = 42,
                        MaxWaitTime = TimeSpan.FromSeconds(1)
                    }
                },
                new KafkaConsumerEndpointConfiguration
                {
                    TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>(
                    [
                        new TopicPartitionOffset("topic2", Partition.Any, Offset.Unset)
                    ]),
                    Batch = new BatchSettings
                    {
                        Size = 42,
                        MaxWaitTime = TimeSpan.FromSeconds(2)
                    }
                }
            ])
        };

        Action act = configuration.Validate;

        Exception exception = act.ShouldThrow<BrokerConfigurationException>();
        exception.Message.ShouldBe(
            "All endpoints must use the same batch settings when ProcessPartitionsIndependently is false. " +
            "Use separate consumers for the endpoints with different batch settings.");
    }

    [Fact]
    public void Validate_ShouldNotThrow_WhenProcessingPartitionsTogetherWithSameBatchSettings()
    {
        KafkaConsumerConfiguration configuration = GetValidConfiguration() with
        {
            ProcessPartitionsIndependently = false,
            Endpoints = new ValueReadOnlyCollection<KafkaConsumerEndpointConfiguration>(
            [
                new KafkaConsumerEndpointConfiguration
                {
                    TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>(
                    [
                        new TopicPartitionOffset("topic1", Partition.Any, Offset.Unset)
                    ]),
                    Batch = new BatchSettings
                    {
                        Size = 42,
                        MaxWaitTime = TimeSpan.FromSeconds(1)
                    }
                },
                new KafkaConsumerEndpointConfiguration
                {
                    TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>(
                    [
                        new TopicPartitionOffset("topic2", Partition.Any, Offset.Unset)
                    ]),
                    Batch = new BatchSettings
                    {
                        Size = 42,
                        MaxWaitTime = TimeSpan.FromSeconds(1)
                    }
                }
            ])
        };

        Action act = configuration.Validate;

        act.ShouldNotThrow();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Validate_ShouldThrow_WhenProcessingPartitionsTogetherWithStreamingAndOtherEndpoint(bool otherEndpointAllowsStreaming)
    {
        KafkaConsumerConfiguration configuration = GetValidConfiguration() with
        {
            ProcessPartitionsIndependently = false,
            Endpoints = new ValueReadOnlyCollection<KafkaConsumerEndpointConfiguration>(
            [
                new KafkaConsumerEndpointConfiguration
                {
                    TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>(
                    [
                        new TopicPartitionOffset("topic1", Partition.Any, Offset.Unset)
                    ]),
                    AllowStreaming = true
                },
                new KafkaConsumerEndpointConfiguration
                {
                    TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>(
                    [
                        new TopicPartitionOffset("topic2", Partition.Any, Offset.Unset)
                    ]),
                    AllowStreaming = otherEndpointAllowsStreaming
                }
            ])
        };

        Action act = configuration.Validate;

        Exception exception = act.ShouldThrow<BrokerConfigurationException>();
        exception.Message.ShouldBe(
            "A streaming endpoint must be the only endpoint of the consumer when ProcessPartitionsIndependently is false. " +
            "Use separate consumers for the other endpoints.");
    }

    [Fact]
    public void Validate_ShouldNotThrow_WhenProcessingPartitionsTogetherWithSingleStreamingEndpoint()
    {
        KafkaConsumerConfiguration configuration = GetValidConfiguration() with
        {
            ProcessPartitionsIndependently = false,
            Endpoints = new ValueReadOnlyCollection<KafkaConsumerEndpointConfiguration>(
            [
                new KafkaConsumerEndpointConfiguration
                {
                    TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>(
                    [
                        new TopicPartitionOffset("topic1", Partition.Any, Offset.Unset),
                        new TopicPartitionOffset("topic2", Partition.Any, Offset.Unset)
                    ]),
                    AllowStreaming = true
                }
            ])
        };

        Action act = configuration.Validate;

        act.ShouldNotThrow();
    }

    [Fact]
    public void Validate_ShouldNotThrow_WhenProcessingPartitionsIndependentlyWithMultipleStreamingEndpoints()
    {
        KafkaConsumerConfiguration configuration = GetValidConfiguration() with
        {
            ProcessPartitionsIndependently = true,
            Endpoints = new ValueReadOnlyCollection<KafkaConsumerEndpointConfiguration>(
            [
                new KafkaConsumerEndpointConfiguration
                {
                    TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>(
                    [
                        new TopicPartitionOffset("topic1", Partition.Any, Offset.Unset)
                    ]),
                    AllowStreaming = true
                },
                new KafkaConsumerEndpointConfiguration
                {
                    TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>(
                    [
                        new TopicPartitionOffset("topic2", Partition.Any, Offset.Unset)
                    ]),
                    AllowStreaming = true
                }
            ])
        };

        Action act = configuration.Validate;

        act.ShouldNotThrow();
    }

    [Fact]
    public void Validate_ShouldNotThrow_WhenProcessingPartitionsTogetherWithMultipleEndpointsWithoutBatch()
    {
        KafkaConsumerConfiguration configuration = GetValidConfiguration() with
        {
            ProcessPartitionsIndependently = false,
            Endpoints = new ValueReadOnlyCollection<KafkaConsumerEndpointConfiguration>(
            [
                new KafkaConsumerEndpointConfiguration
                {
                    TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>(
                    [
                        new TopicPartitionOffset("topic1", Partition.Any, Offset.Unset)
                    ])
                },
                new KafkaConsumerEndpointConfiguration
                {
                    TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>(
                    [
                        new TopicPartitionOffset("topic2", Partition.Any, Offset.Unset)
                    ])
                }
            ])
        };

        Action act = configuration.Validate;

        act.ShouldNotThrow();
    }

    [Fact]
    public void Validate_ShouldNotThrow_WhenProcessingPartitionsIndependentlyWithDifferentBatchSettings()
    {
        KafkaConsumerConfiguration configuration = GetValidConfiguration() with
        {
            ProcessPartitionsIndependently = true,
            Endpoints = new ValueReadOnlyCollection<KafkaConsumerEndpointConfiguration>(
            [
                new KafkaConsumerEndpointConfiguration
                {
                    TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>(
                    [
                        new TopicPartitionOffset("topic1", Partition.Any, Offset.Unset)
                    ]),
                    Batch = new BatchSettings
                    {
                        Size = 42
                    }
                },
                new KafkaConsumerEndpointConfiguration
                {
                    TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>(
                    [
                        new TopicPartitionOffset("topic2", Partition.Any, Offset.Unset)
                    ]),
                    Batch = new BatchSettings
                    {
                        Size = 31337
                    }
                },
                new KafkaConsumerEndpointConfiguration
                {
                    TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>(
                    [
                        new TopicPartitionOffset("topic3", Partition.Any, Offset.Unset)
                    ])
                }
            ])
        };

        Action act = configuration.Validate;

        act.ShouldNotThrow();
    }

    [Fact]
    public void ToConfluentConfig_ShouldReturnConfluentConfig()
    {
        KafkaConsumerConfiguration configuration = GetValidConfiguration() with
        {
            BootstrapServers = "PLAINTEXT://tests",
            GroupId = "group-42",
            FetchMaxBytes = 42
        };

        ConsumerConfig confluentConfig = configuration.ToConfluentConfig();

        confluentConfig.BootstrapServers.ShouldBe("PLAINTEXT://tests");
        confluentConfig.GroupId.ShouldBe("group-42");
        confluentConfig.FetchMaxBytes.ShouldBe(42);
    }

    [Fact]
    public void ToConfluentConfig_ShouldDisableAutoOffsetStore()
    {
        KafkaConsumerConfiguration configuration = GetValidConfiguration() with
        {
            BootstrapServers = "PLAINTEXT://tests"
        };

        ConsumerConfig confluentConfig = configuration.ToConfluentConfig();

        confluentConfig.EnableAutoOffsetStore.ShouldBe(false);
    }

    [InlineData(null)]
    [InlineData("")]
    [Theory]
    public void ToConfluentConfig_ShouldSetGroupIdToUnset_WhenNullOrEmpty(string? groupId)
    {
        KafkaConsumerConfiguration configuration = GetValidConfiguration() with
        {
            GroupId = groupId
        };

        ConsumerConfig confluentConfig = configuration.ToConfluentConfig();

        confluentConfig.GroupId.ShouldBe(KafkaConsumerConfiguration.UnsetGroupId);
    }

    [Fact]
    public void ToConfluentConfig_ShouldSetGroupId_WhenNotNullOrEmpty()
    {
        KafkaConsumerConfiguration configuration = GetValidConfiguration() with
        {
            GroupId = "group1"
        };

        ConsumerConfig confluentConfig = configuration.ToConfluentConfig();

        confluentConfig.GroupId.ShouldBe("group1");
    }

    [Theory]
    [InlineData(CatchUpMode.KeepConsuming)]
    [InlineData(CatchUpMode.Disconnect)]
    public void ToConfluentConfig_ShouldEnablePartitionEof_WhenCatchingUp(CatchUpMode catchUpMode)
    {
        KafkaConsumerConfiguration configuration = GetValidConfiguration() with
        {
            EnablePartitionEof = false,
            CatchUpMode = catchUpMode
        };

        ConsumerConfig confluentConfig = configuration.ToConfluentConfig();

        confluentConfig.EnablePartitionEof.ShouldBe(true);
    }

    [Fact]
    public void ToConfluentConfig_ShouldNotEnablePartitionEof_WhenNotCatchingUp()
    {
        KafkaConsumerConfiguration configuration = GetValidConfiguration() with
        {
            EnablePartitionEof = false,
            CatchUpMode = CatchUpMode.None
        };

        ConsumerConfig confluentConfig = configuration.ToConfluentConfig();

        confluentConfig.EnablePartitionEof.ShouldBe(false);
    }

    [Fact]
    public void ToConfluentAdminClientConfig_ShouldReturnConfigWithoutConsumerSpecificSettings()
    {
        KafkaConsumerConfiguration configuration = GetValidConfiguration() with
        {
            BootstrapServers = "PLAINTEXT://tests",
            GroupId = "group-42",
            FetchMaxBytes = 42
        };

        AdminClientConfig confluentConfig = configuration.ToConfluentAdminClientConfig();

        confluentConfig.BootstrapServers.ShouldBe("PLAINTEXT://tests");
        confluentConfig.ShouldNotContain(config => config.Key == "group.id");
        confluentConfig.ShouldNotContain(config => config.Key == "fetch.max.bytes");
    }

    private static KafkaConsumerConfiguration GetValidConfiguration() =>
        new()
        {
            Endpoints = new ValueReadOnlyCollection<KafkaConsumerEndpointConfiguration>(
            [
                new KafkaConsumerEndpointConfiguration
                {
                    TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>(
                    [
                        new TopicPartitionOffset("topic", 42, Offset.Unset)
                    ])
                }
            ]),
            BootstrapServers = "PLAINTEXT://tests",
            GroupId = "group-42"
        };
}
