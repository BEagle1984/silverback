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
using Silverback.Tests.Types.Domain;
using Xunit;

namespace Silverback.Tests.Integration.Testing.Testing;

public class InboundSpyBrokerBehaviorTests
{
    [Fact]
    public void SortIndex_ShouldBeRightBeforeSequencer()
    {
        InboundSpyBrokerBehavior behavior = new(new IntegrationSpy());

        behavior.SortIndex.ShouldBe(BrokerBehaviorsSortIndexes.Consumer.Sequencer - 1);
    }

    [Fact]
    public async Task HandleAsync_ShouldAddInboundEnvelopeAndCallNext()
    {
        IntegrationSpy spy = new();
        InboundSpyBrokerBehavior behavior = new(spy);
        InboundEnvelope envelope = new(CreateInboundEnvelope(), new TestEventOne());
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

        spy.InboundEnvelopes.ShouldBe([envelope]);
        nextContext.ShouldBeSameAs(context);
    }

    [Fact]
    public async Task HandleAsync_ShouldAddInboundEnvelope_WhenMessageIsDeserializedToNull()
    {
        IntegrationSpy spy = new();
        InboundSpyBrokerBehavior behavior = new(spy);
        InboundEnvelope envelope = new(CreateInboundEnvelope(), null);
        ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(envelope);

        await behavior.HandleAsync(context, (_, _) => ValueTask.CompletedTask, CancellationToken.None);

        spy.InboundEnvelopes.ShouldBe([envelope]);
    }

    [Fact]
    public async Task HandleAsync_ShouldAddCustomInboundEnvelope()
    {
        IntegrationSpy spy = new();
        InboundSpyBrokerBehavior behavior = new(spy);
        IInboundEnvelope envelope = Substitute.For<IInboundEnvelope>();
        envelope.IsDeserialized.Returns(true);
        ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(envelope);

        await behavior.HandleAsync(context, (_, _) => ValueTask.CompletedTask, CancellationToken.None);

        spy.InboundEnvelopes.ShouldBe([envelope]);
    }

    [Fact]
    public async Task HandleAsync_ShouldSkipFilteredEnvelopeAndCallNext()
    {
        IntegrationSpy spy = new();
        InboundSpyBrokerBehavior behavior = new(spy);
        InboundEnvelope envelope = new(CreateInboundEnvelope(), new TestEventOne())
        {
            IsFiltered = true
        };
        ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(envelope);
        bool isNextCalled = false;

        await behavior.HandleAsync(
            context,
            (_, _) =>
            {
                isNextCalled = true;
                return ValueTask.CompletedTask;
            },
            CancellationToken.None);

        spy.InboundEnvelopes.ShouldBeEmpty();
        isNextCalled.ShouldBeTrue();
    }

    [Fact]
    public async Task HandleAsync_ShouldSkipNotDeserializedEnvelopeAndCallNext()
    {
        IntegrationSpy spy = new();
        InboundSpyBrokerBehavior behavior = new(spy);
        ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(CreateInboundEnvelope());
        bool isNextCalled = false;

        await behavior.HandleAsync(
            context,
            (_, _) =>
            {
                isNextCalled = true;
                return ValueTask.CompletedTask;
            },
            CancellationToken.None);

        spy.InboundEnvelopes.ShouldBeEmpty();
        isNextCalled.ShouldBeTrue();
    }

    private static InboundEnvelope CreateInboundEnvelope() =>
        new(
            Stream.Null,
            null,
            TestConsumerEndpoint.GetDefault(),
            Substitute.For<IConsumer>(),
            new TestOffset());
}
