// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Consuming.KafkaOffsetStore;
using Silverback.Tests.Logging;
using Xunit;

namespace Silverback.Tests.Storage.Memory.Messaging.Configuration;

public partial class BrokerOptionsBuilderMemoryExtensionsTests
{
    [Fact]
    public void AddInMemoryKafkaOffsetStore_ShouldConfigureOffsetStoreFactories()
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddKafka().AddInMemoryKafkaOffsetStore()));

        IKafkaOffsetStoreFactory factory = serviceProvider.GetRequiredService<IKafkaOffsetStoreFactory>();

        IKafkaOffsetStore store = factory.GetStore(new InMemoryKafkaOffsetStoreSettings(), serviceProvider);

        store.ShouldBeOfType<InMemoryKafkaOffsetStore>();
    }

    [Fact]
    public void AddInMemoryKafkaOffsetStore_ShouldNotThrow_WhenCalledTwice()
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddKafka().AddInMemoryKafkaOffsetStore().AddInMemoryKafkaOffsetStore()));

        IKafkaOffsetStoreFactory factory = serviceProvider.GetRequiredService<IKafkaOffsetStoreFactory>();

        IKafkaOffsetStore store = factory.GetStore(new InMemoryKafkaOffsetStoreSettings(), serviceProvider);

        store.ShouldBeOfType<InMemoryKafkaOffsetStore>();
    }

    [Fact]
    public void AddInMemoryKafkaOffsetStore_ShouldThrow_WhenKafkaNotAdded()
    {
        BrokerOptionsBuilder builder = new(new SilverbackBuilder(new ServiceCollection()));

        Action act = () => builder.AddInMemoryKafkaOffsetStore();

        act.ShouldThrow<InvalidOperationException>().Message.ShouldBe("OffsetStoreFactory not found, AddKafka has not been called.");
    }

    [Fact]
    public void UseInMemoryKafkaOffsetStore_ShouldThrow_WhenKafkaNotAdded()
    {
        BrokerOptionsBuilder builder = new(new SilverbackBuilder(new ServiceCollection()));

        Action act = () => builder.UseInMemoryKafkaOffsetStore();

        act.ShouldThrow<InvalidOperationException>().Message.ShouldBe("OffsetStoreFactory not found, AddKafka has not been called.");
    }

    [Fact]
    public void UseInMemoryKafkaOffsetStore_ShouldOverrideAllOffsetStoreSettingsTypes()
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddKafka().UseInMemoryKafkaOffsetStore()));

        KafkaOffsetStoreFactory factory = serviceProvider.GetRequiredService<KafkaOffsetStoreFactory>();

        factory.AddFactory<KafkaOffsetStoreSettings1>((_, _) => new KafkaOffsetStore1());
        factory.AddFactory<KafkaOffsetStoreSettings2>((_, _) => new KafkaOffsetStore2());

        IKafkaOffsetStore store1 = factory.GetStore(new KafkaOffsetStoreSettings1(), serviceProvider);
        IKafkaOffsetStore store2 = factory.GetStore(new KafkaOffsetStoreSettings2(), serviceProvider);

        store1.ShouldBeOfType<InMemoryKafkaOffsetStore>();
        store2.ShouldBeOfType<InMemoryKafkaOffsetStore>();
    }

    private record KafkaOffsetStoreSettings1 : KafkaOffsetStoreSettings;

    private record KafkaOffsetStoreSettings2 : KafkaOffsetStoreSettings;

    private class KafkaOffsetStore1 : IKafkaOffsetStore
    {
        public IReadOnlyCollection<KafkaOffset> GetStoredOffsets(string groupId) => throw new NotSupportedException();

        public Task StoreOffsetsAsync(string groupId, IReadOnlyCollection<KafkaOffsetUpdate> offsets, ISilverbackContext? context = null) =>
            throw new NotSupportedException();
    }

    private class KafkaOffsetStore2 : IKafkaOffsetStore
    {
        public IReadOnlyCollection<KafkaOffset> GetStoredOffsets(string groupId) => throw new NotSupportedException();

        public Task StoreOffsetsAsync(string groupId, IReadOnlyCollection<KafkaOffsetUpdate> offsets, ISilverbackContext? context = null) =>
            throw new NotSupportedException();
    }
}
