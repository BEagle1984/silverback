// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Headers;
using Silverback.Messaging.Messages;
using Silverback.Tests.Types;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Headers;

public class CustomHeadersMapperConsumerBehaviorTests
{
    [Fact]
    public async Task HandleAsync_ShouldRevertMappings()
    {
        CustomHeadersMappings mappings = new();
        mappings.Add(DefaultMessageHeaders.MessageType, "custom-type");
        RawInboundEnvelope envelope = CreateEnvelope(new MessageHeader("custom-type", "type1"));

        IRawInboundEnvelope? result = await HandleAsync(new CustomHeadersMapperConsumerBehavior(mappings), envelope);

        result.ShouldNotBeNull();
        result.Headers.ShouldBe([new MessageHeader(DefaultMessageHeaders.MessageType, "type1")]);
    }

    [Fact]
    public async Task HandleAsync_ShouldNotRevertMappings_WhenMappingsAreEmpty()
    {
        ICustomHeadersMappings mappings = Substitute.For<ICustomHeadersMappings>();
        RawInboundEnvelope envelope = CreateEnvelope(new MessageHeader("custom-type", "type1"));

        IRawInboundEnvelope? result = await HandleAsync(new CustomHeadersMapperConsumerBehavior(mappings), envelope);

        result.ShouldNotBeNull();
        result.Headers.ShouldBe([new MessageHeader("custom-type", "type1")]);
        mappings.DidNotReceive().Revert(Arg.Any<MessageHeaderCollection>());
    }

    [Fact]
    public async Task HandleAsync_ShouldCallNext_WhenMappingsAreNull()
    {
        RawInboundEnvelope envelope = CreateEnvelope(new MessageHeader("custom-type", "type1"));

        IRawInboundEnvelope? result = await HandleAsync(new CustomHeadersMapperConsumerBehavior(null), envelope);

        result.ShouldNotBeNull();
        result.Headers.ShouldBe([new MessageHeader("custom-type", "type1")]);
    }

    private static RawInboundEnvelope CreateEnvelope(params MessageHeader[] headers) =>
        new(
            Stream.Null,
            headers,
            TestConsumerEndpoint.GetDefault(),
            Substitute.For<IConsumer>(),
            new TestOffset());

    private static async Task<IRawInboundEnvelope?> HandleAsync(CustomHeadersMapperConsumerBehavior behavior, IRawInboundEnvelope envelope)
    {
        IRawInboundEnvelope? result = null;

        await behavior.HandleAsync(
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
