// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Consuming.KafkaOffsetStore;
using Silverback.Tests.Logging;
using Xunit;

namespace Silverback.Tests.Storage.Memory.Messaging.Consuming.KafkaOffsetStore;

public class InMemoryKafkaOffsetStoreTests
{
    [Fact]
    public async Task GetStoredOffsets_ShouldReturnStoredOffsetsForGroup()
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddKafka().AddInMemoryKafkaOffsetStore()));

        InMemoryKafkaOffsetStoreSettings kafkaOffsetStoreSettings = new();
        IKafkaOffsetStoreFactory factory = serviceProvider.GetRequiredService<IKafkaOffsetStoreFactory>();
        InMemoryKafkaOffsetStore store = (InMemoryKafkaOffsetStore)factory.GetStore(kafkaOffsetStoreSettings, serviceProvider);

        await store.StoreOffsetsAsync(
            "group1",
            [
                new KafkaOffsetUpdate(new KafkaOffset("topic1", 0, 42), false),
                new KafkaOffsetUpdate(new KafkaOffset("topic1", 1, 42), false)
            ]);
        await store.StoreOffsetsAsync(
            "group2",
            [
                new KafkaOffsetUpdate(new KafkaOffset("topic1", 0, 42), false)
            ]);

        IReadOnlyCollection<KafkaOffset> offsets = store.GetStoredOffsets("group1");

        offsets.Count.ShouldBe(2);
        offsets.ShouldBe(
            [
                new KafkaOffset("topic1", 0, 42),
                new KafkaOffset("topic1", 1, 42)
            ],
            true);
    }

    [Fact]
    public async Task GetStoredOffsets_ShouldReturnSnapshot()
    {
        InMemoryKafkaOffsetStore store = new();
        await store.StoreOffsetsAsync("group1", [new KafkaOffsetUpdate(new KafkaOffset("topic1", 0, 42), false)]);

        IReadOnlyCollection<KafkaOffset> offsets = store.GetStoredOffsets("group1");
        await store.StoreOffsetsAsync("group1", [new KafkaOffsetUpdate(new KafkaOffset("topic1", 1, 42), false)]);

        offsets.ShouldBe([new KafkaOffset("topic1", 0, 42)]);
    }

    [Fact]
    public async Task GetStoredOffsets_ShouldReturnEmptyCollection_WhenNoOffsetsAreStoredForGroup()
    {
        InMemoryKafkaOffsetStore store = new();
        await store.StoreOffsetsAsync("group1", [new KafkaOffsetUpdate(new KafkaOffset("topic1", 0, 42), false)]);

        IReadOnlyCollection<KafkaOffset> offsets = store.GetStoredOffsets("group2");

        offsets.ShouldBeEmpty();
    }

    [Fact]
    public async Task StoreOffsetsAsync_ShouldStoreOffsets()
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddKafka().AddInMemoryKafkaOffsetStore()));

        InMemoryKafkaOffsetStoreSettings kafkaOffsetStoreSettings = new();
        IKafkaOffsetStoreFactory factory = serviceProvider.GetRequiredService<IKafkaOffsetStoreFactory>();
        IKafkaOffsetStore store = factory.GetStore(kafkaOffsetStoreSettings, serviceProvider);

        KafkaOffset[] offsets =
        [
            new("topic1", 3, 42),
            new("topic1", 5, 42)
        ];

        await store.StoreOffsetsAsync("group1", [.. offsets.Select(offset => new KafkaOffsetUpdate(offset, false))]);

        IReadOnlyCollection<KafkaOffset> storedOffsets = store.GetStoredOffsets("group1");
        storedOffsets.Count.ShouldBe(2);
        storedOffsets.ShouldBe(offsets);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StoreOffsetsAsync_ShouldReplaceLowerOffset(bool replace)
    {
        IKafkaOffsetStore store = new InMemoryKafkaOffsetStore();
        await store.StoreOffsetsAsync("group1", [new KafkaOffsetUpdate(new KafkaOffset("topic1", 0, 42), false)]);

        await store.StoreOffsetsAsync("group1", [new KafkaOffsetUpdate(new KafkaOffset("topic1", 0, 43), replace)]);

        store.GetStoredOffsets("group1").ShouldBe([new KafkaOffset("topic1", 0, 43)]);
    }

    [Fact]
    public async Task StoreOffsetsAsync_ShouldKeepGreaterOffset_WhenNotReplacing()
    {
        IKafkaOffsetStore store = new InMemoryKafkaOffsetStore();
        await store.StoreOffsetsAsync("group1", [new KafkaOffsetUpdate(new KafkaOffset("topic1", 0, 42), false)]);

        await store.StoreOffsetsAsync("group1", [new KafkaOffsetUpdate(new KafkaOffset("topic1", 0, 41), false)]);

        store.GetStoredOffsets("group1").ShouldBe([new KafkaOffset("topic1", 0, 42)]);
    }

    [Fact]
    public async Task StoreOffsetsAsync_ShouldReplaceGreaterOffset_WhenReplacing()
    {
        IKafkaOffsetStore store = new InMemoryKafkaOffsetStore();
        await store.StoreOffsetsAsync("group1", [new KafkaOffsetUpdate(new KafkaOffset("topic1", 0, 42), false)]);

        await store.StoreOffsetsAsync("group1", [new KafkaOffsetUpdate(new KafkaOffset("topic1", 0, 10), true)]);

        store.GetStoredOffsets("group1").ShouldBe([new KafkaOffset("topic1", 0, 10)]);
    }

    [Fact]
    public async Task StoreOffsetsAsync_ShouldReplaceGreaterOffsetsOfReplacingPartitionsOnly()
    {
        IKafkaOffsetStore store = new InMemoryKafkaOffsetStore();
        await store.StoreOffsetsAsync(
            "group1",
            [
                new KafkaOffsetUpdate(new KafkaOffset("topic1", 0, 42), false),
                new KafkaOffsetUpdate(new KafkaOffset("topic1", 1, 42), false),
                new KafkaOffsetUpdate(new KafkaOffset("topic2", 0, 42), false)
            ]);
        await store.StoreOffsetsAsync("group2", [new KafkaOffsetUpdate(new KafkaOffset("topic1", 1, 42), false)]);

        await store.StoreOffsetsAsync(
            "group1",
            [
                new KafkaOffsetUpdate(new KafkaOffset("topic1", 0, 10), false),
                new KafkaOffsetUpdate(new KafkaOffset("topic1", 1, 11), true),
                new KafkaOffsetUpdate(new KafkaOffset("topic1", 2, 12), true),
                new KafkaOffsetUpdate(new KafkaOffset("topic2", 0, 50), false),
                new KafkaOffsetUpdate(new KafkaOffset("topic2", 1, 13), false)
            ]);

        store.GetStoredOffsets("group1").ShouldBe(
            [
                new KafkaOffset("topic1", 0, 42),
                new KafkaOffset("topic1", 1, 11),
                new KafkaOffset("topic1", 2, 12),
                new KafkaOffset("topic2", 0, 50),
                new KafkaOffset("topic2", 1, 13)
            ],
            true);
        store.GetStoredOffsets("group2").ShouldBe([new KafkaOffset("topic1", 1, 42)]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StoreOffsetsAsync_ShouldSucceed_WhenSameOffsetIsStoredAgain(bool replace)
    {
        IKafkaOffsetStore store = new InMemoryKafkaOffsetStore();
        KafkaOffsetUpdate[] updates =
        [
            new(new KafkaOffset("topic1", 0, 42), replace),
            new(new KafkaOffset("topic1", 1, 42), replace)
        ];
        await store.StoreOffsetsAsync("group1", updates);

        await store.StoreOffsetsAsync("group1", updates);

        store.GetStoredOffsets("group1").ShouldBe([new KafkaOffset("topic1", 0, 42), new KafkaOffset("topic1", 1, 42)], true);
    }

    [Fact]
    public async Task StoreOffsetsAsync_ShouldStoreOffsetsGreaterThanInt32()
    {
        IKafkaOffsetStore store = new InMemoryKafkaOffsetStore();
        await store.StoreOffsetsAsync("group1", [new KafkaOffsetUpdate(new KafkaOffset("topic1", 0, 2_147_483_648), false)]);

        await store.StoreOffsetsAsync(
            "group1",
            [
                new KafkaOffsetUpdate(new KafkaOffset("topic1", 0, 5_000_000_000), false),
                new KafkaOffsetUpdate(new KafkaOffset("topic1", 1, long.MaxValue), true)
            ]);

        store.GetStoredOffsets("group1").ShouldBe(
            [
                new KafkaOffset("topic1", 0, 5_000_000_000),
                new KafkaOffset("topic1", 1, long.MaxValue)
            ],
            true);
    }

    [Fact]
    public async Task StoreOffsetsAsync_ShouldKeepGreatestOffset_WhenStoringConcurrently()
    {
        IKafkaOffsetStore store = new InMemoryKafkaOffsetStore();

        await Task.WhenAll(
            Enumerable.Range(1, 20).Select(offset => Task.Run(() => store.StoreOffsetsAsync(
                "group1",
                [
                    new KafkaOffsetUpdate(new KafkaOffset("topic1", 0, offset), false),
                    new KafkaOffsetUpdate(new KafkaOffset("topic1", 1, 100 - offset), false)
                ]))));

        store.GetStoredOffsets("group1").ShouldBe([new KafkaOffset("topic1", 0, 20), new KafkaOffset("topic1", 1, 99)], true);
    }
}
