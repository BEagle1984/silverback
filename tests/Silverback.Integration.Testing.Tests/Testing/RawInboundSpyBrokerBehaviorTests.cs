// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Messages;
using Silverback.Testing;
using Silverback.Tests.Types;
using Xunit;

namespace Silverback.Tests.Integration.Testing.Testing;

public class RawInboundSpyBrokerBehaviorTests
{
    [Fact]
    public void SortIndex_ShouldBeFirst()
    {
        RawInboundSpyBrokerBehavior behavior = new(new IntegrationSpy());

        behavior.SortIndex.ShouldBe(int.MinValue);
    }

    [Fact]
    public async Task HandleAsync_ShouldAddRawInboundEnvelopeAndCallNext()
    {
        IntegrationSpy spy = new();
        RawInboundSpyBrokerBehavior behavior = new(spy);
        RawInboundEnvelope envelope = new(
            Stream.Null,
            null,
            TestConsumerEndpoint.GetDefault(),
            Substitute.For<IConsumer>(),
            new TestOffset());
        ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(envelope);
        ConsumerPipelineContext? nextContext = null;

        await behavior.HandleAsync(
            context,
            (pipelineContext, _) =>
            {
                nextContext = pipelineContext;
                return ValueTask.CompletedTask;
            },
            CancellationToken.None);

        spy.RawInboundEnvelopes.ShouldBe([envelope]);
        spy.InboundEnvelopes.ShouldBeEmpty();
        nextContext.ShouldBeSameAs(context);
    }

    [Fact]
    public async Task HandleAsync_ShouldAddDeserializedEnvelope()
    {
        IntegrationSpy spy = new();
        RawInboundSpyBrokerBehavior behavior = new(spy);
        InboundEnvelope envelope = new(
            Stream.Null,
            null,
            TestConsumerEndpoint.GetDefault(),
            Substitute.For<IConsumer>(),
            new TestOffset());
        ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(envelope);

        await behavior.HandleAsync(context, (_, _) => ValueTask.CompletedTask, CancellationToken.None);

        spy.RawInboundEnvelopes.ShouldBe([envelope]);
        spy.InboundEnvelopes.ShouldBeEmpty();
    }
}
