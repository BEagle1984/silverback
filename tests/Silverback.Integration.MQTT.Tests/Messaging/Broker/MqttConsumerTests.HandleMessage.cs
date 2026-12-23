// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Threading.Tasks;
using MQTTnet;
using MQTTnet.Formatter;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Mqtt;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Sequences;
using Silverback.Messaging.Sequences.Chunking;
using Xunit;
using MqttUserProperty = MQTTnet.Packets.MqttUserProperty;

namespace Silverback.Tests.Integration.Mqtt.Messaging.Broker;

public partial class MqttConsumerTests
{
    [Fact]
    public async Task HandleMessageAsync_ShouldMapUserPropertiesAndResponseHeaders()
    {
        await using UnconnectedConsumerHarness harness = new(MqttProtocolVersion.V500);
        ConsumedApplicationMessage message = harness.CreateMessage(
            new MqttApplicationMessage
            {
                Topic = "topic",
                UserProperties = [CreateUserProperty("one", "1"), CreateUserProperty("two", "2")],
                ResponseTopic = "response-topic",
                CorrelationData = [1, 2, 3]
            });

        await harness.Consumer.HandleMessageAsync(message, Substitute.For<ISequenceStore>());

        harness.Behavior.Headers.ShouldBe(
        [
            new MessageHeader("one", "1"),
            new MessageHeader("two", "2"),
            new MessageHeader(DefaultMessageHeaders.MessageKey, message.Id),
            new MessageHeader(MqttMessageHeaders.ResponseTopic, "response-topic"),
            new MessageHeader(MqttMessageHeaders.CorrelationData, "AQID")
        ]);
        harness.Behavior.Identifier.ShouldBe(new MqttMessageIdentifier("unconnected-test", message.Id));
    }

    [Fact]
    public async Task HandleMessageAsync_ShouldNotOverwriteHeadersSetByUserProperties()
    {
        await using UnconnectedConsumerHarness harness = new(MqttProtocolVersion.V500);
        ConsumedApplicationMessage message = harness.CreateMessage(
            new MqttApplicationMessage
            {
                Topic = "topic",
                UserProperties =
                [
                    CreateUserProperty(DefaultMessageHeaders.MessageKey, "key"),
                    CreateUserProperty(MqttMessageHeaders.ResponseTopic, "custom-topic"),
                    CreateUserProperty(MqttMessageHeaders.CorrelationData, "custom-data")
                ],
                ResponseTopic = "response-topic",
                CorrelationData = [1, 2, 3]
            });

        await harness.Consumer.HandleMessageAsync(message, Substitute.For<ISequenceStore>());

        harness.Behavior.Headers.ShouldBe(
        [
            new MessageHeader(DefaultMessageHeaders.MessageKey, "key"),
            new MessageHeader(MqttMessageHeaders.ResponseTopic, "custom-topic"),
            new MessageHeader(MqttMessageHeaders.CorrelationData, "custom-data")
        ]);
    }

    [Fact]
    public async Task HandleMessageAsync_ShouldUseChunkMessageIdAsMessageKey()
    {
        await using UnconnectedConsumerHarness harness = new(MqttProtocolVersion.V500);
        ConsumedApplicationMessage message = harness.CreateMessage(
            new MqttApplicationMessage
            {
                Topic = "topic",
                UserProperties = [CreateUserProperty(MqttMessageHeaders.ChunkMessageId, "chunked-message")]
            });

        await harness.Consumer.HandleMessageAsync(message, Substitute.For<ISequenceStore>());

        harness.Behavior.Headers.ShouldBe(
        [
            new MessageHeader(MqttMessageHeaders.ChunkMessageId, "chunked-message"),
            new MessageHeader(DefaultMessageHeaders.MessageKey, "chunked-message")
        ]);
    }

    [Theory]
    [InlineData(MqttProtocolVersion.V500, false)]
    [InlineData(MqttProtocolVersion.V311, true)]
    [InlineData(MqttProtocolVersion.V310, true)]
    public async Task HandleMessageAsync_ShouldSetMessageKeyOnly_WhenNoHeadersAreReceived(
        MqttProtocolVersion protocolVersion,
        bool hasUserProperties)
    {
        await using UnconnectedConsumerHarness harness = new(protocolVersion);
        ConsumedApplicationMessage message = harness.CreateMessage(
            new MqttApplicationMessage
            {
                Topic = "topic",
                UserProperties = hasUserProperties ? [CreateUserProperty("one", "1")] : null
            });

        await harness.Consumer.HandleMessageAsync(message, Substitute.For<ISequenceStore>());

        harness.Behavior.Headers.ShouldBe([new MessageHeader(DefaultMessageHeaders.MessageKey, message.Id)]);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Invoked by the processing, before the harness is disposed")]
    public async Task TryMarkTracked_ShouldMarkMessageBeingProcessed()
    {
        await using UnconnectedConsumerHarness harness = new(MqttProtocolVersion.V500);
        ConsumedApplicationMessage message = harness.CreateMessage(new MqttApplicationMessage { Topic = "topic" });
        bool? isMarked = null;
        bool? isMarkedWithOtherClientId = null;
        harness.Behavior.OnHandle = context =>
        {
            MqttMessageIdentifier identifier = (MqttMessageIdentifier)context.Envelope.BrokerMessageIdentifier;
            isMarkedWithOtherClientId = harness.Consumer.TryMarkTracked(new MqttMessageIdentifier("other-client", identifier.MessageId));
            isMarked = harness.Consumer.TryMarkTracked(identifier);
        };

        await harness.Consumer.HandleMessageAsync(message, Substitute.For<ISequenceStore>());

        isMarkedWithOtherClientId.ShouldBe(false);
        isMarked.ShouldBe(true);
        message.IsTracked.ShouldBeTrue();
    }

    [Fact]
    public async Task TryMarkTracked_ShouldReturnFalse_WhenMessageIsNotBeingProcessed()
    {
        await using UnconnectedConsumerHarness harness = new(MqttProtocolVersion.V500);

        bool isMarked = harness.Consumer.TryMarkTracked(new MqttMessageIdentifier("unconnected-test", "unknown"));

        isMarked.ShouldBeFalse();
    }

    [Fact]
    public async Task AlwaysBuffersChunks_ShouldBeTrue()
    {
        await using UnconnectedConsumerHarness harness = new(MqttProtocolVersion.V500);

        ((IChunkAssemblingConsumer)harness.Consumer).AlwaysBuffersChunks.ShouldBeTrue();
    }

    [Theory]
    [InlineData("chunk-message-id", "message-key", "chunk-message-id")]
    [InlineData("chunk-message-id", null, "chunk-message-id")]
    [InlineData(null, "message-key", "message-key")]
    [InlineData(null, null, null)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Invoked by the processing, before the harness is disposed")]
    public async Task GetChunkedMessageKey_ShouldReturnTopicAndKeyAsReceived(
        string? chunkMessageId,
        string? messageKey,
        string? expectedKey)
    {
        await using UnconnectedConsumerHarness harness = new(MqttProtocolVersion.V500);
        List<MqttUserProperty> userProperties = [];

        if (chunkMessageId != null)
            userProperties.Add(CreateUserProperty(MqttMessageHeaders.ChunkMessageId, chunkMessageId));

        if (messageKey != null)
            userProperties.Add(CreateUserProperty(DefaultMessageHeaders.MessageKey, messageKey));

        ConsumedApplicationMessage message = harness.CreateMessage(
            new MqttApplicationMessage
            {
                Topic = "topic",
                UserProperties = userProperties
            });
        ChunkedMessageKey? key = null;
        harness.Behavior.OnHandle = context => key = ((IChunkAssemblingConsumer)harness.Consumer).GetChunkedMessageKey(context.Envelope);

        await harness.Consumer.HandleMessageAsync(message, Substitute.For<ISequenceStore>());

        // Without any key, the one generated by the consumer isn't shared by the other chunks
        key.ShouldBe(expectedKey == null ? null : new ChunkedMessageKey("topic", expectedKey));
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Invoked by the processing, before the harness is disposed")]
    public async Task GroupChunks_ShouldIgnoreMessagesNotBeingProcessed()
    {
        await using UnconnectedConsumerHarness harness = new(MqttProtocolVersion.V500);
        ConsumedApplicationMessage message = harness.CreateMessage(new MqttApplicationMessage { Topic = "topic" });
        MqttMessageIdentifier unknownIdentifier = new("unconnected-test", "unknown");
        IReadOnlyList<ConsumedApplicationMessage>? chunks = null;
        harness.Behavior.OnHandle = context =>
        {
            IChunkAssemblingConsumer consumer = harness.Consumer;

            // E.g. discarded because the connection was lost
            consumer.GroupChunks([unknownIdentifier]);
            consumer.GroupChunks([unknownIdentifier, context.Envelope.BrokerMessageIdentifier]);
            chunks = message.Chunks;
        };

        await harness.Consumer.HandleMessageAsync(message, Substitute.For<ISequenceStore>());

        chunks.ShouldBe([message]);
    }

    private static MqttUserProperty CreateUserProperty(string name, string value) =>
        new(name, new ReadOnlyMemory<byte>(Encoding.UTF8.GetBytes(value)));
}
