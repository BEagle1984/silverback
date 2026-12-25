// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Confluent.Kafka;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.Core;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Kafka.Mocks;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Configuration.Kafka;
using Silverback.Testing;
using Silverback.Tests.Logging;
using Silverback.Tests.Types;
using Silverback.Tests.Types.Domain;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Testing.Testing;

public partial class KafkaTestingHelperTests
{
    private const string BootstrapServers = "PLAINTEXT://tests";

    private const string OtherBootstrapServers = "PLAINTEXT://other";

    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task ConsumerGroups_ShouldReturnConsumerGroups()
    {
        await using StartedServiceProvider serviceProvider = await CreateServiceProviderAsync();
        IMockedConsumerGroupsCollection groups = serviceProvider.GetRequiredService<IMockedConsumerGroupsCollection>();
        IMockedConsumerGroup group1 = groups.Get("group1", BootstrapServers);
        IMockedConsumerGroup group2 = groups.Get("group2", BootstrapServers);

        IReadOnlyCollection<IMockedConsumerGroup> consumerGroups = serviceProvider.GetRequiredService<IKafkaTestingHelper>().ConsumerGroups;

        consumerGroups.ShouldBe([group1, group2], ignoreOrder: true);
    }

    [Fact]
    public void ConsumerGroups_ShouldReturnEmptyCollection_WhenMockedKafkaIsNotRegistered()
    {
        using ServiceProvider serviceProvider = new ServiceCollection().BuildServiceProvider();
        KafkaTestingHelper helper = CreateHelper(serviceProvider);

        helper.ConsumerGroups.ShouldBeEmpty();
    }

    [Fact]
    public async Task GetConsumerGroup_ShouldReturnGroupWithSpecifiedId()
    {
        await using StartedServiceProvider serviceProvider = await CreateServiceProviderAsync();
        IMockedConsumerGroupsCollection groups = serviceProvider.GetRequiredService<IMockedConsumerGroupsCollection>();
        groups.Get("group1", BootstrapServers);
        IMockedConsumerGroup group2 = groups.Get("group2", BootstrapServers);

        IMockedConsumerGroup group = serviceProvider.GetRequiredService<IKafkaTestingHelper>().GetConsumerGroup("group2");

        group.ShouldBeSameAs(group2);
    }

    [Fact]
    public async Task GetConsumerGroup_ShouldReturnGroupWithSpecifiedIdAndBootstrapServers()
    {
        await using StartedServiceProvider serviceProvider = await CreateServiceProviderAsync();
        IMockedConsumerGroupsCollection groups = serviceProvider.GetRequiredService<IMockedConsumerGroupsCollection>();
        groups.Get("group1", BootstrapServers);
        IMockedConsumerGroup otherGroup1 = groups.Get("group1", OtherBootstrapServers);

        IMockedConsumerGroup group = serviceProvider.GetRequiredService<IKafkaTestingHelper>().GetConsumerGroup("group1", OtherBootstrapServers);

        group.ShouldBeSameAs(otherGroup1);
    }

    [Fact]
    public async Task GetConsumerGroup_ShouldThrow_WhenGroupExistsOnMultipleBootstrapServersAndBootstrapServersAreNotSpecified()
    {
        await using StartedServiceProvider serviceProvider = await CreateServiceProviderAsync();
        IMockedConsumerGroupsCollection groups = serviceProvider.GetRequiredService<IMockedConsumerGroupsCollection>();
        groups.Get("group1", BootstrapServers);
        groups.Get("group1", OtherBootstrapServers);
        IKafkaTestingHelper helper = serviceProvider.GetRequiredService<IKafkaTestingHelper>();

        Action act = () => helper.GetConsumerGroup("group1");

        act.ShouldThrow<InvalidOperationException>().Message.ShouldBe(
            "More than one consumer group 'group1' found. Try specifying the bootstrap servers.");
    }

    [Theory]
    [InlineData("group2", null)]
    [InlineData("group2", BootstrapServers)]
    [InlineData("group1", OtherBootstrapServers)]
    public async Task GetConsumerGroup_ShouldThrow_WhenGroupNotFound(string groupId, string? bootstrapServers)
    {
        await using StartedServiceProvider serviceProvider = await CreateServiceProviderAsync();
        serviceProvider.GetRequiredService<IMockedConsumerGroupsCollection>().Get("group1", BootstrapServers);
        IKafkaTestingHelper helper = serviceProvider.GetRequiredService<IKafkaTestingHelper>();

        Action act = bootstrapServers == null
            ? () => helper.GetConsumerGroup(groupId)
            : () => helper.GetConsumerGroup(groupId, bootstrapServers);

        act.ShouldThrow<InvalidOperationException>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GetConsumerGroup_ShouldThrow_WhenMockedKafkaIsNotRegistered(bool specifyBootstrapServers)
    {
        using ServiceProvider serviceProvider = new ServiceCollection().BuildServiceProvider();
        KafkaTestingHelper helper = CreateHelper(serviceProvider);

        Action act = specifyBootstrapServers
            ? () => helper.GetConsumerGroup("group1", BootstrapServers)
            : () => helper.GetConsumerGroup("group1");

        act.ShouldThrow<InvalidOperationException>().Message.ShouldBe("The IMockedConsumerGroupsCollection is not initialized.");
    }

    [Theory]
    [InlineData(null)]
    [InlineData(BootstrapServers)]
    public async Task GetTopic_ShouldReturnExistingTopic(string? bootstrapServers)
    {
        await using StartedServiceProvider serviceProvider = await CreateServiceProviderAsync();
        IInMemoryTopicCollection topics = serviceProvider.GetRequiredService<IInMemoryTopicCollection>();
        topics.Get("topic2", BootstrapServers);
        IInMemoryTopic existingTopic = topics.Get("topic1", BootstrapServers);

        IInMemoryTopic topic = serviceProvider.GetRequiredService<IKafkaTestingHelper>().GetTopic("topic1", bootstrapServers);

        topic.ShouldBeSameAs(existingTopic);
        topics.Count.ShouldBe(2);
    }

    [Fact]
    public async Task GetTopic_ShouldReturnTopicOfSpecifiedBootstrapServers_IgnoringCase()
    {
        await using StartedServiceProvider serviceProvider = await CreateServiceProviderAsync();
        IInMemoryTopicCollection topics = serviceProvider.GetRequiredService<IInMemoryTopicCollection>();
        topics.Get("topic1", BootstrapServers);
        IInMemoryTopic otherTopic = topics.Get("topic1", OtherBootstrapServers);

        IInMemoryTopic topic = serviceProvider.GetRequiredService<IKafkaTestingHelper>()
            .GetTopic("topic1", OtherBootstrapServers.ToUpperInvariant());

        topic.ShouldBeSameAs(otherTopic);
    }

    [Fact]
    public async Task GetTopic_ShouldThrow_WhenTopicExistsOnMultipleBootstrapServersAndBootstrapServersAreNotSpecified()
    {
        await using StartedServiceProvider serviceProvider = await CreateServiceProviderAsync();
        IInMemoryTopicCollection topics = serviceProvider.GetRequiredService<IInMemoryTopicCollection>();
        topics.Get("topic1", BootstrapServers);
        topics.Get("topic1", OtherBootstrapServers);
        IKafkaTestingHelper helper = serviceProvider.GetRequiredService<IKafkaTestingHelper>();

        Action act = () => helper.GetTopic("topic1");

        act.ShouldThrow<InvalidOperationException>().Message.ShouldBe("More than one topic 'topic1' found. Try specifying the bootstrap servers.");
    }

    [Fact]
    public async Task GetTopic_ShouldCreateTopicOnBootstrapServersOfExistingTopics_WhenTopicNotFoundAndBootstrapServersAreNotSpecified()
    {
        await using StartedServiceProvider serviceProvider = await CreateServiceProviderAsync();
        IInMemoryTopicCollection topics = serviceProvider.GetRequiredService<IInMemoryTopicCollection>();
        topics.Get("topic1", BootstrapServers);
        topics.Get("topic2", BootstrapServers);

        IInMemoryTopic topic = serviceProvider.GetRequiredService<IKafkaTestingHelper>().GetTopic("topic3");

        topic.Name.ShouldBe("topic3");
        topic.BootstrapServers.ShouldBe(BootstrapServers);
        topics.ShouldContain(topic);
    }

    [Fact]
    public async Task GetTopic_ShouldCreateTopic_WhenTopicNotFoundAndBootstrapServersAreSpecified()
    {
        await using StartedServiceProvider serviceProvider = await CreateServiceProviderAsync();
        IInMemoryTopicCollection topics = serviceProvider.GetRequiredService<IInMemoryTopicCollection>();
        topics.Get("topic1", BootstrapServers);

        IInMemoryTopic topic = serviceProvider.GetRequiredService<IKafkaTestingHelper>().GetTopic("topic1", OtherBootstrapServers);

        topic.Name.ShouldBe("topic1");
        topic.BootstrapServers.ShouldBe(OtherBootstrapServers);
        topics.ShouldContain(topic);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetTopic_ShouldThrow_WhenTopicNotFoundAndBootstrapServersCannotBeInferred(bool multipleBootstrapServers)
    {
        await using StartedServiceProvider serviceProvider = await CreateServiceProviderAsync();
        IInMemoryTopicCollection topics = serviceProvider.GetRequiredService<IInMemoryTopicCollection>();

        if (multipleBootstrapServers)
        {
            topics.Get("topic1", BootstrapServers);
            topics.Get("topic2", OtherBootstrapServers);
        }

        IKafkaTestingHelper helper = serviceProvider.GetRequiredService<IKafkaTestingHelper>();

        Action act = () => helper.GetTopic("topic3");

        act.ShouldThrow<InvalidOperationException>().Message.ShouldBe(
            "Topic 'topic3' not found and cannot be created on-the-fly. Try specifying the bootstrap servers.");
        topics.ShouldNotContain(topic => topic.Name == "topic3");
    }

    [Fact]
    public void GetTopic_ShouldThrow_WhenMockedKafkaIsNotRegistered()
    {
        using ServiceProvider serviceProvider = new ServiceCollection().BuildServiceProvider();
        KafkaTestingHelper helper = CreateHelper(serviceProvider);

        Action act = () => helper.GetTopic("topic1");

        act.ShouldThrow<InvalidOperationException>().Message.ShouldBe("The IInMemoryTopicCollection is not initialized.");
    }

    [Fact]
    public async Task WaitUntilAllMessagesAreConsumedAsync_ShouldWaitAllTopics_WhenNoEndpointIsSpecified()
    {
        IMockedConsumerGroup group = Substitute.For<IMockedConsumerGroup>();
        await using StartedServiceProvider serviceProvider = await CreateServiceProviderAsync(
            clients => clients.AddConsumer(consumer => consumer
                .WithGroupId("group1")
                .Consume(endpoint => endpoint.ConsumeFrom("topic1"))),
            services => services.AddSingleton(CreateConsumerGroupsSubstitute(group)));

        await serviceProvider.GetRequiredService<IKafkaTestingHelper>().WaitUntilAllMessagesAreConsumedAsync(TestTimeout);

        GetWaitedTopicNames(group, nameof(IMockedConsumerGroup.WaitUntilAllMessagesAreConsumedAsync)).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("producer")]
    [InlineData("topic1[2]")]
    public async Task WaitUntilAllMessagesAreConsumedAsync_ShouldWaitTopicOfProducerEndpoint(string endpointName)
    {
        IMockedConsumerGroup group = Substitute.For<IMockedConsumerGroup>();
        await using StartedServiceProvider serviceProvider = await CreateServiceProviderAsync(
            clients => clients.AddProducer(producer => producer
                .Produce<TestEventOne>("producer", endpoint => endpoint.ProduceTo("topic1", 2))),
            services => services.AddSingleton(CreateConsumerGroupsSubstitute(group)));

        await serviceProvider.GetRequiredService<IKafkaTestingHelper>().WaitUntilAllMessagesAreConsumedAsync(TestTimeout, endpointName);

        GetWaitedTopicNames(group, nameof(IMockedConsumerGroup.WaitUntilAllMessagesAreConsumedAsync)).ShouldBe(["topic1"]);
    }

    [Fact]
    public async Task WaitUntilAllMessagesAreConsumedAsync_ShouldWaitRawNameOfProducerEndpoint_WhenPartitionIsDynamic()
    {
        IMockedConsumerGroup group = Substitute.For<IMockedConsumerGroup>();
        await using StartedServiceProvider serviceProvider = await CreateServiceProviderAsync(
            clients => clients.AddProducer(producer => producer
                .Produce<TestEventOne>("producer", endpoint => endpoint.ProduceTo("topic1", (TestEventOne? _) => 1))),
            services => services.AddSingleton(CreateConsumerGroupsSubstitute(group)));

        await serviceProvider.GetRequiredService<IKafkaTestingHelper>().WaitUntilAllMessagesAreConsumedAsync(TestTimeout, "producer");

        GetWaitedTopicNames(group, nameof(IMockedConsumerGroup.WaitUntilAllMessagesAreConsumedAsync)).ShouldBe(["topic1"]);
    }

    [Theory]
    [InlineData("dynamic")]
    [InlineData("topic-{0}")]
    public async Task WaitUntilAllMessagesAreConsumedAsync_ShouldWaitAllTopics_WhenProducerEndpointTopicIsDynamic(string endpointName)
    {
        IMockedConsumerGroup group = Substitute.For<IMockedConsumerGroup>();
        await using StartedServiceProvider serviceProvider = await CreateServiceProviderAsync(
            ConfigureDynamicProducerEndpoints,
            services => services.AddSingleton(CreateConsumerGroupsSubstitute(group)));

        await serviceProvider.GetRequiredService<IKafkaTestingHelper>().WaitUntilAllMessagesAreConsumedAsync(TestTimeout, endpointName);

        GetWaitedTopicNames(group, nameof(IMockedConsumerGroup.WaitUntilAllMessagesAreConsumedAsync)).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("consumer")]
    [InlineData("topic1,topic2")]
    public async Task WaitUntilAllMessagesAreConsumedAsync_ShouldWaitTopicsOfConsumerEndpoint(string endpointName)
    {
        IMockedConsumerGroup group = Substitute.For<IMockedConsumerGroup>();
        await using StartedServiceProvider serviceProvider = await CreateServiceProviderAsync(
            clients => clients.AddConsumer(consumer => consumer
                .WithGroupId("group1")
                .Consume("consumer", endpoint => endpoint.ConsumeFrom("topic1", "topic2"))),
            services => services.AddSingleton(CreateConsumerGroupsSubstitute(group)));

        await serviceProvider.GetRequiredService<IKafkaTestingHelper>().WaitUntilAllMessagesAreConsumedAsync(TestTimeout, endpointName);

        GetWaitedTopicNames(group, nameof(IMockedConsumerGroup.WaitUntilAllMessagesAreConsumedAsync)).ShouldBe(["topic1", "topic2"]);
    }

    [Fact]
    public async Task WaitUntilAllMessagesAreConsumedAsync_ShouldWaitEachTopicOnce_WhenConsumerEndpointIsAssignedMultiplePartitions()
    {
        IMockedConsumerGroup group = Substitute.For<IMockedConsumerGroup>();
        await using StartedServiceProvider serviceProvider = await CreateServiceProviderAsync(
            clients => clients.AddConsumer(consumer => consumer
                .WithGroupId("group1")
                .Consume(
                    "consumer",
                    endpoint => endpoint.ConsumeFrom(
                        new TopicPartition("topic1", 0),
                        new TopicPartition("topic1", 1),
                        new TopicPartition("topic2", 0)))),
            services => services.AddSingleton(CreateConsumerGroupsSubstitute(group)));

        await serviceProvider.GetRequiredService<IKafkaTestingHelper>().WaitUntilAllMessagesAreConsumedAsync(TestTimeout, "consumer");

        GetWaitedTopicNames(group, nameof(IMockedConsumerGroup.WaitUntilAllMessagesAreConsumedAsync)).ShouldBe(["topic1", "topic2"]);
    }

    [Fact]
    [SuppressMessage("ReSharper", "NotDisposedResource", Justification = "The enumerator is consumed by the helper")]
    public async Task WaitUntilAllMessagesAreConsumedAsync_ShouldWaitRawName_WhenConsumerEndpointIsNotKafka()
    {
        IMockedConsumerGroup group = Substitute.For<IMockedConsumerGroup>();
        IConsumer consumer = Substitute.For<IConsumer>();
        consumer.EndpointsConfiguration.Returns([new TestConsumerEndpointConfiguration("topic1", "topic2")]);
        IConsumerCollection consumers = Substitute.For<IConsumerCollection>();
        consumers.GetEnumerator().Returns(_ => new List<IConsumer> { consumer }.GetEnumerator());
        await using ServiceProvider serviceProvider = new ServiceCollection()
            .AddSingleton(CreateConsumerGroupsSubstitute(group))
            .AddSingleton(consumers)
            .BuildServiceProvider();
        KafkaTestingHelper helper = CreateHelper(serviceProvider);

        await helper.WaitUntilAllMessagesAreConsumedAsync(TestTimeout, "topic1,topic2");

        GetWaitedTopicNames(group, nameof(IMockedConsumerGroup.WaitUntilAllMessagesAreConsumedAsync)).ShouldBe(["topic1,topic2"]);
    }

    [Fact]
    [SuppressMessage("ReSharper", "NotDisposedResource", Justification = "The enumerator is consumed by the helper")]
    public async Task WaitUntilAllMessagesAreConsumedAsync_ShouldWaitRawName_WhenProducerEndpointIsNotKafka()
    {
        IMockedConsumerGroup group = Substitute.For<IMockedConsumerGroup>();
        IProducer producer = Substitute.For<IProducer>();
        producer.EndpointConfiguration.Returns(new TestProducerEndpointConfiguration("topic1") { FriendlyName = "other" });
        IProducerCollection producers = Substitute.For<IProducerCollection>();
        producers.GetEnumerator().Returns(_ => new List<IProducer> { producer }.GetEnumerator());
        await using ServiceProvider serviceProvider = new ServiceCollection()
            .AddSingleton(CreateConsumerGroupsSubstitute(group))
            .AddSingleton(producers)
            .BuildServiceProvider();
        KafkaTestingHelper helper = CreateHelper(serviceProvider);

        await helper.WaitUntilAllMessagesAreConsumedAsync(TestTimeout, "other");

        GetWaitedTopicNames(group, nameof(IMockedConsumerGroup.WaitUntilAllMessagesAreConsumedAsync)).ShouldBe(["topic1"]);
    }

    [Fact]
    public async Task WaitUntilAllMessagesAreConsumedAsync_ShouldWaitTopic_WhenTopicIsSubscribedTogetherWithOtherTopics()
    {
        IMockedConsumerGroup group = Substitute.For<IMockedConsumerGroup>();
        await using StartedServiceProvider serviceProvider = await CreateServiceProviderAsync(
            clients => clients.AddConsumer(consumer => consumer
                .WithGroupId("group1")
                .Consume(endpoint => endpoint.ConsumeFrom("topic1", "topic2"))),
            services => services.AddSingleton(CreateConsumerGroupsSubstitute(group)));

        await serviceProvider.GetRequiredService<IKafkaTestingHelper>().WaitUntilAllMessagesAreConsumedAsync(TestTimeout, "topic2");

        GetWaitedTopicNames(group, nameof(IMockedConsumerGroup.WaitUntilAllMessagesAreConsumedAsync)).ShouldBe(["topic2"]);
    }

    [Theory]
    [InlineData("^topic-.*", GroupProtocol.Classic)]
    [InlineData("^topic-.*", GroupProtocol.Consumer)]
    [InlineData("^topic", GroupProtocol.Classic)]
    public async Task WaitUntilAllMessagesAreConsumedAsync_ShouldWaitTopic_WhenTopicMatchesSubscribedPattern(
        string pattern,
        GroupProtocol groupProtocol)
    {
        IMockedConsumerGroup group = Substitute.For<IMockedConsumerGroup>();
        await using StartedServiceProvider serviceProvider = await CreateServiceProviderAsync(
            clients => clients.AddConsumer(consumer => consumer
                .WithGroupId("group1")
                .WithGroupProtocol(groupProtocol)
                .Consume(endpoint => endpoint.ConsumeFrom(pattern))),
            services => services.AddSingleton(CreateConsumerGroupsSubstitute(group)));

        await serviceProvider.GetRequiredService<IKafkaTestingHelper>().WaitUntilAllMessagesAreConsumedAsync(TestTimeout, "topic-1");

        GetWaitedTopicNames(group, nameof(IMockedConsumerGroup.WaitUntilAllMessagesAreConsumedAsync)).ShouldBe(["topic-1"]);
    }

    [Theory]
    [InlineData("topic3", "^topic-.*", GroupProtocol.Classic)]
    [InlineData("topic-1", "^topic", GroupProtocol.Consumer)]
    [InlineData("^topic-1.*", "^topic-.*", GroupProtocol.Classic)]
    [InlineData("^topic-1.*", "^.*", GroupProtocol.Classic)]
    public async Task WaitUntilAllMessagesAreConsumedAsync_ShouldThrow_WhenEndpointIsNotFound(
        string endpointName,
        string subscribedTopic,
        GroupProtocol groupProtocol)
    {
        IMockedConsumerGroup group = Substitute.For<IMockedConsumerGroup>();
        await using StartedServiceProvider serviceProvider = await CreateServiceProviderAsync(
            clients => clients
                .AddProducer(producer => producer.Produce<TestEventOne>(endpoint => endpoint.ProduceTo("topic1")))
                .AddConsumer(consumer => consumer
                    .WithGroupId("group1")
                    .WithGroupProtocol(groupProtocol)
                    .Consume(endpoint => endpoint.ConsumeFrom("topic2", subscribedTopic))),
            services => services.AddSingleton(CreateConsumerGroupsSubstitute(group)));
        IKafkaTestingHelper helper = serviceProvider.GetRequiredService<IKafkaTestingHelper>();

        Exception exception = await Should.ThrowAsync<InvalidOperationException>(
            helper.WaitUntilAllMessagesAreConsumedAsync(TestTimeout, endpointName).AsTask().WaitAsync(TestTimeout));

        exception.Message.ShouldBe($"Endpoint '{endpointName}' not found.");
    }

    [Fact]
    public async Task WaitUntilAllMessagesAreConsumedAsync_ShouldThrow_WhenEndpointIsNotFoundAndNoConsumerIsRegistered()
    {
        IMockedConsumerGroup group = Substitute.For<IMockedConsumerGroup>();
        await using ServiceProvider serviceProvider = new ServiceCollection()
            .AddSingleton(CreateConsumerGroupsSubstitute(group))
            .BuildServiceProvider();
        KafkaTestingHelper helper = CreateHelper(serviceProvider);

        Exception exception = await Should.ThrowAsync<InvalidOperationException>(
            helper.WaitUntilAllMessagesAreConsumedAsync(TestTimeout, "topic1").AsTask().WaitAsync(TestTimeout));

        exception.Message.ShouldBe("Endpoint 'topic1' not found.");
    }

    [Fact]
    public async Task WaitUntilAllMessagesAreConsumedAsync_ShouldReturnImmediately_WhenMockedKafkaIsNotRegistered()
    {
        await using ServiceProvider serviceProvider = new ServiceCollection().BuildServiceProvider();
        KafkaTestingHelper helper = CreateHelper(serviceProvider);

        await Should.NotThrowAsync(helper.WaitUntilAllMessagesAreConsumedAsync(TestTimeout, "unknown").AsTask().WaitAsync(TestTimeout));
    }

    [Theory]
    [InlineData("topic1", "multiple")]
    [InlineData("topic2", "multiple")]
    [InlineData("static1", "static")]
    [InlineData("orders-eu", "pattern")]
    [InlineData("^orders-.*", "pattern")]
    public async Task GetConsumerForEndpoint_ShouldReturnConsumerSubscribingTopic(string topic, string expectedConsumerName)
    {
        await using StartedServiceProvider serviceProvider = await CreateServiceProviderAsync(clients => clients
            .AddConsumer("multiple", consumer => consumer
                .WithGroupId("group1")
                .Consume<TestEventOne>(endpoint => endpoint.ConsumeFrom("topic1", "topic2")))
            .AddConsumer("static", consumer => consumer
                .WithGroupId("group2")
                .Consume<TestEventOne>(endpoint => endpoint.ConsumeFrom(new TopicPartition("static1", 0))))
            .AddConsumer("pattern", consumer => consumer
                .WithGroupId("group3")
                .Consume<TestEventOne>(endpoint => endpoint.ConsumeFrom("^orders-.*", "topic3"))));

        IConsumer consumer = serviceProvider.GetRequiredService<IKafkaTestingHelper>().GetConsumerForEndpoint(topic);

        consumer.Name.ShouldBe(expectedConsumerName);
    }

    [Theory]
    [InlineData("topic3")]
    [InlineData("^orders")]
    public async Task GetConsumerForEndpoint_ShouldThrow_WhenNoConsumerSubscribesTopic(string endpointName)
    {
        await using StartedServiceProvider serviceProvider = await CreateServiceProviderAsync(clients => clients
            .AddConsumer("consumer1", consumer => consumer
                .WithGroupId("group1")
                .Consume<TestEventOne>(endpoint => endpoint.ConsumeFrom("topic1", "topic2", "^orders-.*"))));
        IKafkaTestingHelper helper = serviceProvider.GetRequiredService<IKafkaTestingHelper>();

        Action act = () => helper.GetConsumerForEndpoint(endpointName);

        act.ShouldThrow<InvalidOperationException>().Message.ShouldBe($"No consumer found for endpoint '{endpointName}'.");
    }

    [Fact]
    public async Task GetConsumerForEndpointAndWait_ShouldResolveOnlyNames_WhenConsumerIsNotKafka()
    {
        IMockedConsumerGroup group = Substitute.For<IMockedConsumerGroup>();
        IConsumer otherConsumer = Substitute.For<IConsumer>();
        otherConsumer.EndpointsConfiguration.Returns([new TestConsumerEndpointConfiguration("topic1", "topic2") { FriendlyName = "other" }]);
        await using ServiceProvider serviceProvider = new ServiceCollection()
            .AddSingleton(CreateConsumerGroupsSubstitute(group))
            .AddSingleton<IConsumerCollection>(new TestConsumerCollection { otherConsumer })
            .BuildServiceProvider();
        KafkaTestingHelper helper = CreateHelper(serviceProvider);

        helper.GetConsumerForEndpoint("other").ShouldBeSameAs(otherConsumer);
        helper.GetConsumerForEndpoint("topic1,topic2").ShouldBeSameAs(otherConsumer);
        Should.Throw<InvalidOperationException>(() => helper.GetConsumerForEndpoint("topic1"));
        await Should.ThrowAsync<InvalidOperationException>(helper.WaitUntilAllMessagesAreConsumedAsync(TestTimeout, "topic1").AsTask());
    }

    [Fact]
    public async Task GetConsumerForEndpointAndWait_ShouldPreferNameOfOtherBrokerOverSubscribedTopic()
    {
        IMockedConsumerGroup group = Substitute.For<IMockedConsumerGroup>();
        await using StartedServiceProvider startedServiceProvider = await CreateServiceProviderAsync(clients => clients
            .AddConsumer(consumer => consumer
                .WithGroupId("group1")
                .Consume<TestEventOne>(endpoint => endpoint.ConsumeFrom("orders", "topic1"))));
        IConsumer kafkaConsumer = startedServiceProvider.GetRequiredService<IKafkaTestingHelper>().GetConsumerForEndpoint("orders");
        IConsumer otherConsumer = Substitute.For<IConsumer>();
        otherConsumer.EndpointsConfiguration.Returns([new TestConsumerEndpointConfiguration("topic2") { FriendlyName = "orders" }]);
        await using ServiceProvider serviceProvider = new ServiceCollection()
            .AddSingleton(CreateConsumerGroupsSubstitute(group))
            .AddSingleton<IConsumerCollection>(new TestConsumerCollection { kafkaConsumer, otherConsumer })
            .BuildServiceProvider();
        KafkaTestingHelper helper = CreateHelper(serviceProvider);

        helper.GetConsumerForEndpoint("orders").ShouldBeSameAs(otherConsumer);
        await helper.WaitUntilAllMessagesAreConsumedAsync(TestTimeout, "orders");

        GetWaitedTopicNames(group, nameof(IMockedConsumerGroup.WaitUntilAllMessagesAreConsumedAsync)).ShouldBe(["topic2"]);
    }

    private static async Task<StartedServiceProvider> CreateServiceProviderAsync(
        Action<KafkaClientsConfigurationBuilder>? configureClients = null,
        Action<IServiceCollection>? configureServices = null)
    {
        ServiceProvider serviceProvider = (ServiceProvider)ServiceProviderHelper.GetServiceProvider(services =>
        {
            SilverbackBuilder silverbackBuilder = services
                .AddFakeLogger()
                .AddSilverback()
                .WithConnectionToMessageBroker(options => options.AddMockedKafka().ManuallyConnect());

            if (configureClients != null)
                silverbackBuilder.AddKafkaClients(clients => configureClients(clients.WithBootstrapServers(BootstrapServers)));

            configureServices?.Invoke(services);
        });

        // The clients are connected manually, so starting the hosted services only initializes the consumers and producers
        foreach (IHostedService hostedService in serviceProvider.GetServices<IHostedService>())
        {
            await hostedService.StartAsync(CancellationToken.None).WaitAsync(TestTimeout);
        }

        return new StartedServiceProvider(serviceProvider);
    }

    // The topic-{0} raw name matches a static and a dynamic endpoint
    private static void ConfigureDynamicProducerEndpoints(KafkaClientsConfigurationBuilder clients) => clients
        .AddProducer(producer => producer
            .Produce<TestEventOne>("dynamic", endpoint => endpoint.ProduceTo((TestEventOne? _) => new TopicPartition("topic1", 1)))
            .Produce<TestEventTwo>(endpoint => endpoint.ProduceTo("topic-{0}"))
            .Produce<TestEventThree>(endpoint => endpoint.ProduceTo("topic-{0}", (TestEventThree? _) => ["1"])));

    private static KafkaTestingHelper CreateHelper(IServiceProvider serviceProvider, LoggerSubstitute<KafkaTestingHelper>? logger = null) =>
        new(serviceProvider, logger ?? new LoggerSubstitute<KafkaTestingHelper>(LogLevel.Trace));

    [SuppressMessage("ReSharper", "NotDisposedResource", Justification = "The enumerator is consumed by the helper")]
    private static IMockedConsumerGroupsCollection CreateConsumerGroupsSubstitute(IMockedConsumerGroup group)
    {
        IMockedConsumerGroupsCollection groups = Substitute.For<IMockedConsumerGroupsCollection>();
        groups.GetEnumerator().Returns(_ => new List<IMockedConsumerGroup> { group }.GetEnumerator());

        return groups;
    }

    private static IReadOnlyCollection<string> GetWaitedTopicNames(IMockedConsumerGroup group, string waitMethodName)
    {
        ICall call = group.ReceivedCalls().ShouldHaveSingleItem();
        call.GetMethodInfo().Name.ShouldBe(waitMethodName);

        return call.GetArguments()[0].ShouldBeAssignableTo<IReadOnlyCollection<string>>().ShouldNotBeNull();
    }

    // Stops the hosted services and disposes the provider, disconnecting the clients connected by the tests (e.g. via GetProducer)
    private sealed class StartedServiceProvider : IServiceProvider, IAsyncDisposable
    {
        private readonly ServiceProvider _serviceProvider;

        public StartedServiceProvider(ServiceProvider serviceProvider)
        {
            _serviceProvider = serviceProvider;
        }

        public object? GetService(Type serviceType) => _serviceProvider.GetService(serviceType);

        public async ValueTask DisposeAsync()
        {
            foreach (IHostedService hostedService in _serviceProvider.GetServices<IHostedService>().Reverse())
            {
                await hostedService.StopAsync(CancellationToken.None).WaitAsync(TestTimeout);
            }

            await _serviceProvider.DisposeAsync();
        }
    }
}
