// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Threading.Tasks;
using Confluent.Kafka;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Configuration.Kafka;
using Silverback.Messaging.Consuming.KafkaOffsetStore;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Messaging.Consuming.KafkaOffsetStore;

public class StoredOffsetLoaderTests
{
    private readonly KafkaOffsetStoreFactory _storeFactory = new();

    private readonly KafkaConsumerConfiguration _consumerConfiguration = new()
    {
        GroupId = "test-group",
        ClientSideOffsetStore = new InMemoryKafkaOffsetStoreSettings()
    };

    private readonly IServiceProvider _serviceProvider = Substitute.For<IServiceProvider>();

    public StoredOffsetLoaderTests()
    {
        _storeFactory.AddFactory<InMemoryKafkaOffsetStoreSettings>((_, _) => new InMemoryKafkaOffsetStore());
    }

    [Fact]
    public void LoadStoredOffsets_ShouldNotReadStoreAgain_WhenApplyingOffsets()
    {
        IKafkaOffsetStore store = Substitute.For<IKafkaOffsetStore>();
        store.GetStoredOffsets("test-group").Returns([new KafkaOffset("test-topic", 42, 5)]);
        KafkaOffsetStoreFactory storeFactory = new();
        storeFactory.AddFactory<InMemoryKafkaOffsetStoreSettings>((_, _) => store);

        StoredOffsetsLoader loader = new(storeFactory, _consumerConfiguration, _serviceProvider);
        loader.LoadStoredOffsets();

        TopicPartitionOffset result = loader.ApplyStoredOffset(new TopicPartitionOffset("test-topic", 42, 3));

        result.Offset.Value.ShouldBe(6);
        store.Received(1).GetStoredOffsets("test-group");
    }

    [Fact]
    public void LoadStoredOffsets_ShouldDoNothing_WhenOffsetStoreIsNotConfigured()
    {
        StoredOffsetsLoader loader = new(_storeFactory, new KafkaConsumerConfiguration { GroupId = "test-group" }, _serviceProvider);

        loader.LoadStoredOffsets();

        loader.ApplyStoredOffset(new TopicPartitionOffset("test-topic", 42, 3)).Offset.Value.ShouldBe(3);
    }

    [Fact]
    public void LoadStoredOffsets_ShouldThrow_WhenGroupIdIsNotSet()
    {
        IKafkaOffsetStore store = Substitute.For<IKafkaOffsetStore>();
        KafkaOffsetStoreFactory storeFactory = new();
        storeFactory.AddFactory<InMemoryKafkaOffsetStoreSettings>((_, _) => store);
        StoredOffsetsLoader loader = new(
            storeFactory,
            new KafkaConsumerConfiguration { ClientSideOffsetStore = new InMemoryKafkaOffsetStoreSettings() },
            _serviceProvider);

        Action act = loader.LoadStoredOffsets;

        act.ShouldThrow<InvalidOperationException>().Message.ShouldBe("GroupId not set.");
        store.DidNotReceive().GetStoredOffsets(Arg.Any<string>());
    }

    [Theory]
    [InlineData(10, 5)]
    [InlineData(5, 5)]
    public async Task ApplyStoredOffset_ShouldReturnStoredOffset_WhenGreaterOrEqualThanCurrent(int storedOffset, int currentOffset)
    {
        await _storeFactory.GetStore(_consumerConfiguration.ClientSideOffsetStore!, _serviceProvider)
            .StoreOffsetsAsync(
                "test-group",
                [
                    new KafkaOffsetUpdate(new KafkaOffset("test-topic", 1, -1), false),
                    new KafkaOffsetUpdate(new KafkaOffset("test-topic", 2, -1), false),
                    new KafkaOffsetUpdate(new KafkaOffset("test-topic", 42, storedOffset), false)
                ]);

        StoredOffsetsLoader loader = new(_storeFactory, _consumerConfiguration, _serviceProvider);

        TopicPartitionOffset result = loader.ApplyStoredOffset(new TopicPartitionOffset("test-topic", 42, currentOffset));

        result.Offset.Value.ShouldBe(storedOffset + 1);
        result.Topic.ShouldBe("test-topic");
        result.Partition.Value.ShouldBe(42);
    }

    [Fact]
    public async Task ApplyStoredOffset_ShouldReturnCurrentOffset_WhenStoredOffsetIsLessThanCurrent()
    {
        await _storeFactory.GetStore(_consumerConfiguration.ClientSideOffsetStore!, _serviceProvider)
            .StoreOffsetsAsync(
                "test-group",
                [
                    new KafkaOffsetUpdate(new KafkaOffset("test-topic", 1, -1), false),
                    new KafkaOffsetUpdate(new KafkaOffset("test-topic", 2, -1), false),
                    new KafkaOffsetUpdate(new KafkaOffset("test-topic", 42, 5), false)
                ]);

        StoredOffsetsLoader loader = new(_storeFactory, _consumerConfiguration, _serviceProvider);

        TopicPartitionOffset result = loader.ApplyStoredOffset(new TopicPartitionOffset("test-topic", 42, 10));

        result.Offset.Value.ShouldBe(10);
        result.Topic.ShouldBe("test-topic");
        result.Partition.Value.ShouldBe(42);
    }

    [Fact]
    public void ApplyStoredOffset_ShouldReturnCurrentOffset_WhenNoStoredOffset()
    {
        StoredOffsetsLoader loader = new(_storeFactory, _consumerConfiguration, _serviceProvider);

        TopicPartitionOffset result = loader.ApplyStoredOffset(new TopicPartitionOffset("test-topic", 42, 5));

        result.Offset.Value.ShouldBe(5);
        result.Topic.ShouldBe("test-topic");
        result.Partition.Value.ShouldBe(42);
    }
}
