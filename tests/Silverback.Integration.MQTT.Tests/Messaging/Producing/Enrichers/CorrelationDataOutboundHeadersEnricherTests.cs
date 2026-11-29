// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Linq;
using System.Text;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Configuration.Mqtt;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Producing.Enrichers;
using Silverback.Tests.Types.Domain;
using Xunit;

namespace Silverback.Tests.Integration.Mqtt.Messaging.Producing.Enrichers;

public class CorrelationDataOutboundHeadersEnricherTests
{
    [Fact]
    public void Enrich_ShouldSetStaticCorrelationData()
    {
        OutboundEnvelope<TestEventOne> envelope = CreateEnvelope(new TestEventOne());
        CorrelationDataOutboundHeadersEnricher<TestEventOne> enricher = new([0x01, 0x02, 0x03]);

        enricher.Enrich(envelope);

        envelope.Headers.GetValue(MqttMessageHeaders.CorrelationData).ShouldBe("AQID");
        envelope.GetMqttCorrelationData().ShouldBe([0x01, 0x02, 0x03]);
    }

    [Fact]
    public void Enrich_ShouldSetNullCorrelationData_WhenStaticCorrelationDataIsNull()
    {
        OutboundEnvelope<TestEventOne> envelope = CreateEnvelope(new TestEventOne());
        CorrelationDataOutboundHeadersEnricher<TestEventOne> enricher = new((byte[]?)null);

        enricher.Enrich(envelope);

        envelope.Headers.Contains(MqttMessageHeaders.CorrelationData).ShouldBeTrue();
        envelope.Headers.GetValue(MqttMessageHeaders.CorrelationData).ShouldBeNull();
    }

    [Fact]
    public void Enrich_ShouldSetCorrelationDataFromMessage()
    {
        OutboundEnvelope<TestEventOne> envelope = CreateEnvelope(new TestEventOne { Content = "correlation-1" });
        CorrelationDataOutboundHeadersEnricher<TestEventOne> enricher = new(
            message => Encoding.UTF8.GetBytes(message?.Content ?? ""));

        enricher.Enrich(envelope);

        envelope.GetMqttCorrelationDataAsString().ShouldBe("correlation-1");
    }

    [Fact]
    public void Enrich_ShouldSetNullCorrelationData_WhenMessageBasedProviderReturnsNull()
    {
        OutboundEnvelope<TestEventOne> envelope = CreateEnvelope(new TestEventOne());
        CorrelationDataOutboundHeadersEnricher<TestEventOne> enricher = new((TestEventOne? _) => null);

        enricher.Enrich(envelope);

        envelope.Headers.Contains(MqttMessageHeaders.CorrelationData).ShouldBeTrue();
        envelope.Headers.GetValue(MqttMessageHeaders.CorrelationData).ShouldBeNull();
    }

    [Fact]
    public void Enrich_ShouldSetCorrelationDataFromEnvelope()
    {
        OutboundEnvelope<TestEventOne> envelope = CreateEnvelope(new TestEventOne());
        envelope.Headers.Add("source", "correlation-1");
        CorrelationDataOutboundHeadersEnricher<TestEventOne> enricher = new(
            outboundEnvelope => Encoding.UTF8.GetBytes(outboundEnvelope.Headers.GetValue("source") ?? ""));

        enricher.Enrich(envelope);

        envelope.GetMqttCorrelationDataAsString().ShouldBe("correlation-1");
    }

    [Fact]
    public void Enrich_ShouldSetNullCorrelationData_WhenEnvelopeBasedProviderReturnsNull()
    {
        OutboundEnvelope<TestEventOne> envelope = CreateEnvelope(new TestEventOne());
        CorrelationDataOutboundHeadersEnricher<TestEventOne> enricher = new((IOutboundEnvelope<TestEventOne> _) => null);

        enricher.Enrich(envelope);

        envelope.Headers.Contains(MqttMessageHeaders.CorrelationData).ShouldBeTrue();
        envelope.Headers.GetValue(MqttMessageHeaders.CorrelationData).ShouldBeNull();
    }

    [Fact]
    public void Enrich_ShouldReplaceExistingCorrelationData()
    {
        OutboundEnvelope<TestEventOne> envelope = CreateEnvelope(new TestEventOne());
        envelope.SetMqttCorrelationData("old");
        CorrelationDataOutboundHeadersEnricher<TestEventOne> enricher = new(Encoding.UTF8.GetBytes("new"));

        enricher.Enrich(envelope);

        envelope.Headers.Count(header => header.Name == MqttMessageHeaders.CorrelationData).ShouldBe(1);
        envelope.GetMqttCorrelationDataAsString().ShouldBe("new");
    }

    private static OutboundEnvelope<TestEventOne> CreateEnvelope(TestEventOne message) =>
        new(message, null, new MqttProducerEndpointConfiguration(), Substitute.For<IProducer>());
}
