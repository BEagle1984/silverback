// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.BrokerMessageIdentifiersTracking;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Configuration.Kafka;
using Silverback.Messaging.Diagnostics;
using Silverback.Messaging.Sequences.Chunking;
using Silverback.Tests.Logging;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Messaging.Configuration;

public class BrokerOptionsBuilderAddKafkaExtensionsTests
{
    [Fact]
    public void AddKafka_ShouldThrow_WhenChunkEnricherFactoryNotRegistered()
    {
        ServiceCollection services = [];
        BrokerOptionsBuilder builder = new(new SilverbackBuilder(services));

        Action act = () => builder.AddKafka();

        act.ShouldThrow<InvalidOperationException>().Message.ShouldBe(
            "ChunkEnricherFactory not found, WithConnectionToMessageBroker has not been called.");
    }

    [Fact]
    public void AddKafka_ShouldThrow_WhenActivityEnricherFactoryNotRegistered()
    {
        ServiceCollection services = [];
        services.AddSingleton(new ChunkEnricherFactory());
        BrokerOptionsBuilder builder = new(new SilverbackBuilder(services));

        Action act = () => builder.AddKafka();

        act.ShouldThrow<InvalidOperationException>().Message.ShouldBe(
            "ActivityEnricherFactory not found, WithConnectionToMessageBroker has not been called.");
    }

    [Fact]
    public void AddKafka_ShouldThrow_WhenIdentifiersTrackerFactoryNotRegistered()
    {
        ServiceCollection services = [];
        services.AddSingleton(new ChunkEnricherFactory());
        services.AddSingleton(new ActivityEnricherFactory());
        BrokerOptionsBuilder builder = new(new SilverbackBuilder(services));

        Action act = () => builder.AddKafka();

        act.ShouldThrow<InvalidOperationException>().Message.ShouldBe(
            "BrokerMessageIdentifiersTrackerFactory not found, WithConnectionToMessageBroker has not been called.");
    }

    [Fact]
    public void AddKafka_ShouldKeepFactoriesRegisteredBefore()
    {
        IChunkEnricher chunkEnricher = Substitute.For<IChunkEnricher>();
        IBrokerActivityEnricher producerActivityEnricher = Substitute.For<IBrokerActivityEnricher>();
        IBrokerActivityEnricher consumerActivityEnricher = Substitute.For<IBrokerActivityEnricher>();
        IBrokerMessageIdentifiersTracker producerTracker = Substitute.For<IBrokerMessageIdentifiersTracker>();
        IBrokerMessageIdentifiersTracker consumerTracker = Substitute.For<IBrokerMessageIdentifiersTracker>();
        ChunkEnricherFactory chunkEnricherFactory = new();
        chunkEnricherFactory.AddFactory<KafkaProducerEndpointConfiguration>(_ => chunkEnricher);
        ActivityEnricherFactory activityEnricherFactory = new();
        activityEnricherFactory.AddFactory<KafkaProducerEndpointConfiguration>(_ => producerActivityEnricher);
        activityEnricherFactory.AddFactory<KafkaConsumerEndpointConfiguration>(_ => consumerActivityEnricher);
        BrokerMessageIdentifiersTrackerFactory trackerFactory = new();
        trackerFactory.AddFactory<KafkaProducerEndpointConfiguration>(_ => producerTracker);
        trackerFactory.AddFactory<KafkaConsumerEndpointConfiguration>(_ => consumerTracker);
        ServiceCollection services = [];
        services.AddSingleton(chunkEnricherFactory);
        services.AddSingleton(activityEnricherFactory);
        services.AddSingleton(trackerFactory);
        BrokerOptionsBuilder builder = new(new SilverbackBuilder(services));

        builder.AddKafka();

        IServiceProvider serviceProvider = Substitute.For<IServiceProvider>();
        KafkaProducerEndpointConfiguration producerEndpointConfiguration = new();
        KafkaConsumerEndpointConfiguration consumerEndpointConfiguration = new();
        chunkEnricherFactory.GetEnricher(producerEndpointConfiguration, serviceProvider).ShouldBeSameAs(chunkEnricher);
        activityEnricherFactory.GetEnricher(producerEndpointConfiguration, serviceProvider).ShouldBeSameAs(producerActivityEnricher);
        activityEnricherFactory.GetEnricher(consumerEndpointConfiguration, serviceProvider).ShouldBeSameAs(consumerActivityEnricher);
        trackerFactory.GetTracker(producerEndpointConfiguration, serviceProvider).ShouldBeSameAs(producerTracker);
        trackerFactory.GetTracker(consumerEndpointConfiguration, serviceProvider).ShouldBeSameAs(consumerTracker);
    }

    [Fact]
    public void AddKafka_ShouldRegisterLocalTimeoutMonitorOnce_WhenCalledMultipleTimes()
    {
        List<object> invokedHandlers = [];
        IServiceProvider serviceProvider = ServiceProviderHelper.GetServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddKafka(kafka => kafka.OnConsumerLog(_ => { })).AddKafka().AddKafka(_ => { })));

        serviceProvider.GetRequiredService<BrokerClientCallbacksInvokerFactory>()
            .Create<IKafkaClientCallback>()
            .Invoke<IKafkaConsumerLogCallback>(invokedHandlers.Add);

        invokedHandlers.Count.ShouldBe(2);
        invokedHandlers[0].ShouldBeOfType<KafkaConsumerLocalTimeoutMonitor>();
    }
}
