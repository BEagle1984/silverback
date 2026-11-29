// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker.Kafka;
using Silverback.Messaging.Broker.Kafka.Mocks;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Configuration.Kafka;
using Silverback.Messaging.Serialization;
using Silverback.Testing;
using Silverback.Tests.Logging;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Testing.Configuration;

public class SilverbackBuilderKafkaTestingExtensionsTests
{
    [Fact]
    public void UseMockedKafka_ShouldReplaceConfluentClients()
    {
        IServiceCollection? serviceCollection = null;

        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services => serviceCollection = services
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddKafka())
            .UseMockedKafka()
            .Services);

        serviceCollection.ShouldNotBeNull();
        serviceCollection.Count(descriptor => descriptor.ServiceType == typeof(IConfluentProducerBuilder)).ShouldBe(1);
        serviceCollection.Count(descriptor => descriptor.ServiceType == typeof(IConfluentConsumerBuilder)).ShouldBe(1);
        serviceCollection.Count(descriptor => descriptor.ServiceType == typeof(IConfluentAdminClientFactory)).ShouldBe(1);
        serviceProvider.GetRequiredService<IConfluentProducerBuilder>().ShouldBeOfType<MockedConfluentProducerBuilder>();
        serviceProvider.GetRequiredService<IConfluentConsumerBuilder>().ShouldBeOfType<MockedConfluentConsumerBuilder>();
        serviceProvider.GetRequiredService<IConfluentAdminClientFactory>().ShouldBeOfType<MockedConfluentAdminClientFactory>();
    }

    [Fact]
    public void UseMockedKafka_ShouldRegisterInMemoryBrokerAndTestingHelper()
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddKafka())
            .UseMockedKafka());

        serviceProvider.GetRequiredService<IInMemoryTopicCollection>().ShouldBeOfType<InMemoryTopicCollection>();
        serviceProvider.GetRequiredService<IMockedConsumerGroupsCollection>().ShouldBeOfType<MockedConsumerGroupsCollection>();
        serviceProvider.GetRequiredService<IInMemoryTransactionManager>().ShouldBeOfType<InMemoryTransactionManager>();
        serviceProvider.GetRequiredService<IKafkaTestingHelper>().ShouldBeOfType<KafkaTestingHelper>();
    }

    [Fact]
    public void UseMockedKafka_ShouldRegisterDefaultOptions_WhenNoOptionsActionSpecified()
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddKafka())
            .UseMockedKafka());

        IMockedKafkaOptions options = serviceProvider.GetRequiredService<IMockedKafkaOptions>();
        options.DefaultPartitionsCount.ShouldBe(5);
        options.TopicPartitionsCount.ShouldBeEmpty();
        options.OverriddenAutoCommitIntervalMs.ShouldBe(50);
        options.PartitionsAssignmentDelay.ShouldBe(TimeSpan.FromMilliseconds(10));
    }

    [Fact]
    public void UseMockedKafka_ShouldApplyOptions()
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddKafka())
            .UseMockedKafka(mockedKafkaOptions => mockedKafkaOptions
                .WithDefaultPartitionsCount(3)
                .WithPartitionsCount("topic2", 7)
                .OverrideAutoCommitIntervalMs(null)
                .DelayPartitionsAssignment(TimeSpan.FromSeconds(1))));

        IMockedKafkaOptions options = serviceProvider.GetRequiredService<IMockedKafkaOptions>();
        options.DefaultPartitionsCount.ShouldBe(3);
        options.TopicPartitionsCount["topic2"].ShouldBe(7);
        options.OverriddenAutoCommitIntervalMs.ShouldBeNull();
        options.PartitionsAssignmentDelay.ShouldBe(TimeSpan.FromSeconds(1));
        IInMemoryTopicCollection topics = serviceProvider.GetRequiredService<IInMemoryTopicCollection>();
        topics.Get("topic1", "PLAINTEXT://tests").Partitions.Count.ShouldBe(3);
        topics.Get("topic2", "PLAINTEXT://tests").Partitions.Count.ShouldBe(7);
    }

    [Fact]
    public void UseMockedKafka_ShouldApplyOptionsOfEachCall_WhenCalledMoreThanOnce()
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedKafka(mockedKafkaOptions => mockedKafkaOptions.WithDefaultPartitionsCount(3)))
            .UseMockedKafka(mockedKafkaOptions => mockedKafkaOptions.DelayPartitionsAssignment(TimeSpan.FromSeconds(1))));

        serviceProvider.GetServices<IMockedKafkaOptions>().ShouldHaveSingleItem();
        IMockedKafkaOptions options = serviceProvider.GetRequiredService<IMockedKafkaOptions>();
        options.DefaultPartitionsCount.ShouldBe(3);
        options.PartitionsAssignmentDelay.ShouldBe(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public void UseMockedConfluentSchemaRegistry_ShouldReplaceSchemaRegistryClientFactory()
    {
        IServiceCollection? serviceCollection = null;

        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services => serviceCollection = services
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddKafka().AddConfluentSchemaRegistry())
            .UseMockedConfluentSchemaRegistry()
            .Services);

        serviceCollection.ShouldNotBeNull();
        serviceCollection.Count(descriptor => descriptor.ServiceType == typeof(IConfluentSchemaRegistryClientFactory)).ShouldBe(1);
        IConfluentSchemaRegistryClientFactory clientFactory = serviceProvider.GetRequiredService<IConfluentSchemaRegistryClientFactory>();
        clientFactory.ShouldBeOfType<MockedConfluentSchemaRegistryClientFactory>();
        clientFactory.GetClient(builder => builder.WithUrl("http://tests")).ShouldBeOfType<MockedConfluentSchemaRegistryClient>();
    }
}
