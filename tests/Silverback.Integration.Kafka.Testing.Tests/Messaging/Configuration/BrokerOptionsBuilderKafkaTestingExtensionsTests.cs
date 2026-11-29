// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Kafka;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Configuration.Kafka;
using Silverback.Messaging.Serialization;
using Silverback.Testing;
using Silverback.Tests.Logging;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Testing.Messaging.Configuration;

public class BrokerOptionsBuilderKafkaTestingExtensionsTests
{
    [Fact]
    public void AddMockedKafka_ShouldAddKafkaWithMockedClients()
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedKafka()));

        serviceProvider.GetRequiredService<IKafkaTransactionalProducerCollection>().ShouldBeEmpty();
        serviceProvider.GetRequiredService<IConfluentProducerBuilder>().ShouldBeOfType<MockedConfluentProducerBuilder>();
        serviceProvider.GetRequiredService<IConfluentConsumerBuilder>().ShouldBeOfType<MockedConfluentConsumerBuilder>();
        serviceProvider.GetRequiredService<IConfluentAdminClientFactory>().ShouldBeOfType<MockedConfluentAdminClientFactory>();
        serviceProvider.GetRequiredService<IKafkaTestingHelper>().ShouldBeOfType<KafkaTestingHelper>();
    }

    [Fact]
    public void AddMockedKafka_ShouldApplyOptions()
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedKafka(mockedKafkaOptions => mockedKafkaOptions.WithDefaultPartitionsCount(2))));

        serviceProvider.GetRequiredService<IMockedKafkaOptions>().DefaultPartitionsCount.ShouldBe(2);
    }

    [Fact]
    public void AddMockedKafka_ShouldKeepMockedClients_WhenAddKafkaIsCalledAfterwards()
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedKafka().AddKafka()));

        serviceProvider.GetRequiredService<IConfluentProducerBuilder>().ShouldBeOfType<MockedConfluentProducerBuilder>();
        serviceProvider.GetRequiredService<IConfluentConsumerBuilder>().ShouldBeOfType<MockedConfluentConsumerBuilder>();
        serviceProvider.GetRequiredService<IConfluentAdminClientFactory>().ShouldBeOfType<MockedConfluentAdminClientFactory>();
    }

    [Fact]
    public void AddMockedConfluentSchemaRegistry_ShouldAddMockedSchemaRegistry()
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedKafka().AddMockedConfluentSchemaRegistry()));

        serviceProvider.GetRequiredService<IConfluentSchemaRegistryClientFactory>().ShouldBeOfType<MockedConfluentSchemaRegistryClientFactory>();
    }

    [Fact]
    public void AddMockedConfluentSchemaRegistry_ShouldKeepMockedSchemaRegistry_WhenAddConfluentSchemaRegistryIsCalledAfterwards()
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka()
                .AddMockedConfluentSchemaRegistry()
                .AddConfluentSchemaRegistry()));

        serviceProvider.GetRequiredService<IConfluentSchemaRegistryClientFactory>().ShouldBeOfType<MockedConfluentSchemaRegistryClientFactory>();
    }
}
