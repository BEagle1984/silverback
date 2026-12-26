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
using Silverback.Messaging.Publishing;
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

    // Nothing is polled since the reconnection, except for the end of the partition
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PartitionEofCallback_ShouldNotBeInvokedAgain_WhenIdleConsumerIsRestarted(bool processTogether)
    {
        TimeSpan timeout = TimeSpan.FromSeconds(10);
        KafkaPartitionEofCallback callback = new();
        ConcurrentQueue<string?> received = new();

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(1)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddProducer(producer => producer
                    .Produce<TestEventOne>(endpoint => endpoint.ProduceTo(DefaultTopicName, 0)))
                .AddConsumer(consumer =>
                {
                    consumer
                        .WithGroupId(DefaultGroupId)
                        .CommitOffsetEach(1)
                        .EnablePartitionEof()
                        .Consume<TestEventOne>(endpoint => endpoint.ConsumeFrom(DefaultTopicName).OnError(policy => policy.Retry(1)));

                    if (processTogether)
                        consumer.ProcessAllPartitionsTogether();
                }))
            .AddSingletonBrokerClientCallback(callback)
            .AddDelegateSubscriber<TestEventOne>(HandleMessage));

        void HandleMessage(TestEventOne message)
        {
            received.Enqueue(message.ContentEventOne);

            if (message.ContentEventOne == "3" && received.Count(content => content == "3") == 1)
                throw new InvalidOperationException("Retry!");
        }

        IPublisher publisher = Host.ServiceProvider.GetRequiredService<IPublisher>();
        await publisher.PublishEventAsync(new TestEventOne { ContentEventOne = "1" });
        await publisher.PublishEventAsync(new TestEventOne { ContentEventOne = "2" });
        await Helper.WaitUntilAllMessagesAreCommittedAsync(timeout);

        IConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();
        await consumer.Client.DisconnectAsync().AsTask().WaitAsync(timeout);
        int previousCount = callback.AllPartitionsEofCallbackCount;
        await consumer.Client.ConnectAsync().AsTask().WaitAsync(timeout);
        await AsyncTestingUtil.WaitAsync(() => callback.AllPartitionsEofCallbackCount > previousCount, timeout);

        await consumer.StopAsync().AsTask().WaitAsync(timeout);
        await consumer.StartAsync().AsTask().WaitAsync(timeout);
        await AsyncTestingUtil.WaitAsync(() => consumer.StatusInfo.Status == ConsumerStatus.Consuming, TimeSpan.FromMilliseconds(500));

        callback.AllPartitionsEofCallbackCount.ShouldBe(previousCount + 1);

        await publisher.PublishEventAsync(new TestEventOne { ContentEventOne = "3" });
        await Helper.WaitUntilAllMessagesAreCommittedAsync(timeout);

        received.ShouldBe(["1", "2", "3", "3"]);
    }

    // The message and the end of the partition following it are both polled while the previous message is still being processed
    [Fact]
    public async Task PartitionEofCallback_ShouldBeInvokedAfterMessage_WhenConsumerSeeksToEndWhileProcessing()
    {
        TimeSpan timeout = TimeSpan.FromSeconds(10);
        ConcurrentQueue<string?> events = new();
        KafkaPartitionEofCallback callback = new(() => events.Enqueue("end"));
        TaskCompletionSource processingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseProcessing = new(TaskCreationOptions.RunContinuationsAsynchronously);

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(1)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddProducer(producer => producer
                    .Produce<TestEventOne>(endpoint => endpoint.ProduceTo(DefaultTopicName, 0)))
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .CommitOffsetEach(1)
                    .EnablePartitionEof()
                    .Consume<TestEventOne>(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddSingletonBrokerClientCallback(callback)
            .AddDelegateSubscriber<TestEventOne>(HandleMessage));

        async Task HandleMessage(TestEventOne message)
        {
            events.Enqueue(message.ContentEventOne);

            if (message.ContentEventOne != "1")
                return;

            processingStarted.TrySetResult();
            await releaseProcessing.Task.WaitAsync(timeout);
        }

        KafkaConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<KafkaConsumer>().Single();
        IPublisher publisher = Host.ServiceProvider.GetRequiredService<IPublisher>();
        await publisher.PublishEventAsync(new TestEventOne { ContentEventOne = "1" });
        await processingStarted.Task.WaitAsync(timeout);

        consumer.Seek(new TopicPartitionOffset(DefaultTopicName, 0, Offset.End));
        await publisher.PublishEventAsync(new TestEventOne { ContentEventOne = "2" });
        await AsyncTestingUtil.WaitAsync(() => events.Contains("2"), TimeSpan.FromMilliseconds(200));
        int previousCount = events.Count;
        releaseProcessing.TrySetResult();

        await AsyncTestingUtil.WaitAsync(() => events.Count > previousCount + 1, timeout);
        events.Skip(previousCount).Take(2).ShouldBe(["2", "end"]);

        await publisher.PublishEventAsync(new TestEventOne { ContentEventOne = "3" });
        await AsyncTestingUtil.WaitAsync(() => events.Contains("3"), timeout);
        await Helper.WaitUntilAllMessagesAreCommittedAsync(timeout);

        events.Where(name => name != "end").ShouldBe(["1", "2", "3"]);
    }

    private sealed class KafkaPartitionEofCallback : IKafkaPartitionEofCallback
    {
        private readonly Action? _onEndReached;

        public KafkaPartitionEofCallback(Action? onEndReached = null)
        {
            _onEndReached = onEndReached;
        }

        public int AllPartitionsEofCallbackCount => PartitionEofCallbacksDictionary.Sum(pair => pair.Value);

        private ConcurrentDictionary<TopicPartition, int> PartitionEofCallbacksDictionary { get; } = new();

        public bool Contains(TopicPartition topicPartition) => PartitionEofCallbacksDictionary.ContainsKey(topicPartition);

        public void OnEndOfTopicPartitionReached(TopicPartition topicPartition, IKafkaConsumer consumer)
        {
            PartitionEofCallbacksDictionary.AddOrUpdate(topicPartition, 1, (_, value) => value + 1);
            _onEndReached?.Invoke();
        }
    }
}
