// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Diagnostics;
using System.IO;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Diagnostics;
using Silverback.Messaging.Messages;
using Silverback.Tests.Types;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Diagnostics;

public class NullBrokerActivityEnricherTests
{
    [Fact]
    public void EnrichOutboundActivity_ShouldNotChangeActivity()
    {
        Activity activity = new("test");
        OutboundEnvelope envelope = new(null, null, TestProducerEndpointConfiguration.GetDefault(), Substitute.For<IProducer>());

        NullBrokerActivityEnricher.Instance.EnrichOutboundActivity(activity, envelope);

        activity.Tags.ShouldBeEmpty();
        activity.Baggage.ShouldBeEmpty();
    }

    [Fact]
    public void EnrichInboundActivity_ShouldNotChangeActivity()
    {
        Activity activity = new("test");
        RawInboundEnvelope envelope = new(
            Stream.Null,
            null,
            TestConsumerEndpoint.GetDefault(),
            Substitute.For<IConsumer>(),
            new TestOffset("a", "42"));

        NullBrokerActivityEnricher.Instance.EnrichInboundActivity(activity, envelope);

        activity.Tags.ShouldBeEmpty();
        activity.Baggage.ShouldBeEmpty();
    }
}
