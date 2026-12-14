// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NSubstitute;
using Shouldly;
using Silverback.Messaging;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Serialization;
using Silverback.Tests.Types;
using Silverback.Tests.Types.Domain;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Serialization;

public class DeserializerConsumerBehaviorTests
{
    [Fact]
    public async Task HandleAsync_ShouldDeserializeMessageAndSetTypeHeader()
    {
        InboundEnvelope envelope = new(
            new MemoryStream("{\"Content\":\"the message\"}"u8.ToArray()),
            null,
            CreateEndpoint(new JsonMessageDeserializer<TestEventOne>()),
            Substitute.For<IConsumer>(),
            new TestOffset());

        IInboundEnvelope? result = await HandleAsync(envelope);

        InboundEnvelope<TestEventOne> inboundEnvelope = result.ShouldBeOfType<InboundEnvelope<TestEventOne>>();
        inboundEnvelope.ShouldNotBeSameAs(envelope);
        inboundEnvelope.IsDeserialized.ShouldBeTrue();
        inboundEnvelope.Message.ShouldNotBeNull().Content.ShouldBe("the message");
        inboundEnvelope.Headers.GetValue(DefaultMessageHeaders.MessageType).ShouldBe(typeof(TestEventOne).AssemblyQualifiedName);
    }

    [Fact]
    public async Task HandleAsync_ShouldCreateTombstone_WhenRawMessageIsEmpty()
    {
        InboundEnvelope envelope = new(
            new MemoryStream(),
            null,
            CreateEndpoint(new JsonMessageDeserializer<TestEventOne>()),
            Substitute.For<IConsumer>(),
            new TestOffset());

        IInboundEnvelope? result = await HandleAsync(envelope);

        InboundEnvelope<TestEventOne> inboundEnvelope = result.ShouldBeOfType<InboundEnvelope<TestEventOne>>();
        inboundEnvelope.IsDeserialized.ShouldBeTrue();
        inboundEnvelope.IsTombstone.ShouldBeTrue();
        envelope.IsTombstone.ShouldBeFalse();
    }

    [Fact]
    public async Task HandleAsync_ShouldNotDeserialize_WhenMessageIsAlreadyDeserializedToNull()
    {
        IMessageDeserializer deserializer = Substitute.For<IMessageDeserializer>();
        InboundEnvelope envelope = new(
            null,
            new MemoryStream("{\"Content\":\"other\"}"u8.ToArray()),
            null,
            CreateEndpoint(deserializer),
            Substitute.For<IConsumer>(),
            new TestOffset());

        IInboundEnvelope? result = await HandleAsync(envelope);

        result.ShouldBeSameAs(envelope);
        await deserializer.DidNotReceive().DeserializeAsync(
            Arg.Any<Stream?>(),
            Arg.Any<MessageHeaderCollection>(),
            Arg.Any<ConsumerEndpoint>());
    }

    [Fact]
    public async Task HandleAsync_ShouldNotDeserialize_WhenMessageIsAlreadyDeserialized()
    {
        IMessageDeserializer deserializer = Substitute.For<IMessageDeserializer>();
        InboundEnvelope envelope = new(
            new TestEventOne { Content = "the message" },
            new MemoryStream("{\"Content\":\"other\"}"u8.ToArray()),
            null,
            CreateEndpoint(deserializer),
            Substitute.For<IConsumer>(),
            new TestOffset());

        IInboundEnvelope? result = await HandleAsync(envelope);

        result.ShouldBeSameAs(envelope);
        await deserializer.DidNotReceive().DeserializeAsync(
            Arg.Any<Stream?>(),
            Arg.Any<MessageHeaderCollection>(),
            Arg.Any<ConsumerEndpoint>());
    }

    private static TestConsumerEndpoint CreateEndpoint(IMessageDeserializer deserializer) =>
        new TestConsumerEndpointConfiguration("topic1")
        {
            Deserializer = deserializer
        }.GetDefaultEndpoint();

    private static async Task<IInboundEnvelope?> HandleAsync(IInboundEnvelope envelope)
    {
        IInboundEnvelope? result = null;

        await new DeserializerConsumerBehavior().HandleAsync(
            ConsumerPipelineContextHelper.CreateSubstitute(envelope, Substitute.For<IServiceProvider>()),
            (context, _) =>
            {
                result = context.Envelope;
                return default;
            },
            CancellationToken.None);

        return result;
    }
}
