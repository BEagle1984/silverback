// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MQTTnet;
using NSubstitute;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Mqtt.Mocks;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Configuration.Mqtt;
using Silverback.Testing;
using Silverback.Tests.Logging;
using Silverback.Tests.Types;
using Silverback.Tests.Types.Domain;
using Xunit;

namespace Silverback.Tests.Integration.Mqtt.Testing.Testing;

public partial class MqttTestingHelperTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public void GetClientSession_ShouldReturnSessionFromInMemoryBroker()
    {
        IInMemoryMqttBroker broker = Substitute.For<IInMemoryMqttBroker>();
        IClientSession session = Substitute.For<IClientSession>();
        broker.GetClientSession("client").Returns(session);
        MqttTestingHelper helper = CreateHelper(services => services.AddSingleton(broker));

        IClientSession result = helper.GetClientSession("client");

        result.ShouldBeSameAs(session);
    }

    [Fact]
    public void GetClientSession_ShouldThrow_WhenInMemoryBrokerIsNotRegistered()
    {
        MqttTestingHelper helper = CreateHelper(_ => { });

        Action act = () => helper.GetClientSession("client");

        act.ShouldThrow<InvalidOperationException>().Message.ShouldBe("The IInMemoryMqttBroker is not initialized.");
    }

    [Fact]
    public void GetMessages_ShouldReturnMessagesFromInMemoryBroker()
    {
        IInMemoryMqttBroker broker = Substitute.For<IInMemoryMqttBroker>();
        MqttApplicationMessage[] messages = [new MqttApplicationMessageBuilder().WithTopic("topic").Build()];
        broker.GetMessages("topic").Returns(messages);
        MqttTestingHelper helper = CreateHelper(services => services.AddSingleton(broker));

        IReadOnlyList<MqttApplicationMessage> result = helper.GetMessages("topic");

        result.ShouldBeSameAs(messages);
    }

    [Fact]
    public void GetMessages_ShouldThrow_WhenInMemoryBrokerIsNotRegistered()
    {
        MqttTestingHelper helper = CreateHelper(_ => { });

        Action act = () => helper.GetMessages("topic");

        act.ShouldThrow<InvalidOperationException>().Message.ShouldBe("The IInMemoryMqttBroker is not initialized.");
    }

    [Fact]
    public Task WaitUntilAllMessagesAreConsumedAsync_ShouldComplete_WhenInMemoryBrokerIsNotRegistered()
    {
        MqttTestingHelper helper = CreateHelper(_ => { });

        Task waitTask = helper.WaitUntilAllMessagesAreConsumedAsync(TestTimeout).AsTask();

        return Should.NotThrowAsync(waitTask.WaitAsync(TestTimeout));
    }

    [Fact]
    public async Task WaitUntilAllMessagesAreConsumedAsync_ShouldWaitAllTopics_WhenNoEndpointIsSpecified()
    {
        IInMemoryMqttBroker broker = CreateBrokerCapturingWaitedTopics(out List<IReadOnlyCollection<string>> waitedTopics);
        await using ServiceProvider serviceProvider = CreateServiceProviderWithClients(ConfigureEndpoints, broker);
        IMqttTestingHelper helper = serviceProvider.GetRequiredService<IMqttTestingHelper>();

        await helper.WaitUntilAllMessagesAreConsumedAsync(TestTimeout);

        waitedTopics.ShouldHaveSingleItem().ShouldBeEmpty();
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Awaited before the disposal")]
    public async Task WaitUntilAllMessagesAreConsumedAsync_ShouldThrowTimeoutException_WhenTokenIsCanceledBeforeBrokerIsWaited()
    {
        using CancellationTokenSource cancellationTokenSource = new();
        IInMemoryMqttBroker broker = Substitute.For<IInMemoryMqttBroker>();
        broker
            .WaitUntilAllMessagesAreConsumedAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                // Like the broker called with an already canceled token, which returns without throwing
                cancellationTokenSource.Cancel();

                return Task.CompletedTask;
            });
        await using ServiceProvider serviceProvider = CreateServiceProviderWithClients(ConfigureEndpoints, broker);
        IMqttTestingHelper helper = serviceProvider.GetRequiredService<IMqttTestingHelper>();

        TimeoutException exception = await Should.ThrowAsync<TimeoutException>(
            helper.WaitUntilAllMessagesAreConsumedAsync(cancellationTokenSource.Token).AsTask().WaitAsync(TestTimeout));

        exception.Message.ShouldBe("Timeout elapsed before all messages could be consumed and processed");
    }

    [Theory]
    [InlineData("producer1")]
    [InlineData("out/topic")]
    public async Task WaitUntilAllMessagesAreConsumedAsync_ShouldWaitProducedTopic_WhenProducerEndpointIsSpecified(string endpointName)
    {
        IInMemoryMqttBroker broker = CreateBrokerCapturingWaitedTopics(out List<IReadOnlyCollection<string>> waitedTopics);
        await using ServiceProvider serviceProvider = CreateServiceProviderWithClients(ConfigureEndpoints, broker);
        IMqttTestingHelper helper = serviceProvider.GetRequiredService<IMqttTestingHelper>();

        await helper.WaitUntilAllMessagesAreConsumedAsync(TestTimeout, endpointName);

        waitedTopics.ShouldHaveSingleItem().ShouldBe(["out/topic"]);
    }

    [Theory]
    [InlineData("consumer1")]
    [InlineData("in/topic,$share/group/shared,sensors/+")]
    public async Task WaitUntilAllMessagesAreConsumedAsync_ShouldWaitEachSubscribedTopic_WhenConsumerEndpointIsSpecified(string endpointName)
    {
        IInMemoryMqttBroker broker = CreateBrokerCapturingWaitedTopics(out List<IReadOnlyCollection<string>> waitedTopics);
        await using ServiceProvider serviceProvider = CreateServiceProviderWithClients(ConfigureEndpoints, broker);
        IMqttTestingHelper helper = serviceProvider.GetRequiredService<IMqttTestingHelper>();

        await helper.WaitUntilAllMessagesAreConsumedAsync(TestTimeout, endpointName);

        waitedTopics.ShouldHaveSingleItem().ShouldBe(["in/topic", "$share/group/shared", "sensors/+"]);
    }

    [Theory]
    [InlineData("dynamic")]
    [InlineData("out/{0}")] // Matches a static and a dynamic endpoint
    public async Task WaitUntilAllMessagesAreConsumedAsync_ShouldWaitAllTopics_WhenProducerEndpointTopicIsDynamic(string endpointName)
    {
        IInMemoryMqttBroker broker = CreateBrokerCapturingWaitedTopics(out List<IReadOnlyCollection<string>> waitedTopics);
        await using ServiceProvider serviceProvider = CreateServiceProviderWithClients(
            clients => clients
                .ConnectViaTcp("server")
                .AddClient(client => client
                    .WithClientId("producer")
                    .Produce<object>("dynamic", endpoint => endpoint.ProduceTo(_ => "out/dynamic"))
                    .Produce<TestEventOne>(endpoint => endpoint.ProduceTo("out/{0}"))
                    .Produce<TestEventTwo>(endpoint => endpoint.ProduceTo("out/{0}", _ => ["1"]))),
            broker);
        IMqttTestingHelper helper = serviceProvider.GetRequiredService<IMqttTestingHelper>();

        await helper.WaitUntilAllMessagesAreConsumedAsync(TestTimeout, endpointName);

        waitedTopics.ShouldHaveSingleItem().ShouldBeEmpty();
    }

    [Theory]
    [InlineData("in/topic")]
    [InlineData("$share/group/shared")]
    [InlineData("$share/other/shared")]
    [InlineData("shared")]
    [InlineData("sensors/temperature")]
    [InlineData("sensors/+")]
    public async Task WaitUntilAllMessagesAreConsumedAsync_ShouldWaitTopic_WhenTopicIsSubscribedByConsumerEndpoint(string topic)
    {
        IInMemoryMqttBroker broker = CreateBrokerCapturingWaitedTopics(out List<IReadOnlyCollection<string>> waitedTopics);
        await using ServiceProvider serviceProvider = CreateServiceProviderWithClients(ConfigureEndpoints, broker);
        IMqttTestingHelper helper = serviceProvider.GetRequiredService<IMqttTestingHelper>();

        await helper.WaitUntilAllMessagesAreConsumedAsync(TestTimeout, topic);

        waitedTopics.ShouldHaveSingleItem().ShouldBe([topic]);
    }

    [Fact]
    [SuppressMessage("ReSharper", "NotDisposedResource", Justification = "The enumerator is consumed by the testing helper")]
    public async Task WaitUntilAllMessagesAreConsumedAsync_ShouldWaitRawName_WhenProducerEndpointIsNotMqtt()
    {
        IInMemoryMqttBroker broker = CreateBrokerCapturingWaitedTopics(out List<IReadOnlyCollection<string>> waitedTopics);
        IProducer producer = Substitute.For<IProducer>();
        producer.EndpointConfiguration.Returns(new TestProducerEndpointConfiguration("topic1") { FriendlyName = "other" });
        IProducerCollection producers = Substitute.For<IProducerCollection>();
        producers.GetEnumerator().Returns(_ => ((IEnumerable<IProducer>)[producer]).GetEnumerator());
        MqttTestingHelper helper = CreateHelper(services => services
            .AddSingleton(broker)
            .AddSingleton(producers));

        await helper.WaitUntilAllMessagesAreConsumedAsync(TestTimeout, "other");

        waitedTopics.ShouldHaveSingleItem().ShouldBe(["topic1"]);
    }

    [Fact]
    [SuppressMessage("ReSharper", "NotDisposedResource", Justification = "The enumerator is consumed by the testing helper")]
    public async Task WaitUntilAllMessagesAreConsumedAsync_ShouldWaitRawName_WhenConsumerEndpointIsNotMqtt()
    {
        IInMemoryMqttBroker broker = CreateBrokerCapturingWaitedTopics(out List<IReadOnlyCollection<string>> waitedTopics);
        IConsumer consumer = Substitute.For<IConsumer>();
        consumer.EndpointsConfiguration.Returns([new TestConsumerEndpointConfiguration("topic1", "topic2") { FriendlyName = "other" }]);
        IConsumerCollection consumers = Substitute.For<IConsumerCollection>();
        consumers.GetEnumerator().Returns(_ => ((IEnumerable<IConsumer>)[consumer]).GetEnumerator());
        MqttTestingHelper helper = CreateHelper(services => services
            .AddSingleton(broker)
            .AddSingleton(consumers));

        await helper.WaitUntilAllMessagesAreConsumedAsync(TestTimeout, "other");

        waitedTopics.ShouldHaveSingleItem().ShouldBe(["topic1,topic2"]);
    }

    [Theory]
    [InlineData("in/other")]
    [InlineData("sensors/#")] // Isn't subscribed, even if the plus sign of a subscribed filter could match the hash sign as a character
    public async Task WaitUntilAllMessagesAreConsumedAsync_ShouldThrow_WhenEndpointIsNotFound(string endpointName)
    {
        IInMemoryMqttBroker broker = CreateBrokerCapturingWaitedTopics(out List<IReadOnlyCollection<string>> waitedTopics);
        await using ServiceProvider serviceProvider = CreateServiceProviderWithClients(ConfigureEndpoints, broker);
        IMqttTestingHelper helper = serviceProvider.GetRequiredService<IMqttTestingHelper>();

        Func<Task> act = () => helper.WaitUntilAllMessagesAreConsumedAsync(TestTimeout, endpointName).AsTask();

        (await act.ShouldThrowAsync<InvalidOperationException>()).Message.ShouldBe($"Endpoint '{endpointName}' not found.");
        waitedTopics.ShouldBeEmpty();
    }

    [Fact]
    public async Task WaitUntilAllMessagesAreConsumedAsync_ShouldThrow_WhenNoConsumerIsRegistered()
    {
        IInMemoryMqttBroker broker = CreateBrokerCapturingWaitedTopics(out List<IReadOnlyCollection<string>> waitedTopics);
        MqttTestingHelper helper = CreateHelper(services => services.AddSingleton(broker));

        Func<Task> act = () => helper.WaitUntilAllMessagesAreConsumedAsync(TestTimeout, "topic").AsTask();

        (await act.ShouldThrowAsync<InvalidOperationException>()).Message.ShouldBe("Endpoint 'topic' not found.");
        waitedTopics.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("in/topic", "consumer")]
    [InlineData("shared", "consumer")]
    [InlineData("$share/group/shared", "consumer")]
    [InlineData("$share/other/shared", "consumer")]
    [InlineData("sensors/temperature", "consumer")]
    [InlineData("sensors/+", "consumer")]
    [InlineData("other/topic", "other")]
    public async Task GetConsumerForEndpoint_ShouldReturnConsumerSubscribingTopic(string topic, string expectedClientId)
    {
        await using ServiceProvider serviceProvider = CreateServiceProviderWithClients(clients =>
        {
            ConfigureEndpoints(clients);
            clients.AddClient(client => client.WithClientId("other").Consume(endpoint => endpoint.ConsumeFrom("other/topic", "other/+")));
        });

        IConsumer consumer = serviceProvider.GetRequiredService<IMqttTestingHelper>().GetConsumerForEndpoint(topic);

        consumer.ShouldBeOfType<MqttConsumer>().Configuration.ClientId.ShouldBe(expectedClientId);
    }

    [Theory]
    [InlineData("in/other")]
    [InlineData("sensors/#")]
    public async Task GetConsumerForEndpoint_ShouldThrow_WhenNoConsumerSubscribesTopic(string endpointName)
    {
        await using ServiceProvider serviceProvider = CreateServiceProviderWithClients(ConfigureEndpoints);
        IMqttTestingHelper helper = serviceProvider.GetRequiredService<IMqttTestingHelper>();

        Action act = () => helper.GetConsumerForEndpoint(endpointName);

        act.ShouldThrow<InvalidOperationException>().Message.ShouldBe($"No consumer found for endpoint '{endpointName}'.");
    }

    [Fact]
    public async Task GetConsumerForEndpointAndWait_ShouldResolveOnlyNames_WhenConsumerIsNotMqtt()
    {
        IInMemoryMqttBroker broker = CreateBrokerCapturingWaitedTopics(out List<IReadOnlyCollection<string>> waitedTopics);
        IConsumer otherConsumer = Substitute.For<IConsumer>();
        otherConsumer.EndpointsConfiguration.Returns([new TestConsumerEndpointConfiguration("topic1", "topic2") { FriendlyName = "other" }]);
        MqttTestingHelper helper = CreateHelper(services => services
            .AddSingleton(broker)
            .AddSingleton<IConsumerCollection>(new TestConsumerCollection { otherConsumer }));

        helper.GetConsumerForEndpoint("other").ShouldBeSameAs(otherConsumer);
        helper.GetConsumerForEndpoint("topic1,topic2").ShouldBeSameAs(otherConsumer);
        Should.Throw<InvalidOperationException>(() => helper.GetConsumerForEndpoint("topic1"));
        await Should.ThrowAsync<InvalidOperationException>(helper.WaitUntilAllMessagesAreConsumedAsync(TestTimeout, "topic1").AsTask());
        waitedTopics.ShouldBeEmpty();
    }

    [Fact]
    public async Task GetConsumerForEndpointAndWait_ShouldPreferNameOfOtherBrokerOverSubscribedTopic()
    {
        IInMemoryMqttBroker broker = CreateBrokerCapturingWaitedTopics(out List<IReadOnlyCollection<string>> waitedTopics);
        await using ServiceProvider serviceProvider = CreateServiceProviderWithClients(clients => clients
            .ConnectViaTcp("server")
            .AddClient(client => client
                .WithClientId("client")
                .Consume<TestEventOne>(endpoint => endpoint.ConsumeFrom("orders", "topic1"))));
        IConsumer mqttConsumer = serviceProvider.GetRequiredService<IMqttTestingHelper>().GetConsumerForEndpoint("orders");
        IConsumer otherConsumer = Substitute.For<IConsumer>();
        otherConsumer.EndpointsConfiguration.Returns([new TestConsumerEndpointConfiguration("topic2") { FriendlyName = "orders" }]);
        MqttTestingHelper helper = CreateHelper(services => services
            .AddSingleton(broker)
            .AddSingleton<IConsumerCollection>(new TestConsumerCollection { mqttConsumer, otherConsumer }));

        helper.GetConsumerForEndpoint("orders").ShouldBeSameAs(otherConsumer);
        await helper.WaitUntilAllMessagesAreConsumedAsync(TestTimeout, "orders");

        waitedTopics.ShouldHaveSingleItem().ShouldBe(["topic2"]);
    }

    [Theory]
    [InlineData("$share/topic")]
    [InlineData("$share/group/")]
    [InlineData("$share/")]
    public async Task GetConsumerForEndpointAndWait_ShouldThrow_WhenSharedSubscriptionHasNoTopic(string endpointName)
    {
        IInMemoryMqttBroker broker = CreateBrokerCapturingWaitedTopics(out List<IReadOnlyCollection<string>> waitedTopics);
        await using ServiceProvider serviceProvider = CreateServiceProviderWithClients(
            clients => clients
                .ConnectViaTcp("server")
                .AddClient(client => client.WithClientId("consumer").Consume(endpoint => endpoint.ConsumeFrom("#")))
                .AddClient(client => client.WithClientId("consumer2").Consume(endpoint => endpoint.ConsumeFrom("+"))),
            broker);
        IMqttTestingHelper helper = serviceProvider.GetRequiredService<IMqttTestingHelper>();

        Should.Throw<InvalidOperationException>(() => helper.GetConsumerForEndpoint(endpointName));
        Should.Throw<InvalidOperationException>(() => helper.GetProducerForEndpoint(endpointName));
        await Should.ThrowAsync<InvalidOperationException>(helper.WaitUntilAllMessagesAreConsumedAsync(TestTimeout, endpointName).AsTask());
        waitedTopics.ShouldBeEmpty();
    }

    [Fact]
    public async Task GetProducerForEndpoint_ShouldThrow_WhenFriendlyNameIsSharedSubscriptionWithoutTopic()
    {
        await using ServiceProvider serviceProvider = CreateServiceProviderWithClients(clients => clients
            .ConnectViaTcp("server")
            .AddClient(client => client
                .WithClientId("client")
                .Consume<TestEventOne>("$share/group", endpoint => endpoint.ConsumeFrom("#"))));
        IMqttTestingHelper helper = serviceProvider.GetRequiredService<IMqttTestingHelper>();

        InvalidOperationException exception = Should.Throw<InvalidOperationException>(() => helper.GetProducerForEndpoint("$share/group"));

        exception.Message.ShouldContain("since it only subscribes wildcard topic filters");
    }

    private static void ConfigureEndpoints(MqttClientsConfigurationBuilder clients) => clients
        .ConnectViaTcp("server")
        .AddClient(client => client
            .WithClientId("producer")
            .Produce<object>("producer1", endpoint => endpoint.ProduceTo("out/topic")))
        .AddClient(client => client
            .WithClientId("consumer")
            .Consume("consumer1", endpoint => endpoint.ConsumeFrom("in/topic", "$share/group/shared", "sensors/+")));

    private static IInMemoryMqttBroker CreateBrokerCapturingWaitedTopics(out List<IReadOnlyCollection<string>> waitedTopics)
    {
        List<IReadOnlyCollection<string>> topics = [];
        IInMemoryMqttBroker broker = Substitute.For<IInMemoryMqttBroker>();
        broker
            .WaitUntilAllMessagesAreConsumedAsync(Arg.Do<IReadOnlyCollection<string>>(topics.Add), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        waitedTopics = topics;

        return broker;
    }

    private static MqttTestingHelper CreateHelper(Action<IServiceCollection> servicesConfigurationAction)
    {
        ServiceCollection services = [];
        servicesConfigurationAction(services);

        return new MqttTestingHelper(services.BuildServiceProvider(), new LoggerSubstitute<MqttTestingHelper>(LogLevel.Trace));
    }

    // The returned provider must be disposed, to disconnect the clients connected by the tests (e.g. via GetProducer)
    private static ServiceProvider CreateServiceProviderWithClients(
        Action<MqttClientsConfigurationBuilder> clientsConfigurationAction,
        IInMemoryMqttBroker? broker = null)
    {
        ServiceProvider serviceProvider = (ServiceProvider)ServiceProviderHelper.GetServiceProvider(services =>
        {
            services
                .AddFakeLogger()
                .AddSilverback()
                .WithConnectionToMessageBroker(options => options.AddMockedMqtt(mockedOptions => mockedOptions.DelayConnection(TimeSpan.Zero)))
                .AddMqttClients(clientsConfigurationAction);

            if (broker != null)
                services.AddSingleton(broker);
        });

        // Like the hosted service at startup, without connecting the clients
        using IServiceScope scope = serviceProvider.CreateScope();
        BrokerClientsConfigurationBuilder brokerClientsConfigurationBuilder = new(scope.ServiceProvider);

        foreach (IBrokerClientsConfigurator configurator in scope.ServiceProvider.GetServices<IBrokerClientsConfigurator>())
        {
            configurator.Configure(brokerClientsConfigurationBuilder);
        }

        foreach (IBrokerClientsInitializer initializer in scope.ServiceProvider.GetServices<IBrokerClientsInitializer>())
        {
            initializer.Initialize();
        }

        return serviceProvider;
    }
}
