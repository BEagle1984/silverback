// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Threading.Tasks;
using Confluent.Kafka;
using Shouldly;
using Silverback.Messaging.Broker.Kafka;
using Silverback.Messaging.Broker.Kafka.Mocks;
using Silverback.Messaging.Configuration.Kafka;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Testing.Messaging.Broker.Kafka;

public class MockedConfluentProducerBuilderTests
{
    private const string BootstrapServers = "PLAINTEXT://mock";

    private readonly InMemoryTopicCollection _topics = new(new MockedKafkaOptions { DefaultPartitionsCount = 1 }, TimeProvider.System);

    private readonly MockedConfluentProducerBuilder _builder;

    public MockedConfluentProducerBuilderTests()
    {
        _builder = new MockedConfluentProducerBuilder(_topics, new InMemoryTransactionManager(_topics));
    }

    [Fact]
    public void Build_ShouldThrow_WhenConfigurationNotSet() =>
        Should.Throw<InvalidOperationException>(_builder.Build)
            .Message.ShouldBe("SetConfiguration must be called to provide the producer configuration.");

    [Fact]
    public async Task Build_ShouldReturnProducerUsingConfiguration()
    {
        _builder.SetConfiguration(
            new ProducerConfig
            {
                BootstrapServers = BootstrapServers,
                ClientId = "my-client"
            });

        using IProducer<byte[]?, byte[]?> producer = _builder.Build();
        await producer.ProduceAsync("topic", new Message<byte[]?, byte[]?> { Value = [1] });

        producer.Name.ShouldStartWith("my-client.");
        _topics.Get("topic", BootstrapServers).MessagesCount.ShouldBe(1);
    }

    [Fact]
    public void Build_ShouldSetStatisticsHandler()
    {
        Action<IProducer<byte[]?, byte[]?>, string> statisticsHandler = (_, _) => { };

        using IProducer<byte[]?, byte[]?> producer = _builder
            .SetConfiguration(new ProducerConfig { BootstrapServers = BootstrapServers })
            .SetStatisticsHandler(statisticsHandler)
            .Build();

        producer.ShouldBeOfType<MockedConfluentProducer>().StatisticsHandler.ShouldBeSameAs(statisticsHandler);
    }

    [Fact]
    public void SetErrorHandlerAndSetLogHandler_ShouldReturnBuilder()
    {
        _builder.SetErrorHandler((_, _) => { }).ShouldBeSameAs(_builder);
        _builder.SetLogHandler((_, _) => { }).ShouldBeSameAs(_builder);
    }
}
