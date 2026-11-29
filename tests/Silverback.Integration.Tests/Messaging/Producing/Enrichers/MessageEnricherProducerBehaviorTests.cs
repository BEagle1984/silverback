// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NSubstitute;
using Shouldly;
using Silverback.Collections;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Producing.Enrichers;
using Silverback.Tests.Types;
using Silverback.Tests.Types.Domain;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Producing.Enrichers;

public class MessageEnricherProducerBehaviorTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task HandleAsync_ShouldInvokeEnrichersBeforeNext()
    {
        List<string> calls = [];
        TestEnricher enricher1 = new("enricher1", calls);
        TestEnricher enricher2 = new("enricher2", calls);
        ProducerPipelineContext context = CreateContext(enricher1, enricher2);

        await new MessageEnricherProducerBehavior().HandleAsync(
            context,
            (_, _) =>
            {
                calls.Add("next");

                return default;
            },
            CancellationToken.None).AsTask().WaitAsync(Timeout);

        calls.ShouldBe(["enricher1", "enricher2", "next"]);
        enricher1.Envelopes.ShouldBe([context.Envelope]);
        enricher2.Envelopes.ShouldBe([context.Envelope]);
    }

    [Fact]
    public async Task HandleAsync_ShouldCallNext_WhenNoEnricherIsConfigured()
    {
        ProducerPipelineContext context = CreateContext();
        bool nextCalled = false;

        await new MessageEnricherProducerBehavior().HandleAsync(
            context,
            (_, _) =>
            {
                nextCalled = true;

                return default;
            },
            CancellationToken.None).AsTask().WaitAsync(Timeout);

        nextCalled.ShouldBeTrue();
    }

    private static ProducerPipelineContext CreateContext(params IOutboundMessageEnricher[] enrichers)
    {
        TestProducerEndpointConfiguration configuration = new("test")
        {
            MessageEnrichers = enrichers.AsValueReadOnlyCollection()
        };
        IProducer producer = Substitute.For<IProducer>();
        producer.EndpointConfiguration.Returns(configuration);
        OutboundEnvelope<TestEventOne> envelope = new(new TestEventOne(), null, configuration, producer);

        return new ProducerPipelineContext(
            envelope,
            producer,
            [],
            (_, _) => ValueTask.CompletedTask,
            Substitute.For<IServiceProvider>());
    }

    private sealed class TestEnricher : IOutboundMessageEnricher
    {
        private readonly string _name;

        private readonly List<string> _calls;

        public TestEnricher(string name, List<string> calls)
        {
            _name = name;
            _calls = calls;
        }

        public List<IOutboundEnvelope> Envelopes { get; } = [];

        public void Enrich(IOutboundEnvelope envelope)
        {
            Envelopes.Add(envelope);
            _calls.Add(_name);
        }
    }
}
