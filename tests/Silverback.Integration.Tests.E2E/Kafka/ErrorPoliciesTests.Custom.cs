// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Configuration;
using Silverback.Tests.Integration.E2E.TestTypes;
using Silverback.Tests.Integration.E2E.TestTypes.Messages;
using Xunit;

namespace Silverback.Tests.Integration.E2E.Kafka;

public partial class ErrorPoliciesTests
{
    [Fact]
    public async Task CustomPolicy_ShouldReplaceErrorPoliciesAndSkipMessage()
    {
        TestingCollection<string?> receivedMessages = [];
        TestingCollection<Exception> handledExceptions = [];

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(1)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .CommitOffsetEach(1)
                    .Consume<TestEventOne>(endpoint => endpoint
                        .ConsumeFrom(DefaultTopicName)
                        .OnError(new CustomSkipErrorPolicy(HandlingError)))))
            .AddDelegateSubscriber<TestEventOne>(HandleMessage));

        void HandlingError(Exception exception) => handledExceptions.Add(exception);

        void HandleMessage(TestEventOne message)
        {
            receivedMessages.Add(message.ContentEventOne);

            if (message.ContentEventOne == "2")
                throw new ArgumentException("Skip!");
        }

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);
        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "1" });
        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "2" });
        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "3" });
        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        receivedMessages.ShouldBe(["1", "2", "3"]);
        handledExceptions.Count.ShouldBe(1);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(3);
        Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single().StatusInfo.Status.ShouldBe(ConsumerStatus.Consuming);
    }

    [Theory]
    [InlineData("not handled")]
    [InlineData("error handling failed")]
    public async Task CustomPolicy_ShouldStopConsumerWithoutCommitting_WhenErrorIsNotHandled(string scenario)
    {
        TestingCollection<string?> receivedMessages = [];
        TestingCollection<Exception> handledExceptions = [];

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(1)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .CommitOffsetEach(1)
                    .Consume<TestEventOne>(endpoint => endpoint
                        .ConsumeFrom(DefaultTopicName)
                        .OnError(new CustomSkipErrorPolicy(HandlingError)))))
            .AddDelegateSubscriber<TestEventOne>(HandleMessage));

        void HandlingError(Exception exception)
        {
            handledExceptions.Add(exception);
            throw new InvalidOperationException("Error handling failed.");
        }

        void HandleMessage(TestEventOne message)
        {
            receivedMessages.Add(message.ContentEventOne);

            if (message.ContentEventOne == "2")
                throw scenario == "not handled" ? new InvalidOperationException("Stop!") : new ArgumentException("Skip!");
        }

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);
        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "1" });
        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "2" });

        IConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();
        await AsyncTestingUtil.WaitAsync(() => consumer.StatusInfo.Status == ConsumerStatus.Stopped);

        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);
        receivedMessages.ShouldBe(["1", "2"]);
        handledExceptions.Count.ShouldBe(scenario == "not handled" ? 0 : 1);
        await AsyncTestingUtil.WaitAsync(() => DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName) == 1);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(1);
    }
}
