// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Silverback.Configuration;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Mqtt;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Publishing;
using Silverback.Testing;
using Silverback.Tests.Extended.Benchmarks.VersionComparison.Scenarios;

namespace Silverback.Tests.Extended.Benchmarks.VersionComparison.V5_10_0;

/// <summary>
///     The calls of the scenarios to the public API of this Silverback version: the only code that differs between the version
///     comparison projects.
/// </summary>
public sealed class SilverbackVersion : ISilverbackVersion
{
    private const string Topic = "benchmark";

    public void AddSilverback(IServiceCollection services, ScenarioSettings settings)
    {
        SilverbackBuilder silverbackBuilder = services.AddSilverback();

        foreach (Type subscriberType in settings.SingletonSubscribers)
        {
            silverbackBuilder.AddSingletonSubscriber(subscriberType);
        }

        for (int i = 0; i < settings.PassThroughBehaviorsCount; i++)
        {
            silverbackBuilder.AddSingletonBehavior(new PassThroughBehavior());
        }

        switch (settings.Broker)
        {
            case MockedBroker.Kafka:
                AddMockedKafka(silverbackBuilder, settings);
                break;
            case MockedBroker.Mqtt:
                AddMockedMqtt(silverbackBuilder, settings);
                break;
        }

        if (settings.MessageHandler != null)
            silverbackBuilder.AddDelegateSubscriber(settings.MessageHandler);

        if (settings.StreamHandler != null)
            silverbackBuilder.AddDelegateSubscriber(settings.StreamHandler);
    }

    public ISilverbackApi GetApi(IServiceProvider serviceProvider, ScenarioSettings settings) => new Api(serviceProvider, settings);

    private static void AddMockedKafka(SilverbackBuilder silverbackBuilder, ScenarioSettings settings) => silverbackBuilder
        .WithConnectionToMessageBroker(
            options =>
            {
                options.AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(1));

                if (settings.StoreToOutbox)
                {
                    options
                        .AddInMemoryOutbox()
                        .AddOutboxWorker(
                            worker => worker
                                .ProcessOutbox(outbox => outbox.UseMemory())
                                .WithInterval(ScenarioSettings.OutboxWorkerInterval)
                                .WithBatchSize(ScenarioSettings.OutboxWorkerBatchSize));
                }
            })
        .AddKafkaClients(
            clients =>
            {
                clients.WithBootstrapServers("PLAINTEXT://benchmark");

                if (settings.Produce)
                {
                    // The outbox requires a friendly name, which identifies the endpoint of the stored messages
                    clients.AddProducer(
                        producer => producer.Produce<SampleMessage>(
                            settings.StoreToOutbox ? "benchmark-outbox" : null,
                            endpoint =>
                            {
                                endpoint.ProduceTo(Topic);

                                if (settings.StoreToOutbox)
                                    endpoint.StoreToOutbox(outbox => outbox.UseMemory());
                            }));
                }

                if (settings.Consume)
                {
                    clients.AddConsumer(
                        consumer => consumer
                            .WithGroupId("benchmark")
                            .AutoResetOffsetToEarliest()
                            .Consume<SampleMessage>(
                                endpoint =>
                                {
                                    endpoint.ConsumeFrom(Topic);

                                    if (settings.ConsumeBatchSize != null)
                                        endpoint.EnableBatchProcessing(settings.ConsumeBatchSize.Value);

                                    if (settings.AllowStreaming)
                                        endpoint.AllowStreaming();
                                }));
                }
            });

    private static void AddMockedMqtt(SilverbackBuilder silverbackBuilder, ScenarioSettings settings)
    {
        if (settings.StoreToOutbox || settings.ConsumeBatchSize != null || settings.AllowStreaming)
            throw new NotSupportedException("No MQTT scenario uses the outbox, the batch processing or the streaming.");

        silverbackBuilder
            .WithConnectionToMessageBroker(
                options =>
                {
                    // By default, the mock delays each connection, which the consume scenario would measure when reconnecting the consumer
                    options.AddMockedMqtt(mockOptions => mockOptions.DelayConnection(TimeSpan.Zero));
                })
            .AddMqttClients(
                clients =>
                {
                    clients.ConnectViaTcp("benchmark");

                    if (settings.Produce)
                    {
                        clients.AddClient(
                            client => client
                                .WithClientId("benchmark-producer")
                                .Produce<SampleMessage>(endpoint => endpoint.ProduceTo(Topic).WithAtLeastOnceQoS()));
                    }

                    if (settings.Consume)
                    {
                        clients.AddClient(
                            client => client
                                .WithClientId("benchmark-consumer")
                                .RequestPersistentSession()
                                .Consume<SampleMessage>(endpoint => endpoint.ConsumeFrom(Topic).WithAtLeastOnceQoS()));
                    }
                });
    }

    private sealed class PassThroughBehavior : IBehavior
    {
        public ValueTask<IReadOnlyCollection<object?>> HandleAsync(
            IPublisher publisher,
            object message,
            MessageHandler next,
            CancellationToken cancellationToken) =>
            next(message);
    }

    private sealed class Api : ISilverbackApi
    {
        private readonly IServiceProvider _serviceProvider;

        private readonly ScenarioSettings _settings;

        private readonly IPublisher _publisher;

        public Api(IServiceProvider serviceProvider, ScenarioSettings settings)
        {
            _serviceProvider = serviceProvider;
            _settings = settings;
            _publisher = serviceProvider.GetRequiredService<IPublisher>();
        }

        public void Publish(object message) => _publisher.Publish(message);

        public Task PublishAsync(object message) => _publisher.PublishAsync(message);

        public Task PublishAsync(IServiceProvider serviceProvider, object message) =>
            serviceProvider.GetRequiredService<IPublisher>().PublishAsync(message);

        public Task PublishBatchAsync(IEnumerable<SampleMessage> messages) => _publisher.WrapAndPublishBatchAsync(messages);

        public Task PublishBatchAsync(IAsyncEnumerable<SampleMessage> messages) => _publisher.WrapAndPublishBatchAsync(messages);

        public async Task WaitUntilConnectedAsync()
        {
            // The testing helper waits for the consumers only, while a producer fails to produce a batch until its client is initialized,
            // and an MQTT client is initialized before it actually connects in the background
            using CancellationTokenSource timeoutCancellationTokenSource = new(TimeSpan.FromMinutes(1));

            foreach (IBrokerClient client in _serviceProvider.GetRequiredService<IBrokerClientCollection>())
            {
                while (client.Status != ClientStatus.Initialized || client is IMqttClientWrapper { IsConnected: false })
                {
                    await Task.Delay(10, timeoutCancellationTokenSource.Token);
                }
            }

            await GetTestingHelper().WaitUntilConnectedAsync();
        }

        public async Task StopConsumingAsync()
        {
            foreach (IConsumer consumer in _serviceProvider.GetRequiredService<IConsumerCollection>())
            {
                if (_settings.Broker == MockedBroker.Mqtt)
                    await consumer.Client.DisconnectAsync();
                else
                    await consumer.StopAsync();
            }
        }

        public async Task StartConsumingAsync()
        {
            foreach (IConsumer consumer in _serviceProvider.GetRequiredService<IConsumerCollection>())
            {
                if (_settings.Broker == MockedBroker.Mqtt)
                    await consumer.Client.ConnectAsync();
                else
                    await consumer.StartAsync();
            }
        }

        public ValueTask<bool> IsOutboxEmptyAsync() => GetTestingHelper().IsOutboxEmptyAsync();

        private ITestingHelper GetTestingHelper() => _settings.Broker == MockedBroker.Mqtt
            ? _serviceProvider.GetRequiredService<IMqttTestingHelper>()
            : _serviceProvider.GetRequiredService<IKafkaTestingHelper>();
    }
}
