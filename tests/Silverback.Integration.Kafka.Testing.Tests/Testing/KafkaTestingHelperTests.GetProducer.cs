// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Linq;
using System.Threading.Tasks;
using Confluent.Kafka;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Configuration.Kafka;
using Silverback.Messaging.Producing.EndpointResolvers;
using Silverback.Messaging.Publishing;
using Silverback.Testing;
using Silverback.Tests.Types.Domain;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Testing.Testing;

public partial class KafkaTestingHelperTests
{
    [Fact]
    public async Task GetProducer_ShouldReturnConnectedProducer()
    {
        await using StartedServiceProvider serviceProvider = await CreateServiceProviderAsync();
        IKafkaTestingHelper helper = serviceProvider.GetRequiredService<IKafkaTestingHelper>();

        IProducer producer = helper.GetProducer(producer => producer
            .WithBootstrapServers(BootstrapServers)
            .Produce<TestEventOne>(endpoint => endpoint.ProduceTo("topic1")));

        producer.ShouldBeOfType<KafkaProducer>().Client.Status.ShouldBe(ClientStatus.Initialized);
        await producer.ProduceAsync(new TestEventOne()).AsTask().WaitAsync(TestTimeout);
        helper.GetTopic("topic1", BootstrapServers).MessagesCount.ShouldBe(1);
    }

    [Fact]
    public async Task GetProducer_ShouldNotRoutePublishedMessagesToProducer()
    {
        await using StartedServiceProvider serviceProvider = await CreateServiceProviderAsync();
        IKafkaTestingHelper helper = serviceProvider.GetRequiredService<IKafkaTestingHelper>();
        helper.GetProducer(producer => producer
            .WithBootstrapServers(BootstrapServers)
            .Produce<TestEventOne>(endpoint => endpoint.ProduceTo("topic1")));

        using (IServiceScope scope = serviceProvider.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<IPublisher>().PublishAsync(new TestEventOne()).WaitAsync(TestTimeout);
        }

        helper.GetTopic("topic1", BootstrapServers).MessagesCount.ShouldBe(0);
    }

    [Fact]
    public async Task GetProducer_ShouldReturnTransactionalProducer_WhenTransactionsAreEnabled()
    {
        await using StartedServiceProvider serviceProvider = await CreateServiceProviderAsync();

        IProducer producer = serviceProvider.GetRequiredService<IKafkaTestingHelper>().GetProducer(producer => producer
            .WithBootstrapServers(BootstrapServers)
            .EnableTransactions("transaction1")
            .Produce<TestEventOne>(endpoint => endpoint.ProduceTo("topic1")));

        KafkaTransactionalProducer transactionalProducer = producer.ShouldBeOfType<KafkaTransactionalProducer>();
        transactionalProducer.Configuration.TransactionalId.ShouldBe("transaction1");
        GetTargetTopicPartition(transactionalProducer).ShouldBe(new TopicPartition("topic1", Partition.Any));
    }

    [Fact]
    public void GetProducer_ShouldThrow_WhenKafkaIsNotRegistered()
    {
        using ServiceProvider serviceProvider = new ServiceCollection().BuildServiceProvider();
        KafkaTestingHelper helper = CreateHelper(serviceProvider);

        Action act = () => helper.GetProducer(producer => producer
            .WithBootstrapServers(BootstrapServers)
            .Produce<TestEventOne>(endpoint => endpoint.ProduceTo("topic1")));

        act.ShouldThrow<InvalidOperationException>().Message.ShouldBe("The KafkaProducersInitializer is not initialized.");
    }

    [Theory]
    [InlineData("consumer")]
    [InlineData("topic1,topic2")]
    public async Task GetProducerForEndpoint_ShouldProduceToFirstTopicOfConsumerEndpoint_WhenResolvedByEndpointName(string endpointName)
    {
        await using StartedServiceProvider serviceProvider = await CreateServiceProviderAsync(clients => clients
            .AddConsumer(consumer => consumer
                .WithBootstrapServers(OtherBootstrapServers)
                .WithGroupId("group1")
                .Consume("consumer", endpoint => endpoint.ConsumeFrom("topic1", "topic2"))));

        IProducer producer = serviceProvider.GetRequiredService<IKafkaTestingHelper>().GetProducerForEndpoint(endpointName);

        producer.ShouldBeOfType<KafkaProducer>().Configuration.BootstrapServers.ShouldBe(OtherBootstrapServers);
        GetTargetTopicPartition(producer).ShouldBe(new TopicPartition("topic1", Partition.Any));
    }

    [Fact]
    public async Task GetProducerForEndpoint_ShouldProduceToStaticPartition_WhenResolvedByEndpointName()
    {
        await using StartedServiceProvider serviceProvider = await CreateServiceProviderAsync(clients => clients
            .AddConsumer(consumer => consumer
                .WithGroupId("group1")
                .Consume("consumer", endpoint => endpoint.ConsumeFrom(new TopicPartition("topic1", 2), new TopicPartition("topic2", 3)))));

        IProducer producer = serviceProvider.GetRequiredService<IKafkaTestingHelper>().GetProducerForEndpoint("consumer");

        GetTargetTopicPartition(producer).ShouldBe(new TopicPartition("topic1", 2));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetProducerForEndpoint_ShouldGivePrecedenceToFriendlyName_WhenOtherConsumerEndpointHasSameRawName(bool namedConsumerFirst)
    {
        await using StartedServiceProvider serviceProvider = await CreateServiceProviderAsync(clients =>
        {
            if (namedConsumerFirst)
                AddNamedConsumer(clients);

            clients.AddConsumer(consumer => consumer
                .WithGroupId("group1")
                .Consume(endpoint => endpoint.ConsumeFrom("topic1")));

            if (!namedConsumerFirst)
                AddNamedConsumer(clients);
        });

        IProducer producer = serviceProvider.GetRequiredService<IKafkaTestingHelper>().GetProducerForEndpoint("topic1");

        GetTargetTopicPartition(producer).ShouldBe(new TopicPartition("topic2", Partition.Any));

        static void AddNamedConsumer(KafkaClientsConfigurationBuilder clients) =>
            clients.AddConsumer(consumer => consumer
                .WithGroupId("group2")
                .Consume("topic1", endpoint => endpoint.ConsumeFrom("topic2")));
    }

    [Theory]
    [InlineData("^topic-.*", GroupProtocol.Classic)]
    [InlineData("^topic-.*", GroupProtocol.Consumer)]
    [InlineData("^topic", GroupProtocol.Classic)]
    public async Task GetProducerForEndpoint_ShouldProduceToFriendlyName_WhenNamedEndpointSubscribesMatchingPattern(
        string pattern,
        GroupProtocol groupProtocol)
    {
        await using StartedServiceProvider serviceProvider = await CreateServiceProviderAsync(clients => clients
            .AddConsumer(consumer => consumer
                .WithGroupId("group1")
                .WithGroupProtocol(groupProtocol)
                .Consume("topic-1", endpoint => endpoint.ConsumeFrom(pattern))));

        IProducer producer = serviceProvider.GetRequiredService<IKafkaTestingHelper>().GetProducerForEndpoint("topic-1");

        GetTargetTopicPartition(producer).ShouldBe(new TopicPartition("topic-1", Partition.Any));
    }

    [Theory]
    [InlineData("consumer", "consumer", "^topic-.*", GroupProtocol.Classic)]
    [InlineData("topic-1", "topic-1", "^topic", GroupProtocol.Consumer)]
    [InlineData("^topic-.*", null, "^topic-.*", GroupProtocol.Classic)]
    [InlineData("^named.*", "^named.*", "^.*", GroupProtocol.Classic)]
    public async Task GetProducerForEndpoint_ShouldThrow_WhenNamedEndpointSubscribesOnlyNonMatchingPatterns(
        string endpointName,
        string? friendlyName,
        string pattern,
        GroupProtocol groupProtocol)
    {
        await using StartedServiceProvider serviceProvider = await CreateServiceProviderAsync(clients => clients
            .AddConsumer(consumer => consumer
                .WithGroupId("group1")
                .WithGroupProtocol(groupProtocol)
                .Consume(friendlyName, endpoint => endpoint.ConsumeFrom(pattern))));
        string displayName = serviceProvider.GetRequiredService<IConsumerCollection>().Single().EndpointsConfiguration.Single().DisplayName;
        IKafkaTestingHelper helper = serviceProvider.GetRequiredService<IKafkaTestingHelper>();

        Action act = () => helper.GetProducerForEndpoint(endpointName);

        act.ShouldThrow<InvalidOperationException>().Message.ShouldBe(
            $"Cannot produce to the endpoint '{displayName}', since it only subscribes topic patterns. " +
            "Get a producer for one of the matching topics instead, specifying its name.");
    }

    [Theory]
    [InlineData("topic1", 2)]
    [InlineData("topic2", 3)]
    public async Task GetProducerForEndpoint_ShouldProduceToTopicPartition_WhenTopicIsSubscribedTogetherWithOtherTopics(string topic, int partition)
    {
        await using StartedServiceProvider serviceProvider = await CreateServiceProviderAsync(clients => clients
            .AddConsumer(consumer => consumer
                .WithGroupId("group1")
                .Consume(endpoint => endpoint.ConsumeFrom(new TopicPartition("topic1", 2), new TopicPartition("topic2", 3))))
            .AddConsumer(consumer => consumer
                .WithGroupId("group2")
                .Consume(endpoint => endpoint.ConsumeFrom("topic3", "topic4"))));

        IProducer producer = serviceProvider.GetRequiredService<IKafkaTestingHelper>().GetProducerForEndpoint(topic);

        GetTargetTopicPartition(producer).ShouldBe(new TopicPartition(topic, partition));
    }

    [Fact]
    public async Task GetProducerForEndpoint_ShouldProduceToAnyPartition_WhenTopicIsSubscribedTogetherWithOtherTopics()
    {
        await using StartedServiceProvider serviceProvider = await CreateServiceProviderAsync(clients => clients
            .AddConsumer(consumer => consumer
                .WithGroupId("group1")
                .Consume(endpoint => endpoint.ConsumeFrom("topic1", "topic2"))));

        IProducer producer = serviceProvider.GetRequiredService<IKafkaTestingHelper>().GetProducerForEndpoint("topic2");

        GetTargetTopicPartition(producer).ShouldBe(new TopicPartition("topic2", Partition.Any));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetProducerForEndpoint_ShouldGivePrecedenceToSubscribedTopicName_WhenTopicAlsoMatchesPattern(bool patternConsumerFirst)
    {
        await using StartedServiceProvider serviceProvider = await CreateServiceProviderAsync(clients =>
        {
            if (patternConsumerFirst)
                AddPatternConsumer(clients);

            clients.AddConsumer(consumer => consumer
                .WithBootstrapServers(OtherBootstrapServers)
                .WithGroupId("group1")
                .Consume("names", endpoint => endpoint.ConsumeFrom(new TopicPartition("topic-1", 1), new TopicPartition("other", 0))));

            if (!patternConsumerFirst)
                AddPatternConsumer(clients);
        });

        IProducer producer = serviceProvider.GetRequiredService<IKafkaTestingHelper>().GetProducerForEndpoint("topic-1");

        producer.ShouldBeOfType<KafkaProducer>().Configuration.BootstrapServers.ShouldBe(OtherBootstrapServers);
        GetTargetTopicPartition(producer).ShouldBe(new TopicPartition("topic-1", 1));

        static void AddPatternConsumer(KafkaClientsConfigurationBuilder clients) =>
            clients.AddConsumer(consumer => consumer
                .WithGroupId("group2")
                .Consume("patterns", endpoint => endpoint.ConsumeFrom("^topic-.*")));
    }

    [Theory]
    [InlineData("^topic-.*", GroupProtocol.Classic)]
    [InlineData("^topic-.*", GroupProtocol.Consumer)]
    [InlineData("^topic", GroupProtocol.Classic)]
    public async Task GetProducerForEndpoint_ShouldProduceToTopic_WhenTopicMatchesSubscribedPattern(string pattern, GroupProtocol groupProtocol)
    {
        await using StartedServiceProvider serviceProvider = await CreateServiceProviderAsync(clients => clients
            .AddConsumer(consumer => consumer
                .WithBootstrapServers(OtherBootstrapServers)
                .WithGroupId("group1")
                .WithGroupProtocol(groupProtocol)
                .Consume("patterns", endpoint => endpoint.ConsumeFrom("other", pattern))));

        IProducer producer = serviceProvider.GetRequiredService<IKafkaTestingHelper>().GetProducerForEndpoint("topic-1");

        producer.ShouldBeOfType<KafkaProducer>().Configuration.BootstrapServers.ShouldBe(OtherBootstrapServers);
        GetTargetTopicPartition(producer).ShouldBe(new TopicPartition("topic-1", Partition.Any));
    }

    [Fact]
    public async Task GetProducerForEndpoint_ShouldThrow_WhenTopicDoesNotFullyMatchPatternOfConsumerProtocol()
    {
        await using StartedServiceProvider serviceProvider = await CreateServiceProviderAsync(clients => clients
            .AddConsumer(consumer => consumer
                .WithGroupId("group1")
                .WithGroupProtocol(GroupProtocol.Consumer)
                .Consume("patterns", endpoint => endpoint.ConsumeFrom("^topic"))));
        IKafkaTestingHelper helper = serviceProvider.GetRequiredService<IKafkaTestingHelper>();

        Action act = () => helper.GetProducerForEndpoint("topic-1");

        act.ShouldThrow<InvalidOperationException>().Message.ShouldBe("No producer and no consumer found for endpoint 'topic-1'.");
    }

    [Theory]
    [InlineData("^topic-1.*", "^topic-.*")]
    [InlineData("^topic-.*", "^topic-.*")]
    [InlineData("^topic-1.*", "^.*")]
    public async Task GetProducerForEndpoint_ShouldThrow_WhenEndpointNameIsPatternNotMatchingAnyEndpointName(
        string endpointName,
        string subscribedPattern)
    {
        await using StartedServiceProvider serviceProvider = await CreateServiceProviderAsync(clients => clients
            .AddConsumer(consumer => consumer
                .WithGroupId("group1")
                .Consume("patterns", endpoint => endpoint.ConsumeFrom("topic-1", subscribedPattern))));
        IKafkaTestingHelper helper = serviceProvider.GetRequiredService<IKafkaTestingHelper>();

        Action act = () => helper.GetProducerForEndpoint(endpointName);

        act.ShouldThrow<InvalidOperationException>().Message.ShouldBe(
            $"Cannot produce to '{endpointName}', since it is a topic pattern. " +
            "Get a producer for one of the matching topics instead, specifying its name.");
    }

    [Fact]
    public async Task GetProducerForEndpoint_ShouldThrow_WhenNoConsumerSubscribesTopic()
    {
        await using StartedServiceProvider serviceProvider = await CreateServiceProviderAsync(clients => clients
            .AddConsumer(consumer => consumer
                .WithGroupId("group1")
                .Consume(endpoint => endpoint.ConsumeFrom("topic1", "^topic-.*"))));
        IKafkaTestingHelper helper = serviceProvider.GetRequiredService<IKafkaTestingHelper>();

        Action act = () => helper.GetProducerForEndpoint("topic2");

        act.ShouldThrow<InvalidOperationException>().Message.ShouldBe("No producer and no consumer found for endpoint 'topic2'.");
    }

    private static TopicPartition GetTargetTopicPartition(IProducer producer) =>
        producer.EndpointConfiguration
            .ShouldBeOfType<KafkaProducerEndpointConfiguration>()
            .EndpointResolver.ShouldBeOfType<KafkaStaticProducerEndpointResolver>()
            .TopicPartition;
}
