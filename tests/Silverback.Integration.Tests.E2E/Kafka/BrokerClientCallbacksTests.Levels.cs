// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Collections.Concurrent;
using System.Linq;
using System.Threading.Tasks;
using Confluent.Kafka;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Configuration.Kafka;
using Silverback.Tests.Integration.E2E.TestTypes.Messages;
using Xunit;

namespace Silverback.Tests.Integration.E2E.Kafka;

public partial class BrokerClientCallbacksTests
{
    [Fact]
    public async Task ConsumerCallbacks_ShouldBeInvokedForOwnConsumerAfterBrokerWideOnes()
    {
        ConcurrentQueue<(string Handler, string Consumer)> invocations = [];

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka()
                .AddKafka(kafka => kafka.OnPartitionsAssigned(context => Record("broker-wide", context))))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer("consumer1", consumer => ConfigureConsumer(consumer, "group1")
                    .OnPartitionsAssigned(context => Record("client1", context)))
                .AddConsumer("consumer2", consumer => ConfigureConsumer(consumer, "group2")
                    .OnPartitionsAssigned(context => Record("client2-first", context))
                    .OnPartitionsAssigned(context => Record("client2-second", context)))
                .AddConsumer("consumer3", consumer => ConfigureConsumer(consumer, "group3"))));

        await Helper.WaitUntilConnectedAsync();

        GetHandlers("consumer1").ShouldBe(["broker-wide", "client1"]);
        GetHandlers("consumer2").ShouldBe(["broker-wide", "client2-first", "client2-second"]);
        GetHandlers("consumer3").ShouldBe(["broker-wide"]);

        static KafkaConsumerConfigurationBuilder ConfigureConsumer(KafkaConsumerConfigurationBuilder consumer, string groupId) => consumer
            .WithGroupId(groupId)
            .Consume<TestEventOne>(endpoint => endpoint.ConsumeFrom(DefaultTopicName));

        void Record(string handler, KafkaPartitionsAssignedCallbackContext context) =>
            invocations.Enqueue((handler, context.Consumer.Name));

        string[] GetHandlers(string consumerName) =>
            [.. invocations.Where(invocation => invocation.Consumer == consumerName).Select(invocation => invocation.Handler)];
    }

    [Fact]
    public async Task PartitionsAssignedCallback_ShouldRefineOffsetsSetByBrokerWideOne()
    {
        TestingCollection<TestEventOne> receivedMessages = [];
        Offset? offsetSeenByClientCallback = null;

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(1))
                .AddKafka(kafka => kafka.OnPartitionsAssigned(context => SetOffsets(context, 1))))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddProducer(producer => producer.Produce<TestEventOne>(endpoint => endpoint.ProduceTo(DefaultTopicName)))
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .OnPartitionsAssigned(context =>
                    {
                        offsetSeenByClientCallback = context.Offsets.Single().Offset;
                        SetOffsets(context, 2);
                    })
                    .Consume<TestEventOne>(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddDelegateSubscriber<TestEventOne>(receivedMessages.Add));

        for (int i = 0; i < 4; i++)
        {
            await Helper.GetProducerForEndpoint(DefaultTopicName).ProduceAsync(new TestEventOne { ContentEventOne = $"{i}" });
        }

        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        offsetSeenByClientCallback.ShouldBe(new Offset(1));
        receivedMessages.Select(message => message.ContentEventOne).ShouldBe(["2", "3"]);

        static void SetOffsets(KafkaPartitionsAssignedCallbackContext context, long offset) =>
            context.Offsets = [.. context.Partitions.Select(partition => new TopicPartitionOffset(partition, offset))];
    }
}
