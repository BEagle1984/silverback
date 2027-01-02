// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Messaging.Broker.Mqtt;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Publishing;
using Silverback.Tests.Integration.E2E.TestTypes;
using Silverback.Tests.Integration.E2E.TestTypes.Messages;
using Xunit;

namespace Silverback.Tests.Integration.E2E.Mqtt;

public partial class BrokerClientCallbacksTests
{
    [Fact]
    public async Task ConnectedCallback_ShouldBeInvoked()
    {
        TestConnectedCallback callback = new();

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
            .AddMqttClients(clients => clients
                .AddClient(client => client
                    .WithClientId(DefaultClientId).ConnectViaTcp("e2e-mqtt-broker")
                    .AddCallback(callback)
                    .Produce<IIntegrationEvent>(producer => producer.ProduceTo(DefaultTopicName))
                    .Consume(consumer => consumer.ConsumeFrom(DefaultTopicName))))
            .AddIntegrationSpyAndSubscriber());

        await AsyncTestingUtil.WaitAsync(() => callback.CallsCount > 0);

        callback.CallsCount.ShouldBe(1);
    }

    [Fact]
    public async Task ConnectedCallback_ShouldProduceFromWithinTheCallback()
    {
        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
            .AddMqttClients(clients => clients
                .AddClient(client => client
                    .WithClientId(DefaultClientId).ConnectViaTcp("e2e-mqtt-broker")
                    .AddCallback<SendMessageConnectedCallback>()
                    .Produce<IIntegrationEvent>(producer => producer.ProduceTo(DefaultTopicName))
                    .Consume(consumer => consumer.ConsumeFrom(DefaultTopicName))))
            .AddIntegrationSpyAndSubscriber());

        await AsyncTestingUtil.WaitAsync(() => Helper.Spy.InboundEnvelopes.Count > 0);

        Helper.Spy.OutboundEnvelopes.Count.ShouldBe(1);
        Helper.Spy.InboundEnvelopes.Count.ShouldBe(1);
    }

    // The message published by the first invocation waits for the client to connect again, or fails if the loss is still being handled
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConnectedCallback_ShouldProduceFromWithinTheCallback_WhenConnectionEndedMeanwhile(bool isAcknowledgmentFailing)
    {
        BlockingConnectedCallbackGate gate = new();
        TestingCollection<string?> processedMessages = [];
        await Host.ConfigureServicesAndRunAsync(services => services
            .AddSingleton(gate)
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
            .AddMqttClients(clients => clients
                .ConnectViaTcp("e2e-mqtt-broker")
                .AddClient(client => client
                    .WithClientId("producer")
                    .Produce<TestEventOne>(endpoint => endpoint.ProduceTo(DefaultTopicName).WithAtLeastOnceQoS()))
                .AddClient(client => client
                    .WithClientId(DefaultClientId)
                    .AddCallback<BlockingConnectedCallback>()
                    .RequestPersistentSession()
                    .Produce<TestEventTwo>(endpoint => endpoint.ProduceTo("e2e/callback").WithAtLeastOnceQoS())
                    .Consume<TestEventOne>(endpoint => endpoint.ConsumeFrom(DefaultTopicName).WithAtLeastOnceQoS())))
            .AddDelegateSubscriber<TestEventOne>(message => processedMessages.Add(message.ContentEventOne))
            .Services.AddSingleton<IMqttNetClientFactory, RecordingMqttNetClientFactory>());
        await gate.Invoked.Task.WaitAsync(DisconnectionTimeout);

        RecordingMqttNetClientFactory clientFactory =
            (RecordingMqttNetClientFactory)Host.ServiceProvider.GetRequiredService<IMqttNetClientFactory>();
        int failuresCount = 0;

        if (isAcknowledgmentFailing)
        {
            clientFactory.Acknowledging = (_, _) => Interlocked.Increment(ref failuresCount) == 1
                ? throw new InvalidOperationException("The acknowledgment failed.")
                : Task.CompletedTask;
        }
        else
        {
            clientFactory.LoseConnection(DefaultClientId);
        }

        using IServiceScope scope = Host.ServiceProvider.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IPublisher>().PublishEventAsync(new TestEventOne { ContentEventOne = "1" });

        if (isAcknowledgmentFailing)
            await AsyncTestingUtil.WaitAsync(() => failuresCount == 1, DisconnectionTimeout);

        gate.Release.SetResult();
        await gate.CompletedAgain.Task.WaitAsync(DisconnectionTimeout);
        await Helper.WaitUntilAllMessagesAreConsumedAsync(DisconnectionTimeout);

        processedMessages.ShouldContain("1");
    }

    [Fact]
    public async Task ConnectedCallback_ShouldNotBeInvoked_WhenClientIsDisconnectedWhilePreviousOneIsRunning()
    {
        TaskCompletionSource invoked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        WaitingConnectedCallback waitingCallback = new(invoked, release.Task);
        TestConnectedCallback skippedCallback = new();
        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
            .AddMqttClients(clients => clients
                .AddClient(client => client
                    .WithClientId(DefaultClientId).ConnectViaTcp("e2e-mqtt-broker")
                    .AddCallback(waitingCallback)
                    .AddCallback(skippedCallback)
                    .Produce<IIntegrationEvent>(producer => producer.ProduceTo(DefaultTopicName)))));
        await invoked.Task.WaitAsync(DisconnectionTimeout);

        IBrokerClientCollection clients = Host.ServiceProvider.GetRequiredService<IBrokerClientCollection>();
        await clients.DisconnectAllAsync().AsTask().WaitAsync(DisconnectionTimeout);
        release.SetResult();
        await Task.Delay(100);
        skippedCallback.CallsCount.ShouldBe(0);

        await clients.ConnectAllAsync();
        await AsyncTestingUtil.WaitAsync(() => skippedCallback.CallsCount > 0);
        skippedCallback.CallsCount.ShouldBe(1);
    }

    private sealed class BlockingConnectedCallbackGate
    {
        private int _invocationsCount;

        public TaskCompletionSource Invoked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // The callback was invoked for the next connection and published its message
        public TaskCompletionSource CompletedAgain { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int NotifyInvoked()
        {
            Invoked.TrySetResult();

            return Interlocked.Increment(ref _invocationsCount);
        }
    }

    private sealed class BlockingConnectedCallback : IMqttClientConnectedCallback
    {
        private readonly IPublisher _publisher;

        private readonly BlockingConnectedCallbackGate _gate;

        public BlockingConnectedCallback(IPublisher publisher, BlockingConnectedCallbackGate gate)
        {
            _publisher = publisher;
            _gate = gate;
        }

        public async Task OnClientConnectedAsync(MqttClientConnectedCallbackContext context)
        {
            int invocation = _gate.NotifyInvoked();
            await _gate.Release.Task.WaitAsync(DisconnectionTimeout);
            await _publisher.PublishEventAsync(new TestEventTwo());

            if (invocation == 2)
                _gate.CompletedAgain.TrySetResult();
        }
    }

    private sealed class WaitingConnectedCallback : IMqttClientConnectedCallback
    {
        private readonly TaskCompletionSource _invoked;

        private readonly Task _releaseTask;

        public WaitingConnectedCallback(TaskCompletionSource invoked, Task releaseTask)
        {
            _invoked = invoked;
            _releaseTask = releaseTask;
        }

        public Task OnClientConnectedAsync(MqttClientConnectedCallbackContext context)
        {
            _invoked.TrySetResult();

            return _releaseTask.WaitAsync(DisconnectionTimeout);
        }
    }

    private sealed class TestConnectedCallback : IMqttClientConnectedCallback
    {
        public int CallsCount { get; private set; }

        public Task OnClientConnectedAsync(MqttClientConnectedCallbackContext context)
        {
            CallsCount++;
            return Task.CompletedTask;
        }
    }

    private sealed class SendMessageConnectedCallback : IMqttClientConnectedCallback
    {
        private readonly IPublisher _publisher;

        public SendMessageConnectedCallback(IPublisher publisher)
        {
            _publisher = publisher;
        }

        public Task OnClientConnectedAsync(MqttClientConnectedCallbackContext context) =>
            _publisher.PublishAsync(new TestEventOne());
    }
}
