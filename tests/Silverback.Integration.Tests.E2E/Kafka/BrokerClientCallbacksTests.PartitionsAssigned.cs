// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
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
    public async Task PartitionsAssignedCallback_ShouldSetOffset()
    {
        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedKafka())
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .AddCallback<ResetOffsetPartitionsAssignedCallback>()
                    .Consume(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddIntegrationSpyAndSubscriber());

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);

        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "Message 1" });
        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "Message 2" });
        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "Message 3" });

        await Helper.WaitUntilAllMessagesAreConsumedAsync();
        Helper.Spy.InboundEnvelopes.Count.ShouldBe(3);

        IConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();

        await consumer.Client.DisconnectAsync();
        await consumer.Client.ConnectAsync();

        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "Message 4" });

        await Helper.WaitUntilAllMessagesAreConsumedAsync();
        Helper.Spy.InboundEnvelopes.Count.ShouldBe(7);
    }

    [Fact]
    public async Task PartitionsAssignedCallback_ShouldNotSetOffset_WhenCallbackDoesNotSetOffsets()
    {
        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedKafka())
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .AddCallback<NoResetPartitionsAssignedCallback>()
                    .Consume(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddIntegrationSpyAndSubscriber());

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);

        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "Message 1" });
        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "Message 2" });
        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "Message 3" });

        await Helper.WaitUntilAllMessagesAreConsumedAsync();
        Helper.Spy.InboundEnvelopes.Count.ShouldBe(3);

        IConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();

        await consumer.Client.DisconnectAsync();
        await consumer.Client.ConnectAsync();

        await Helper.WaitUntilConnectedAsync();

        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "Message 4" });

        await Helper.WaitUntilAllMessagesAreConsumedAsync();
        Helper.Spy.InboundEnvelopes.Count.ShouldBe(4);
    }

    [Fact]
    public async Task PartitionsAssignedCallback_ShouldNotSkipMessagesProducedWhileStopped_WhenSettingOffsetToEnd()
    {
        TimeSpan timeout = TimeSpan.FromSeconds(10);
        KafkaPartitionEofCallback eofCallback = new();
        TestingCollection<string> receivedMessages = [];

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(1)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .AddCallback(new SetOffsetPartitionsAssignedCallback(Offset.End))
                    .AddCallback(eofCallback)
                    .CommitOffsetEach(1)
                    .EnablePartitionEof()
                    .Consume<TestEventOne>(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddDelegateSubscriber<TestEventOne>(message => receivedMessages.Add(message.ContentEventOne!)));

        IConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();
        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);
        await AsyncTestingUtil.WaitAsync(() => eofCallback.AllPartitionsEofCallbackCount == 1, timeout);
        eofCallback.AllPartitionsEofCallbackCount.ShouldBe(1);

        await consumer.StopAsync().AsTask().WaitAsync(timeout);
        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "Message 1" });
        await consumer.StartAsync().AsTask().WaitAsync(timeout);
        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "Message 2" });
        await Helper.WaitUntilAllMessagesAreCommittedAsync(timeout);

        receivedMessages.ShouldBe(["Message 1", "Message 2"]);
    }

    private sealed class SetOffsetPartitionsAssignedCallback : IKafkaPartitionsAssignedCallback
    {
        private readonly Offset _offset;

        public SetOffsetPartitionsAssignedCallback(Offset offset)
        {
            _offset = offset;
        }

        public void OnPartitionsAssigned(KafkaPartitionsAssignedCallbackContext context) =>
            context.Offsets = [.. context.Partitions.Select(topicPartition => new TopicPartitionOffset(topicPartition, _offset))];
    }

    private class ResetOffsetPartitionsAssignedCallback : IKafkaPartitionsAssignedCallback
    {
        public void OnPartitionsAssigned(KafkaPartitionsAssignedCallbackContext context) =>
            context.Offsets = [.. context.Partitions.Select(topicPartition => new TopicPartitionOffset(topicPartition, Offset.Beginning))];
    }

    private sealed class NoResetPartitionsAssignedCallback : IKafkaPartitionsAssignedCallback
    {
        public void OnPartitionsAssigned(KafkaPartitionsAssignedCallbackContext context)
        {
        }
    }
}
