// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.IO;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Messages;
using Silverback.Tests.Types;
using Silverback.Tests.Types.Domain;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Messages;

public class InboundEnvelopeTests
{
    [Fact]
    public void MessageType_ShouldReturnType_WhenMessageIsNotNull()
    {
        InboundEnvelope envelope = new(
            new TestEventOne(),
            null,
            null,
            TestConsumerEndpoint.GetDefault(),
            Substitute.For<IConsumer>(),
            new TestOffset("a", "b"));

        envelope.MessageType.ShouldBe(typeof(TestEventOne));
    }

    [Fact]
    public void MessageType_ShouldReturnObject_WhenMessageIsNull()
    {
        InboundEnvelope envelope = new(
            null,
            null,
            null,
            TestConsumerEndpoint.GetDefault(),
            Substitute.For<IConsumer>(),
            new TestOffset("a", "b"));

        envelope.MessageType.ShouldBe(typeof(object));
    }

    [Fact]
    public void MessageType_ShouldReturnGenericArgumentType_WhenMessageNullAndGenericArgumentProvided()
    {
        InboundEnvelope<TestEventOne> envelope = new(
            null,
            null,
            null,
            TestConsumerEndpoint.GetDefault(),
            Substitute.For<IConsumer>(),
            new TestOffset("a", "b"));

        envelope.MessageType.ShouldBe(typeof(TestEventOne));
    }

    [Fact]
    public void IsDeserializedAndIsTombstone_ShouldReturnExpectedValues_WhenNotDeserialized()
    {
        InboundEnvelope envelope = CreateNotDeserializedEnvelope(new MemoryStream([0x1]));

        envelope.IsDeserialized.ShouldBeFalse();
        envelope.IsTombstone.ShouldBeFalse();
    }

    [Fact]
    public void IsDeserializedAndIsTombstone_ShouldReturnExpectedValues_WhenNotDeserializedAndRawMessageIsEmpty()
    {
        InboundEnvelope envelope = CreateNotDeserializedEnvelope(new MemoryStream());

        envelope.IsDeserialized.ShouldBeFalse();
        envelope.IsTombstone.ShouldBeFalse();
    }

    [Fact]
    public void IsDeserializedAndIsTombstone_ShouldReturnExpectedValues_WhenNotDeserializedAndRawMessageIsNull()
    {
        InboundEnvelope envelope = CreateNotDeserializedEnvelope(null);

        envelope.IsDeserialized.ShouldBeFalse();
        envelope.IsTombstone.ShouldBeTrue();
    }

    [Fact]
    public void IsDeserializedAndIsTombstone_ShouldReturnExpectedValues_WhenDeserialized()
    {
        InboundEnvelope envelope = new(CreateNotDeserializedEnvelope(null), new TestEventOne());

        envelope.IsDeserialized.ShouldBeTrue();
        envelope.IsTombstone.ShouldBeFalse();
    }

    [Fact]
    public void IsDeserializedAndIsTombstone_ShouldReturnExpectedValues_WhenDeserializedToNull()
    {
        InboundEnvelope envelope = new(CreateNotDeserializedEnvelope(new MemoryStream()), null);

        envelope.IsDeserialized.ShouldBeTrue();
        envelope.IsTombstone.ShouldBeTrue();
    }

    [Fact]
    public void IsDeserializedAndIsTombstone_ShouldReturnExpectedValues_WhenDeserializedToTombstone()
    {
        InboundEnvelope envelope = new(CreateNotDeserializedEnvelope(null), new Tombstone("42"));

        envelope.IsDeserialized.ShouldBeTrue();
        envelope.IsTombstone.ShouldBeTrue();
    }

    [Fact]
    public void IsDeserializedAndIsTombstone_ShouldReturnExpectedValues_WhenGenericArgumentProvidedAndMessageIsNull()
    {
        InboundEnvelope<TestEventOne> envelope = new(CreateNotDeserializedEnvelope(new MemoryStream()), null);

        envelope.IsDeserialized.ShouldBeTrue();
        envelope.IsTombstone.ShouldBeTrue();
    }

    [Fact]
    public void CloneReplacingRawMessage_ShouldClone()
    {
        InboundEnvelope envelope = new(
            new MemoryStream(),
            [new MessageHeader("one", "1")],
            TestConsumerEndpoint.GetDefault(),
            Substitute.For<IConsumer>(),
            new TestOffset("a", "b"));
        MemoryStream newRawMessage = new();

        IInboundEnvelope newEnvelope = envelope.CloneReplacingRawMessage(newRawMessage);

        newEnvelope.ShouldNotBeSameAs(envelope);
        newEnvelope.RawMessage.ShouldBeSameAs(newRawMessage);
        newEnvelope.Headers.ShouldBe(envelope.Headers);
        newEnvelope.Headers.ShouldNotBeSameAs(envelope.Headers);
        newEnvelope.Endpoint.ShouldBeSameAs(envelope.Endpoint);
        newEnvelope.Consumer.ShouldBeSameAs(envelope.Consumer);
        newEnvelope.BrokerMessageIdentifier.ShouldBeSameAs(envelope.BrokerMessageIdentifier);
    }

    [Fact]
    public void CloneReplacingRawMessage_ShouldDetermineTombstoneFromNewRawMessage_WhenNotDeserialized()
    {
        InboundEnvelope envelope = CreateNotDeserializedEnvelope(new MemoryStream([0x1]));

        IInboundEnvelope tombstoneEnvelope = envelope.CloneReplacingRawMessage(null);
        IInboundEnvelope newEnvelope = tombstoneEnvelope.CloneReplacingRawMessage(new MemoryStream([0x2]));

        tombstoneEnvelope.IsDeserialized.ShouldBeFalse();
        tombstoneEnvelope.IsTombstone.ShouldBeTrue();
        newEnvelope.IsDeserialized.ShouldBeFalse();
        newEnvelope.IsTombstone.ShouldBeFalse();
    }

    [Fact]
    public void CloneReplacingRawMessage_ShouldPreserveMessage_WhenDeserialized()
    {
        TestEventOne message = new();
        InboundEnvelope<TestEventOne> envelope = new(CreateNotDeserializedEnvelope(new MemoryStream([0x1])), message);

        IInboundEnvelope newEnvelope = envelope.CloneReplacingRawMessage(null);

        newEnvelope.ShouldBeOfType<InboundEnvelope<TestEventOne>>().Message.ShouldBeSameAs(message);
        newEnvelope.IsDeserialized.ShouldBeTrue();
        newEnvelope.IsTombstone.ShouldBeFalse();
    }

    [Fact]
    public void CloneReplacingRawMessage_ShouldPreserveNullMessage_WhenDeserializedToNull()
    {
        InboundEnvelope envelope = new(CreateNotDeserializedEnvelope(null), null);

        IInboundEnvelope newEnvelope = envelope.CloneReplacingRawMessage(new MemoryStream([0x1]));

        newEnvelope.Message.ShouldBeNull();
        newEnvelope.IsDeserialized.ShouldBeTrue();
        newEnvelope.IsTombstone.ShouldBeTrue();
    }

    private static InboundEnvelope CreateNotDeserializedEnvelope(Stream? rawMessage) =>
        new(
            rawMessage,
            null,
            TestConsumerEndpoint.GetDefault(),
            Substitute.For<IConsumer>(),
            new TestOffset("a", "b"));
}
