// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Broker;
using Xunit;

namespace Silverback.Tests.Integration.Testing.Testing;

public partial class TestingHelperTests
{
    [Theory]
    [InlineData("producer2")]
    [InlineData("topic2")]
    public void GetProducerForEndpoint_ShouldReturnConfiguredProducer(string endpointName)
    {
        IProducer producer1 = CreateProducer("topic1", "producer1");
        IProducer producer2 = CreateProducer("topic2", "producer2");
        TestTestingHelper testingHelper = CreateTestingHelper(
            services => services.AddSingleton<IProducerCollection>(new TestProducerCollection { producer1, producer2 }));

        IProducer producer = testingHelper.GetProducerForEndpoint(endpointName);

        producer.ShouldBeSameAs(producer2);
    }

    [Fact]
    public void GetProducerForEndpoint_ShouldPreferFriendlyNameOverTopicName()
    {
        IProducer producerWithTopicName = CreateProducer("name");
        IProducer producerWithFriendlyName = CreateProducer("topic", "name");
        TestTestingHelper testingHelper = CreateTestingHelper(
            services => services.AddSingleton<IProducerCollection>(
                new TestProducerCollection { producerWithTopicName, producerWithFriendlyName }));

        IProducer producer = testingHelper.GetProducerForEndpoint("name");

        producer.ShouldBeSameAs(producerWithFriendlyName);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GetProducerForEndpoint_ShouldGetProducerForConsumer_WhenNoProducerIsConfigured(bool registerProducers)
    {
        ConsumerCollection consumers = [CreateConsumer("consumer", "topic1", null)];
        IProducer newProducer = Substitute.For<IProducer>();
        IConsumerCollection? receivedConsumers = null;
        string? receivedEndpointName = null;
        TestTestingHelper testingHelper = CreateTestingHelper(
            services =>
            {
                services.AddSingleton<IConsumerCollection>(consumers);

                if (registerProducers)
                    services.AddSingleton<IProducerCollection>(new TestProducerCollection { CreateProducer("topic2", "producer2") });
            });
        testingHelper.ProducerForConsumerFactory = (consumerCollection, endpointName) =>
        {
            receivedConsumers = consumerCollection;
            receivedEndpointName = endpointName;
            return newProducer;
        };

        IProducer producer = testingHelper.GetProducerForEndpoint("topic1");

        producer.ShouldBeSameAs(newProducer);
        receivedConsumers.ShouldBeSameAs(consumers);
        receivedEndpointName.ShouldBe("topic1");
    }

    [Fact]
    public void GetProducerForEndpoint_ShouldThrow_WhenNoProducerCanBeCreatedForConsumer()
    {
        TestTestingHelper testingHelper = CreateTestingHelper(
            services => services.AddSingleton<IConsumerCollection>(new ConsumerCollection { CreateConsumer("consumer", "topic1", null) }));

        InvalidOperationException exception = Should.Throw<InvalidOperationException>(() => testingHelper.GetProducerForEndpoint("topic2"));

        exception.Message.ShouldBe("No producer and no consumer found for endpoint 'topic2'.");
    }

    [Fact]
    public void GetProducerForEndpoint_ShouldThrowWithoutGettingProducerForConsumer_WhenNoConsumerIsRegistered()
    {
        bool isProducerForConsumerRequested = false;
        TestTestingHelper testingHelper = CreateTestingHelper(
            services => services.AddSingleton<IProducerCollection>(new TestProducerCollection { CreateProducer("topic1") }));
        testingHelper.ProducerForConsumerFactory = (_, _) =>
        {
            isProducerForConsumerRequested = true;
            return Substitute.For<IProducer>();
        };

        InvalidOperationException exception = Should.Throw<InvalidOperationException>(() => testingHelper.GetProducerForEndpoint("topic2"));

        exception.Message.ShouldBe("No producer and no consumer found for endpoint 'topic2'.");
        isProducerForConsumerRequested.ShouldBeFalse();
    }
}
