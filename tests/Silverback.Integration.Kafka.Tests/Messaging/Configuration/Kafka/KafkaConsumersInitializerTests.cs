// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Configuration.Kafka;
using Silverback.Messaging.Sequences;
using Silverback.Tests.Logging;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Messaging.Configuration.Kafka;

public class KafkaConsumersInitializerTests
{
    [Fact]
    public async Task Initialize_ShouldCreateClientAndConsumer()
    {
        IServiceProvider serviceProvider = GetServiceProvider(_ =>
        {
        });

        await serviceProvider.GetRequiredService<BrokerClientsBootstrapper>().InitializeAllAsync();

        IBrokerClient client = serviceProvider.GetRequiredService<BrokerClientCollection>().ShouldHaveSingleItem();
        KafkaConsumer consumer = serviceProvider.GetRequiredService<ConsumerCollection>()["consumer1"].ShouldBeOfType<KafkaConsumer>();
        consumer.Client.ShouldBeSameAs(client);
    }

    [Fact]
    public async Task Initialize_ShouldThrowNamingClientAndEndpoints_WhenConfigurationIsNotValid()
    {
        IServiceProvider serviceProvider = GetServiceProvider(consumer => consumer
            .Consume("friendly", endpoint => endpoint.ConsumeFrom("topic2"))
            .LimitBackpressure(0));

        BrokerConfigurationException exception = await Should.ThrowAsync<BrokerConfigurationException>(async () =>
            await serviceProvider.GetRequiredService<BrokerClientsBootstrapper>().InitializeAllAsync());

        exception.Message.ShouldBe(
            "Invalid configuration for client 'consumer1' (endpoints: topic1, friendly (topic2)). " +
            "BackpressureLimit must be greater than or equal to 1.");
    }

    [Theory]
    [InlineData("batch")]
    [InlineData("streaming")]
    [InlineData("partitions processed together")]
    [InlineData("other custom reader")]
    public async Task Initialize_ShouldThrow_WhenCustomSequenceReaderHandlesRawMessagesAndChunksAreBuffered(string scenario)
    {
        IServiceProvider serviceProvider = GetServiceProvider(
            consumer =>
            {
                if (scenario == "partitions processed together")
                    consumer.ProcessAllPartitionsTogether();

                // A single endpoint is enough
                consumer.Consume(endpoint =>
                {
                    endpoint.ConsumeFrom("topic2");

                    if (scenario == "batch")
                        endpoint.EnableBatchProcessing(10);
                    else if (scenario == "streaming")
                        endpoint.AllowStreaming();
                });
            },
            scenario == "other custom reader" ? [CreateSequenceReader(false), CreateSequenceReader(true)] : [CreateSequenceReader(true)]);

        BrokerConfigurationException exception = await Should.ThrowAsync<BrokerConfigurationException>(async () =>
            await serviceProvider.GetRequiredService<BrokerClientsBootstrapper>().InitializeAllAsync());

        exception.Message.ShouldContain("handles the raw messages, which is supported only by the consumers that process each partition");
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Initialize_ShouldNotThrow_WhenCustomSequenceReaderIsSupported(bool handlesRawMessages, bool isBatch)
    {
        IServiceProvider serviceProvider = GetServiceProvider(
            consumer => consumer.Consume(endpoint =>
            {
                endpoint.ConsumeFrom("topic2");

                if (isBatch)
                    endpoint.EnableBatchProcessing(10);
            }),
            CreateSequenceReader(handlesRawMessages));

        await serviceProvider.GetRequiredService<BrokerClientsBootstrapper>().InitializeAllAsync();

        serviceProvider.GetRequiredService<ConsumerCollection>().ShouldHaveSingleItem();
    }

    private static ISequenceReader CreateSequenceReader(bool handlesRawMessages)
    {
        ISequenceReader sequenceReader = Substitute.For<ISequenceReader>();
        sequenceReader.HandlesRawMessages.Returns(handlesRawMessages);
        return sequenceReader;
    }

    private static IServiceProvider GetServiceProvider(
        Action<KafkaConsumerConfigurationBuilder> configureConsumer,
        params ISequenceReader[] sequenceReaders) =>
        ServiceProviderHelper.GetScopedServiceProvider(services =>
        {
            services
                .AddFakeLogger()
                .AddSilverback()
                .WithConnectionToMessageBroker(options => options.AddKafka())
                .AddKafkaClients(clients => clients
                    .WithBootstrapServers("PLAINTEXT://tests")
                    .AddConsumer(
                        "consumer1",
                        consumer =>
                        {
                            consumer.WithGroupId("group1").Consume(endpoint => endpoint.ConsumeFrom("topic1"));
                            configureConsumer.Invoke(consumer);
                        }));

            foreach (ISequenceReader sequenceReader in sequenceReaders)
            {
                services.AddSingleton(sequenceReader);
            }
        });
}
