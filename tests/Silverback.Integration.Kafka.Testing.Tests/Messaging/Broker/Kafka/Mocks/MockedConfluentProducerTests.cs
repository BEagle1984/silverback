// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using Confluent.Kafka;
using Shouldly;
using Silverback.Messaging.Broker.Kafka.Mocks;
using Silverback.Messaging.Configuration.Kafka;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Testing.Messaging.Broker.Kafka.Mocks;

public class MockedConfluentProducerTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The flush waits for the delivery handler")]
    public void Flush_ShouldWaitForDeliveryReports()
    {
        InMemoryTopicCollection topics = new(new MockedKafkaOptions());
        using MockedConfluentProducer producer = new(
            new ProducerConfig { BootstrapServers = "PLAINTEXT://mock" },
            topics,
            new InMemoryTransactionManager(topics));
        using ManualResetEventSlim releaseDeliveryHandler = new();
        DeliveryReport<byte[]?, byte[]?>? deliveryReport = null;

        producer.Produce(
            new TopicPartition("topic", Partition.Any),
            new Message<byte[]?, byte[]?>(),
            report =>
            {
                releaseDeliveryHandler.Wait(Timeout);
                deliveryReport = report;
            });

        producer.Flush(TimeSpan.FromMilliseconds(50)).ShouldBe(1);
        deliveryReport.ShouldBeNull();

        releaseDeliveryHandler.Set();

        producer.Flush(Timeout).ShouldBe(0);
        deliveryReport.ShouldNotBeNull().Status.ShouldBe(PersistenceStatus.Persisted);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The action is invoked before the producer is disposed")]
    public void Produce_ShouldThrow_WhenDeliveryHandlerIsSpecifiedAndDeliveryReportsAreDisabled()
    {
        InMemoryTopicCollection topics = new(new MockedKafkaOptions());
        using MockedConfluentProducer producer = new(
            new ProducerConfig
            {
                BootstrapServers = "PLAINTEXT://mock",
                EnableDeliveryReports = false
            },
            topics,
            new InMemoryTransactionManager(topics));

        Action act = () => producer.Produce(new TopicPartition("topic", Partition.Any), new Message<byte[]?, byte[]?>(), _ => { });

        act.ShouldThrow<InvalidOperationException>();
        topics.Get("topic", "PLAINTEXT://mock").GetAllMessages().ShouldBeEmpty();
    }

    [Fact]
    public void Produce_ShouldProduce_WhenNoDeliveryHandlerIsSpecifiedAndDeliveryReportsAreDisabled()
    {
        InMemoryTopicCollection topics = new(new MockedKafkaOptions());
        using MockedConfluentProducer producer = new(
            new ProducerConfig
            {
                BootstrapServers = "PLAINTEXT://mock",
                EnableDeliveryReports = false
            },
            topics,
            new InMemoryTransactionManager(topics));

        producer.Produce(new TopicPartition("topic", Partition.Any), new Message<byte[]?, byte[]?>());

        topics.Get("topic", "PLAINTEXT://mock").GetAllMessages().ShouldHaveSingleItem();
    }
}
