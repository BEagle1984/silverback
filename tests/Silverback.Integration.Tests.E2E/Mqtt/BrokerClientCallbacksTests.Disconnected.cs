// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Messaging.Broker.Mqtt;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Configuration.Mqtt;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Publishing;
using Silverback.Tests.Integration.E2E.TestTypes;
using Silverback.Tests.Integration.E2E.TestTypes.Messages;
using Xunit;

namespace Silverback.Tests.Integration.E2E.Mqtt;

public partial class BrokerClientCallbacksTests
{
    private static readonly TimeSpan DisconnectionTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task DisconnectingCallback_ShouldBeInvoked()
    {
        TestDisconnectingCallback callback = new();

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
            .AddMqttClients(clients => clients
                .AddClient(client => client
                    .WithClientId(DefaultClientId).ConnectViaTcp("e2e-mqtt-broker")
                    .Produce<IIntegrationEvent>(producer => producer.ProduceTo(DefaultTopicName))
                    .Consume(consumer => consumer.ConsumeFrom(DefaultTopicName))))
            .AddSingletonBrokerClientCallback(callback)
            .AddIntegrationSpyAndSubscriber());

        IConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();
        await consumer.Client.DisconnectAsync();

        await AsyncTestingUtil.WaitAsync(() => callback.CallsCount > 0);

        callback.CallsCount.ShouldBe(1);
    }

    [Fact]
    public async Task DisconnectingCallback_ShouldProduceFromWithinTheCallback()
    {
        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
            .AddMqttClients(clients => clients
                .AddClient(client => client
                    .WithClientId(DefaultClientId).ConnectViaTcp("e2e-mqtt-broker")
                    .Produce<IIntegrationEvent>(producer => producer.ProduceTo(DefaultTopicName)) // Produce to same topic to test disconnect deadlocks
                    .Consume(consumer => consumer.ConsumeFrom(DefaultTopicName))))
            .AddScopedBrokerClientCallback<SendMessageDisconnectingCallback>()
            .AddIntegrationSpyAndSubscriber());

        IConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();
        await consumer.Client.DisconnectAsync();

        await AsyncTestingUtil.WaitAsync(() => Helper.Spy.OutboundEnvelopes.Count > 0);

        Helper.Spy.OutboundEnvelopes.Count.ShouldBe(1);
    }

    // More messages than the buffer can hold are waiting, which nobody reads anymore
    [Fact]
    public async Task DisconnectingCallback_ShouldNotLetClientConnectAgain_WhenConnectionIsLostMeanwhile()
    {
        const int messagesCount = 6;
        BlockingDisconnectingCallback callback = new();
        TestingCollection<string?> processedMessages = [];
        IConsumer consumer = await StartConsumingAsync(callback, processedMessages, messagesCount);

        Task disconnecting = consumer.Client.DisconnectAsync().AsTask();

        try
        {
            await callback.Invoked.WaitAsync(DisconnectionTimeout);
            await LoseConnectionWhileDisconnectingAsync(consumer);
        }
        finally
        {
            callback.Release();
        }

        await disconnecting.WaitAsync(DisconnectionTimeout);
        consumer.Client.Status.ShouldBe(ClientStatus.Disconnected);
        processedMessages.ShouldBeEmpty();
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(messagesCount);

        await consumer.Client.ConnectAsync().AsTask().WaitAsync(DisconnectionTimeout);
        await AsyncTestingUtil.WaitAsync(() => processedMessages.Count == messagesCount, DisconnectionTimeout);
        await Helper.WaitUntilAllMessagesAreConsumedAsync(DisconnectionTimeout);

        processedMessages.ShouldBe(["1", "2", "3", "4", "5", "6"]);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);
    }

    // The client stays connected, unless there's no connection to be kept
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisconnectingCallback_ShouldNotPreventConsumingAgain_WhenItFails(bool isConnectionLost)
    {
        const int messagesCount = 6;
        BlockingDisconnectingCallback callback = new() { IsFailing = true };
        TestingCollection<string?> processedMessages = [];
        IConsumer consumer = await StartConsumingAsync(callback, processedMessages, messagesCount);

        Task disconnecting = consumer.Client.DisconnectAsync().AsTask();

        try
        {
            await callback.Invoked.WaitAsync(DisconnectionTimeout);

            if (isConnectionLost)
                await LoseConnectionWhileDisconnectingAsync(consumer);
        }
        finally
        {
            callback.Release();
        }

        await Should.ThrowAsync<BrokerClientCallbackInvocationException>(disconnecting.WaitAsync(DisconnectionTimeout));
        callback.IsFailing = false;
        processedMessages.ShouldBeEmpty();

        consumer.Client.Status.ShouldBe(isConnectionLost ? ClientStatus.Disconnected : ClientStatus.Initialized);

        if (isConnectionLost)
            await consumer.Client.ConnectAsync().AsTask().WaitAsync(DisconnectionTimeout);
        else
            await consumer.StartAsync().AsTask().WaitAsync(DisconnectionTimeout);

        await AsyncTestingUtil.WaitAsync(() => processedMessages.Count == messagesCount, DisconnectionTimeout);
        await Helper.WaitUntilAllMessagesAreConsumedAsync(DisconnectionTimeout);

        processedMessages.ShouldBe(["1", "2", "3", "4", "5", "6"]);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);
    }

    // Returns while the first message is being processed, until the consumer is stopped
    private async Task<IConsumer> StartConsumingAsync(
        BlockingDisconnectingCallback callback,
        TestingCollection<string?> processedMessages,
        int messagesCount)
    {
        TaskCompletionSource firstMessageReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
            .AddMqttClients(clients => clients
                .ConnectViaTcp("e2e-mqtt-broker")
                .AddClient(client => client
                    .WithClientId(DefaultClientId)
                    .RequestPersistentSession()
                    .Consume<TestEventOne>(endpoint => endpoint
                        .ConsumeFrom(DefaultTopicName)
                        .WithAtLeastOnceQoS()))
                .AddClient(client => client
                    .WithClientId("other-client")
                    .Produce<TestEventOne>(endpoint => endpoint
                        .ProduceTo(DefaultTopicName)
                        .WithAtLeastOnceQoS())))
            .AddSingletonBrokerClientCallback(callback)
            .AddDelegateSubscriber<TestEventOne, CancellationToken>(HandleAsync)
            .Services.AddSingleton<IMqttNetClientFactory, RecordingMqttNetClientFactory>());

        async Task HandleAsync(TestEventOne message, CancellationToken cancellationToken)
        {
            if (firstMessageReceived.TrySetResult())
                await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);

            processedMessages.Add(message.ContentEventOne);
        }

        IPublisher publisher = Host.ServiceProvider.GetRequiredService<IPublisher>();

        for (int i = 1; i <= messagesCount; i++)
        {
            await publisher.PublishEventAsync(new TestEventOne { ContentEventOne = i.ToString(CultureInfo.InvariantCulture) });
        }

        await firstMessageReceived.Task.WaitAsync(DisconnectionTimeout);

        return Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();
    }

    private async Task LoseConnectionWhileDisconnectingAsync(IConsumer consumer)
    {
        ((RecordingMqttNetClientFactory)Host.ServiceProvider.GetRequiredService<IMqttNetClientFactory>()).LoseConnection(DefaultClientId);

        // Longer than the interval of the connection checks
        await Task.Delay(700);
        ((IMqttClientWrapper)consumer.Client).IsConnected.ShouldBeFalse();
    }

    private sealed class TestDisconnectingCallback : IMqttClientDisconnectingCallback
    {
        public int CallsCount { get; private set; }

        public Task OnClientDisconnectingAsync(MqttClientConfiguration configuration)
        {
            CallsCount++;
            return Task.CompletedTask;
        }
    }

    private sealed class BlockingDisconnectingCallback : IMqttClientDisconnectingCallback
    {
        private readonly TaskCompletionSource _invoked = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Invoked => _invoked.Task;

        public bool IsFailing { get; set; }

        public void Release() => _released.TrySetResult();

        public async Task OnClientDisconnectingAsync(MqttClientConfiguration configuration)
        {
            _invoked.TrySetResult();
            await _released.Task.WaitAsync(TimeSpan.FromSeconds(30));

            if (IsFailing)
                throw new InvalidOperationException("The callback failed.");
        }
    }

    private sealed class SendMessageDisconnectingCallback : IMqttClientDisconnectingCallback
    {
        private readonly IPublisher _publisher;

        public SendMessageDisconnectingCallback(IPublisher publisher)
        {
            _publisher = publisher;
        }

        public Task OnClientDisconnectingAsync(MqttClientConfiguration configuration) =>
            _publisher.PublishAsync(new TestEventOne());
    }
}
