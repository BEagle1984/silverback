// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Threading;
using System.Threading.Tasks;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Headers;
using Silverback.Messaging.Messages;
using Silverback.Tests.Types;
using Silverback.Tests.Types.Domain;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Headers;

public class CustomHeadersMapperProducerBehaviorTests
{
    [Fact]
    public async Task HandleAsync_ShouldApplyMappings()
    {
        CustomHeadersMappings mappings = new();
        mappings.Add(DefaultMessageHeaders.MessageType, "custom-type");
        OutboundEnvelope envelope = CreateEnvelope(new MessageHeader(DefaultMessageHeaders.MessageType, "type1"));

        IOutboundEnvelope? result = await HandleAsync(new CustomHeadersMapperProducerBehavior(mappings), envelope);

        result.ShouldNotBeNull();
        result.Headers.ShouldBe([new MessageHeader("custom-type", "type1")]);
    }

    [Fact]
    public async Task HandleAsync_ShouldNotApplyMappings_WhenMappingsAreEmpty()
    {
        ICustomHeadersMappings mappings = Substitute.For<ICustomHeadersMappings>();
        OutboundEnvelope envelope = CreateEnvelope(new MessageHeader(DefaultMessageHeaders.MessageType, "type1"));

        IOutboundEnvelope? result = await HandleAsync(new CustomHeadersMapperProducerBehavior(mappings), envelope);

        result.ShouldNotBeNull();
        result.Headers.ShouldBe([new MessageHeader(DefaultMessageHeaders.MessageType, "type1")]);
        mappings.DidNotReceive().Apply(Arg.Any<MessageHeaderCollection>());
    }

    [Fact]
    public async Task HandleAsync_ShouldCallNext_WhenMappingsAreNull()
    {
        OutboundEnvelope envelope = CreateEnvelope(new MessageHeader(DefaultMessageHeaders.MessageType, "type1"));

        IOutboundEnvelope? result = await HandleAsync(new CustomHeadersMapperProducerBehavior(null), envelope);

        result.ShouldNotBeNull();
        result.Headers.ShouldBe([new MessageHeader(DefaultMessageHeaders.MessageType, "type1")]);
    }

    private static OutboundEnvelope CreateEnvelope(params MessageHeader[] headers) =>
        new(
            new TestEventOne(),
            headers,
            TestProducerEndpointConfiguration.GetDefault(),
            Substitute.For<IProducer>());

    private static async Task<IOutboundEnvelope?> HandleAsync(CustomHeadersMapperProducerBehavior behavior, IOutboundEnvelope envelope)
    {
        IOutboundEnvelope? result = null;

        await behavior.HandleAsync(
            new ProducerPipelineContext(
                envelope,
                Substitute.For<IProducer>(),
                [],
                (_, _) => ValueTask.CompletedTask,
                Substitute.For<IServiceProvider>()),
            (context, _) =>
            {
                result = context.Envelope;
                return default;
            },
            CancellationToken.None);

        return result;
    }
}
