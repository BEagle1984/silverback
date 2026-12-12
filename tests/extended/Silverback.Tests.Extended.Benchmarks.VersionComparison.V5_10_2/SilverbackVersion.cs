// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Silverback.Configuration;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Mqtt;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Producing.TransactionalOutbox;
using Silverback.Messaging.Publishing;
using Silverback.Tests.Extended.Benchmarks.VersionComparison.Scenarios;

namespace Silverback.Tests.Extended.Benchmarks.VersionComparison.V5_10_2;

/// <summary>
///     The calls of the scenarios to the public API of this Silverback version: the only code that differs between the version
///     comparison projects.
/// </summary>
public sealed class SilverbackVersion : ISilverbackVersion
{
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
            case BrokerType.Kafka:
                AddKafka(silverbackBuilder, settings);
                break;
            case BrokerType.Mqtt:
                AddMqtt(silverbackBuilder, settings);
                break;
        }

        if (settings.MessageHandler != null)
            silverbackBuilder.AddDelegateSubscriber(settings.MessageHandler);

        if (settings.StreamHandler != null)
            silverbackBuilder.AddDelegateSubscriber(settings.StreamHandler);
    }

    public ISilverbackApi GetApi(IServiceProvider serviceProvider, ScenarioSettings settings) => new Api(serviceProvider, settings);

    public async Task PrepareRealBrokerAsync(ScenarioSettings settings)
    {
        if (settings.Broker != BrokerType.Kafka || settings.RealBrokerEndpoint == null)
            return;

        // Created up front, otherwise the consumer would wait for the producer to create it, and the first message would wait for its
        // creation
        using IAdminClient adminClient = CreateKafkaAdminClient(settings.RealBrokerEndpoint);

        await adminClient.CreateTopicsAsync(
        [
            new TopicSpecification
            {
                Name = settings.Topic,
                NumPartitions = 1,
                ReplicationFactor = 1
            }
        ]);
    }

    public async Task CleanUpRealBrokerAsync(ScenarioSettings settings)
    {
        if (settings.Broker != BrokerType.Kafka || settings.RealBrokerEndpoint == null)
            return;

        using IAdminClient adminClient = CreateKafkaAdminClient(settings.RealBrokerEndpoint);

        await adminClient.DeleteTopicsAsync([settings.Topic]);
    }

    private static string GetKafkaBootstrapServers(DnsEndPoint endpoint) => $"PLAINTEXT://{endpoint.Host}:{endpoint.Port}";

    private static IAdminClient CreateKafkaAdminClient(DnsEndPoint endpoint) =>
        new AdminClientBuilder(
                new AdminClientConfig
                {
                    BootstrapServers = GetKafkaBootstrapServers(endpoint)
                })
            .Build();

    private static void AddKafka(SilverbackBuilder silverbackBuilder, ScenarioSettings settings) => silverbackBuilder
        .WithConnectionToMessageBroker(
            options =>
            {
                if (settings.RealBrokerEndpoint == null)
                    options.AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(1));
                else
                    options.AddKafka();

                if (settings.StoreToOutbox)
                {
                    options
                        .AddInMemoryOutbox()
                        .AddOutboxWorker(
                            worker => worker
                                .ProcessOutbox(outbox => outbox.UseMemory())
                                .WithBatchSize(ScenarioSettings.OutboxBatchSize));
                }
            })
        .AddKafkaClients(
            clients =>
            {
                clients.WithBootstrapServers(
                    settings.RealBrokerEndpoint == null
                        ? "PLAINTEXT://benchmark"
                        : GetKafkaBootstrapServers(settings.RealBrokerEndpoint));

                if (settings.Produce)
                {
                    // The outbox requires a friendly name, which identifies the endpoint of the stored messages
                    clients.AddProducer(
                        producer => producer.Produce<SampleMessage>(
                            settings.StoreToOutbox ? "benchmark-outbox" : null,
                            endpoint =>
                            {
                                endpoint.ProduceTo(settings.Topic);

                                if (settings.StoreToOutbox)
                                    endpoint.StoreToOutbox(outbox => outbox.UseMemory());
                            }));
                }

                if (settings.Consume)
                {
                    clients.AddConsumer(
                        consumer => consumer
                            .WithGroupId(settings.Topic)
                            .AutoResetOffsetToEarliest()
                            .Consume<SampleMessage>(
                                endpoint =>
                                {
                                    endpoint.ConsumeFrom(settings.Topic);

                                    if (settings.ConsumeBatchSize != null)
                                        endpoint.EnableBatchProcessing(settings.ConsumeBatchSize.Value);

                                    if (settings.AllowStreaming)
                                        endpoint.AllowStreaming();
                                }));
                }
            });

    private static void AddMqtt(SilverbackBuilder silverbackBuilder, ScenarioSettings settings)
    {
        if (settings.StoreToOutbox || settings.ConsumeBatchSize != null || settings.AllowStreaming)
            throw new NotSupportedException("No MQTT scenario uses the outbox, the batch processing or the streaming.");

        silverbackBuilder
            .WithConnectionToMessageBroker(
                options =>
                {
                    // By default, the mock delays each connection, which would slow down the setup of every host
                    if (settings.RealBrokerEndpoint == null)
                        options.AddMockedMqtt(mockOptions => mockOptions.DelayConnection(TimeSpan.Zero));
                    else
                        options.AddMqtt();
                })
            .AddMqttClients(
                clients =>
                {
                    if (settings.RealBrokerEndpoint == null)
                        clients.ConnectViaTcp("benchmark");
                    else
                        clients.ConnectViaTcp(settings.RealBrokerEndpoint.Host, settings.RealBrokerEndpoint.Port);

                    if (settings.Produce)
                    {
                        clients.AddClient(
                            client => client
                                .WithClientId($"{settings.Topic}-producer")
                                .Produce<SampleMessage>(
                                    endpoint => endpoint
                                        .ProduceTo(settings.Topic)
                                        .WithAtLeastOnceQoS()));
                    }

                    if (settings.Consume)
                    {
                        clients.AddClient(
                            client => client
                                .WithClientId($"{settings.Topic}-consumer")
                                .Consume<SampleMessage>(
                                    endpoint => endpoint
                                        .ConsumeFrom(settings.Topic)
                                        .WithAtLeastOnceQoS()));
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
        private static readonly TimeSpan ConnectionTimeout = TimeSpan.FromMinutes(1);

        private readonly IServiceProvider _serviceProvider;

        private readonly ScenarioSettings _settings;

        private readonly IPublisher _publisher;

        public Api(IServiceProvider serviceProvider, ScenarioSettings settings)
        {
            _serviceProvider = serviceProvider;
            _settings = settings;
            _publisher = serviceProvider.GetRequiredService<IPublisher>();

            if (settings.StoreToOutbox)
                OutboxWorkerService = serviceProvider.GetServices<IHostedService>().OfType<OutboxWorkerService>().Single();
        }

        private OutboxWorkerService OutboxWorkerService
        {
            get => field ?? throw new InvalidOperationException("The scenario doesn't store the messages in the outbox.");
            init;
        }

        public void Publish(object message) => _publisher.Publish(message);

        public Task PublishAsync(object message) => _publisher.PublishAsync(message);

        public Task PublishAsync(IServiceProvider serviceProvider, object message) =>
            serviceProvider.GetRequiredService<IPublisher>().PublishAsync(message);

        public Task PublishHandledAsync(object message) => _publisher.PublishAsync(message, throwIfUnhandled: true);

        public Task PublishBatchAsync(IEnumerable<SampleMessage> messages) => _publisher.WrapAndPublishBatchAsync(messages);

        public Task PublishBatchAsync(IAsyncEnumerable<SampleMessage> messages) => _publisher.WrapAndPublishBatchAsync(messages);

        public async Task WaitUntilConnectedAsync()
        {
            // A producer fails to produce a batch until its client is initialized, an MQTT client is initialized before it actually
            // connects in the background, and a consumer is connected once its partitions are assigned or its topic is subscribed
            Stopwatch stopwatch = Stopwatch.StartNew();

            foreach (IBrokerClient client in _serviceProvider.GetRequiredService<IBrokerClientCollection>())
            {
                await WaitUntilAsync(
                    () => client.Status == ClientStatus.Initialized && client is not IMqttClientWrapper { IsConnected: false },
                    $"The client {client.DisplayName} didn't connect within the timeout.",
                    stopwatch);
            }

            foreach (IConsumer consumer in _serviceProvider.GetRequiredService<IConsumerCollection>())
            {
                await WaitUntilAsync(
                    () => consumer.StatusInfo.Status >= ConsumerStatus.Connected,
                    $"The consumer {consumer.DisplayName} didn't connect within the timeout.",
                    stopwatch);
            }
        }

        public async Task StopConsumingAsync()
        {
            foreach (IConsumer consumer in _serviceProvider.GetRequiredService<IConsumerCollection>())
            {
                await consumer.StopAsync();

                // The Kafka client would otherwise keep fetching the messages produced in the meantime, before the measurement
                if (consumer is IKafkaConsumer kafkaConsumer)
                    kafkaConsumer.Pause([new TopicPartition(_settings.Topic, 0)]);
            }
        }

        public async Task StartConsumingAsync()
        {
            foreach (IConsumer consumer in _serviceProvider.GetRequiredService<IConsumerCollection>())
            {
                if (consumer is IKafkaConsumer kafkaConsumer)
                    kafkaConsumer.Resume([new TopicPartition(_settings.Topic, 0)]);

                await consumer.StartAsync();
            }
        }

        public Task PauseOutboxWorkerAsync() => OutboxWorkerService.StopAsync(CancellationToken.None);

        public async Task ProcessOutboxAsync()
        {
            if (!await OutboxWorkerService.OutboxWorker.ProcessOutboxAsync(CancellationToken.None))
                throw new InvalidOperationException("The outbox worker found no messages in the outbox.");

            // The first pass doesn't report the failed deliveries, whose messages stay in the outbox
            if (await OutboxWorkerService.OutboxWorker.ProcessOutboxAsync(CancellationToken.None))
                throw new InvalidOperationException("The outbox worker left some messages in the outbox.");
        }

        private static async Task WaitUntilAsync(Func<bool> condition, string timeoutMessage, Stopwatch stopwatch)
        {
            while (!condition.Invoke())
            {
                if (stopwatch.Elapsed > ConnectionTimeout)
                    throw new TimeoutException(timeoutMessage);

                await Task.Delay(10);
            }
        }
    }
}
