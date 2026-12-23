// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MQTTnet;
using NSubstitute;
using Shouldly;
using Silverback.Collections;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Messaging.Broker.Mqtt;
using Silverback.Messaging.Configuration.Mqtt;
using Silverback.Messaging.Consuming;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Sequences;
using Silverback.Messaging.Sequences.Batch;
using Silverback.Tests.Integration.Mqtt.TestTypes;
using Silverback.Tests.Types;
using Xunit;

namespace Silverback.Tests.Integration.Mqtt.Messaging.Consuming;

public class MqttBatchChunkingGuardConsumerBehaviorTests
{
    private static readonly MessageHeader[] ChunkHeaders =
    [
        new(DefaultMessageHeaders.ChunkIndex, "1"),
        new(DefaultMessageHeaders.ChunksCount, "3")
    ];

    [Fact]
    public void SortIndex_ShouldBeBeforeRawSequencer()
    {
        MqttBatchChunkingGuardConsumerBehavior behavior = new();

        behavior.SortIndex.ShouldBeLessThan(BrokerBehaviorsSortIndexes.Consumer.RawSequencer);
        behavior.SortIndex.ShouldBeGreaterThan(BrokerBehaviorsSortIndexes.Consumer.TransactionHandler);
    }

    [Fact]
    public async Task HandleAsync_ShouldCallNext_WhenConsumerIsNotMqttConsumer()
    {
        IConsumer consumer = Substitute.For<IConsumer>();
        ConsumerPipelineContext context = CreateContext(consumer, ChunkHeaders);
        bool isNextCalled = false;

        await new MqttBatchChunkingGuardConsumerBehavior().HandleAsync(
            context,
            (_, _) =>
            {
                isNextCalled = true;

                return ValueTask.CompletedTask;
            },
            CancellationToken.None);

        isNextCalled.ShouldBeTrue();
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    public async Task HandleAsync_ShouldCallNext_WhenConsumingWithoutBatchOrMessageIsNotChunked(int? batchSize, bool isChunked)
    {
        await using MqttClientWrapper client = CreateClient();
        using MqttConsumer consumer = CreateConsumer(client, batchSize);
        ConsumerPipelineContext context = CreateContext(consumer, isChunked ? ChunkHeaders : []);
        bool isNextCalled = false;

        await new MqttBatchChunkingGuardConsumerBehavior().HandleAsync(
            context,
            (_, _) =>
            {
                isNextCalled = true;

                return ValueTask.CompletedTask;
            },
            CancellationToken.None);

        isNextCalled.ShouldBeTrue();
    }

    [Fact]
    public async Task HandleAsync_ShouldThrowWithoutCallingNext_WhenConsumingChunkedMessageWithBatch()
    {
        await using MqttClientWrapper client = CreateClient();
        using MqttConsumer consumer = CreateConsumer(client, 2);
        ConsumerPipelineContext context = CreateContext(consumer, ChunkHeaders);
        bool isNextCalled = false;

        Func<Task> act = async () => await new MqttBatchChunkingGuardConsumerBehavior().HandleAsync(
            context,
            (_, _) =>
            {
                isNextCalled = true;

                return ValueTask.CompletedTask;
            },
            CancellationToken.None);

        SequenceException exception = await act.ShouldThrowAsync<SequenceException>();
        exception.Message.ShouldBe(
            "Chunked messages can't be consumed with batch processing over MQTT. " +
            "Consume them with a client without batch processing, or disable chunking in the producer.");
        isNextCalled.ShouldBeFalse();
    }

    private static ConsumerPipelineContext CreateContext(IConsumer consumer, MessageHeader[] headers) =>
        ConsumerPipelineContextHelper.CreateSubstitute(
            new InboundEnvelope(
                Stream.Null,
                headers,
                TestConsumerEndpoint.GetDefault(),
                consumer,
                new TestOffset()),
            consumer: consumer);

    private static MqttClientWrapper CreateClient() =>
        new(
            "guard-client",
            Substitute.For<IMqttClient>(),
            new MqttClientConfiguration
            {
                ClientId = "guard-client",
                Channel = new MqttClientTcpConfiguration { RemoteEndpoint = new DnsEndPoint("test-broker", 1234) }
            },
            Substitute.For<IBrokerClientCallbacksInvoker>(),
            TimeProvider.System,
            Substitute.For<ISilverbackLogger>());

    private static MqttConsumer CreateConsumer(MqttClientWrapper client, int? batchSize) =>
        new(
            "guard-consumer",
            client,
            new MqttClientConfiguration
            {
                ConsumerEndpoints = new ValueReadOnlyCollection<MqttConsumerEndpointConfiguration>(
                [
                    new MqttConsumerEndpointConfiguration
                    {
                        Topics = new ValueReadOnlyCollection<string>(["topic1"]),
                        Batch = batchSize == null ? null : new BatchSettings { Size = batchSize.Value }
                    }
                ])
            },
            Substitute.For<IBrokerBehaviorsProvider<IConsumerBehavior>>(),
            MqttServiceProviderHelper.GetSubstitute(),
            Substitute.For<ISilverbackLogger<MqttConsumer>>());
}
