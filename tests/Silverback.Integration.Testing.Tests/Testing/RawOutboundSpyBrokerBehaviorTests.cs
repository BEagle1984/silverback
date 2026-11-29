// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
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

public class RawOutboundSpyBrokerBehaviorTests
{
    [Fact]
    public void SortIndex_ShouldBeLast()
    {
        RawOutboundSpyBrokerBehavior behavior = new(new IntegrationSpy());

        behavior.SortIndex.ShouldBe(int.MaxValue);
    }

    [Fact]
    public async Task HandleAsync_ShouldAddRawOutboundEnvelopeAndCallNext()
    {
        IntegrationSpy spy = new();
        RawOutboundSpyBrokerBehavior behavior = new(spy);
        OutboundEnvelope envelope = new(new TestEventOne(), null, TestProducerEndpointConfiguration.GetDefault(), Substitute.For<IProducer>());
        ProducerPipelineContext context = new(
            envelope,
            Substitute.For<IProducer>(),
            [],
            (_, _) => ValueTask.CompletedTask,
            Substitute.For<IServiceProvider>());
        ProducerPipelineContext? nextContext = null;

        await behavior.HandleAsync(
            context,
            (pipelineContext, _) =>
            {
                nextContext = pipelineContext;
                return ValueTask.CompletedTask;
            },
            CancellationToken.None);

        spy.RawOutboundEnvelopes.ShouldBe([envelope]);
        spy.OutboundEnvelopes.ShouldBeEmpty();
        nextContext.ShouldBeSameAs(context);
    }
}
