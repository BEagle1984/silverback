// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading.Tasks;
using Confluent.Kafka;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Messaging.Configuration;
using Silverback.Tests.Integration.E2E.TestTypes.Messages;
using Xunit;

namespace Silverback.Tests.Integration.E2E.Kafka;

public partial class BrokerClientCallbacksTests
{
    [Fact]
    public async Task PartitionEofCallback_ShouldBeInvokedForAllConsumers()
    {
        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .AddSingletonBrokerClientCallback<KafkaPartitionEofCallback>()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(3)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(
                    "consumer1",
                    consumer => consumer
                        .WithGroupId("group1")
                        .EnablePartitionEof()
                        .Consume(endpoint => endpoint.ConsumeFrom("topic1")))
                .AddConsumer(
                    "consumer2",
                    consumer => consumer
                        .WithGroupId("group2")
                        .EnablePartitionEof()
                        .Consume(endpoint => endpoint.ConsumeFrom("topic2"))))
            .AddIntegrationSpyAndSubscriber());

        KafkaPartitionEofCallback callbackKafkaEndOfPartitionReached = (KafkaPartitionEofCallback)Host
            .ServiceProvider
            .GetServices<IBrokerClientCallback>()
            .First(service => service is KafkaPartitionEofCallback);

        await AsyncTestingUtil.WaitAsync(() => callbackKafkaEndOfPartitionReached.AllPartitionsEofCallbackCount == 6);

        IConsumer consumer1 = Helper.GetConsumer("consumer1");
        IConsumer consumer2 = Helper.GetConsumer("consumer2");

        // Stop, produce a few messages and restart the consumers to ensure that the EOF Callback is called only once per partition
        await consumer1.StopAsync();
        await consumer2.StopAsync();

        IProducer producer1 = Helper.GetProducerForEndpoint("topic1");
        await producer1.ProduceAsync(new TestEventWithKafkaKey { KafkaKey = 42 });
        await producer1.ProduceAsync(new TestEventWithKafkaKey { KafkaKey = 42 });
        IProducer producer2 = Helper.GetProducerForEndpoint("topic2");
        await producer2.ProduceAsync(new TestEventWithKafkaKey { KafkaKey = 42 });
        await producer2.ProduceAsync(new TestEventWithKafkaKey { KafkaKey = 42 });

        await consumer1.StartAsync();
        await consumer2.StartAsync();

        await Helper.WaitUntilAllMessagesAreConsumedAsync();
        await AsyncTestingUtil.WaitAsync(() => callbackKafkaEndOfPartitionReached.AllPartitionsEofCallbackCount == 8);

        // There are 3 partitions and 1 message will be published, so a total of 4 EOF callbacks per consumer are expected
        callbackKafkaEndOfPartitionReached.AllPartitionsEofCallbackCount.ShouldBe(8);
    }

    // The end of the partition without messages is polled while its channel is still processing the message of the other partition
    [Fact]
    public async Task PartitionEofCallback_ShouldBeInvoked_WhenConsumerIsRestartedBeforeEndIsRead()
    {
        TimeSpan timeout = TimeSpan.FromSeconds(10);
        TopicPartition emptyPartition = new(DefaultTopicName, 1);
        KafkaPartitionEofCallback callback = new();
        TaskCompletionSource processing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(2))
                .ManuallyConnect())
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .CommitOffsetEach(1)
                    .EnablePartitionEof()
                    .ProcessAllPartitionsTogether()
                    .Consume<TestEventOne>(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddSingletonBrokerClientCallback(new SetOffsetPartitionsAssignedCallback(0))
            .AddSingletonBrokerClientCallback(callback)
            .AddDelegateSubscriber<TestEventOne>(HandleMessageAsync));

        async Task HandleMessageAsync(TestEventOne message)
        {
            processing.TrySetResult();
            await released.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }

        IProducer producer = Helper.GetProducer(producer => producer
            .WithBootstrapServers("PLAINTEXT://e2e")
            .Produce<TestEventOne>(endpoint => endpoint.ProduceTo(DefaultTopicName, 0)));
        await producer.ProduceAsync(new TestEventOne());

        IConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();
        await consumer.Client.ConnectAsync();
        await processing.Task.WaitAsync(timeout);
        bool isEndRead = callback.Contains(emptyPartition);

        Task stopping = consumer.StopAsync().AsTask();
        released.SetResult();
        await stopping.WaitAsync(timeout);
        callback.Contains(emptyPartition).ShouldBe(isEndRead);

        await consumer.StartAsync().AsTask().WaitAsync(timeout);
        await AsyncTestingUtil.WaitAsync(() => callback.Contains(emptyPartition), timeout);

        callback.Contains(emptyPartition).ShouldBeTrue();
        await Helper.WaitUntilAllMessagesAreCommittedAsync(timeout);
    }

    private sealed class KafkaPartitionEofCallback : IKafkaPartitionEofCallback
    {
        public int AllPartitionsEofCallbackCount => PartitionEofCallbacksDictionary.Sum(pair => pair.Value);

        private ConcurrentDictionary<TopicPartition, int> PartitionEofCallbacksDictionary { get; } = new();

        public bool Contains(TopicPartition topicPartition) => PartitionEofCallbacksDictionary.ContainsKey(topicPartition);

        public void OnEndOfTopicPartitionReached(TopicPartition topicPartition, IKafkaConsumer consumer) =>
            PartitionEofCallbacksDictionary.AddOrUpdate(topicPartition, 1, (_, value) => value + 1);
    }
}
