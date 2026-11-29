// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Producing.Enrichers;
using Silverback.Tests.Types;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Producing.Enrichers;

public class BrokerOutboundMessageEnrichersFactoryTests
{
    [Fact]
    public void GetMovePolicyEnricher_ShouldReturnEnricherRegisteredForEndpointType()
    {
        IMovePolicyMessageEnricher<TestProducerEndpoint> enricher = Substitute.For<IMovePolicyMessageEnricher<TestProducerEndpoint>>();
        IServiceProvider serviceProvider = ServiceProviderHelper.GetServiceProvider(services => services.AddSingleton(enricher));
        BrokerOutboundMessageEnrichersFactory factory = new(serviceProvider);

        IMovePolicyMessageEnricher result = factory.GetMovePolicyEnricher(TestProducerEndpoint.GetDefault());

        result.ShouldBeSameAs(enricher);
    }

    [Fact]
    public void GetMovePolicyEnricher_ShouldReturnNoOpEnricher_WhenNoEnricherIsRegisteredForEndpointType()
    {
        IMovePolicyMessageEnricher<TestProducerEndpoint> enricher = Substitute.For<IMovePolicyMessageEnricher<TestProducerEndpoint>>();
        IServiceProvider serviceProvider = ServiceProviderHelper.GetServiceProvider(services => services.AddSingleton(enricher));
        BrokerOutboundMessageEnrichersFactory factory = new(serviceProvider);
        IOutboundEnvelope outboundEnvelope = Substitute.For<IOutboundEnvelope>();

        IMovePolicyMessageEnricher result = factory.GetMovePolicyEnricher(TestConsumerEndpoint.GetDefault());

        result.ShouldNotBeSameAs(enricher);
        result.Enrich(Substitute.For<IRawInboundEnvelope>(), outboundEnvelope, new InvalidOperationException("test"));
        outboundEnvelope.ReceivedCalls().ShouldBeEmpty();
    }
}
