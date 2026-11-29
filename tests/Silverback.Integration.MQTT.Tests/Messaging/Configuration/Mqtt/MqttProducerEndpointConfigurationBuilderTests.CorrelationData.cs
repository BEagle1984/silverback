// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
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

namespace Silverback.Tests.Integration.Mqtt.Messaging.Configuration.Mqtt;

public partial class MqttProducerEndpointConfigurationBuilderTests
{
    [Fact]
    public void SetCorrelationData_ShouldAddEnricherSettingStringCorrelationData()
    {
        MqttProducerEndpointConfigurationBuilder<TestEventOne> builder = new(Substitute.For<IServiceProvider>());

        builder.ProduceTo("some-topic").SetCorrelationData("correlation-1");

        IOutboundEnvelope enrichedEnvelope = EnrichWithSingleEnricher(builder.Build(), new TestEventOne());
        enrichedEnvelope.GetMqttCorrelationDataAsString().ShouldBe("correlation-1");
    }

    [Fact]
    public void SetCorrelationData_ShouldAddEnricherSettingBinaryCorrelationData()
    {
        MqttProducerEndpointConfigurationBuilder<TestEventOne> builder = new(Substitute.For<IServiceProvider>());

        builder.ProduceTo("some-topic").SetCorrelationData([0x01, 0x02, 0x03]);

        IOutboundEnvelope enrichedEnvelope = EnrichWithSingleEnricher(builder.Build(), new TestEventOne());
        enrichedEnvelope.GetMqttCorrelationData().ShouldBe([0x01, 0x02, 0x03]);
    }

    [Fact]
    public void SetCorrelationData_ShouldAddEnricherSettingStringCorrelationDataForChildType()
    {
        MqttProducerEndpointConfigurationBuilder<IIntegrationEvent> builder = new(Substitute.For<IServiceProvider>());

        builder.ProduceTo("some-topic").SetCorrelationData<TestEventOne>("correlation-1");

        MqttProducerEndpointConfiguration configuration = builder.Build();
        EnrichWithSingleEnricher(configuration, new TestEventOne()).GetMqttCorrelationDataAsString().ShouldBe("correlation-1");
        EnrichWithSingleEnricher(configuration, new TestEventTwo()).Headers.Contains(MqttMessageHeaders.CorrelationData).ShouldBeFalse();
    }

    [Fact]
    public void SetCorrelationData_ShouldAddEnricherSettingBinaryCorrelationDataForChildType()
    {
        MqttProducerEndpointConfigurationBuilder<IIntegrationEvent> builder = new(Substitute.For<IServiceProvider>());

        builder.ProduceTo("some-topic").SetCorrelationData<TestEventOne>([0x01, 0x02, 0x03]);

        MqttProducerEndpointConfiguration configuration = builder.Build();
        EnrichWithSingleEnricher(configuration, new TestEventOne()).GetMqttCorrelationData().ShouldBe([0x01, 0x02, 0x03]);
        EnrichWithSingleEnricher(configuration, new TestEventTwo()).Headers.Contains(MqttMessageHeaders.CorrelationData).ShouldBeFalse();
    }

    [Fact]
    public void SetCorrelationData_ShouldAddEnricherSettingStringCorrelationDataFromMessage()
    {
        MqttProducerEndpointConfigurationBuilder<TestEventOne> builder = new(Substitute.For<IServiceProvider>());

        builder.ProduceTo("some-topic").SetCorrelationData(message => message?.Content);

        IOutboundEnvelope enrichedEnvelope = EnrichWithSingleEnricher(builder.Build(), new TestEventOne { Content = "correlation-1" });
        enrichedEnvelope.GetMqttCorrelationDataAsString().ShouldBe("correlation-1");
    }

    [Fact]
    public void SetCorrelationData_ShouldAddEnricherSettingBinaryCorrelationDataFromMessage()
    {
        MqttProducerEndpointConfigurationBuilder<TestEventOne> builder = new(Substitute.For<IServiceProvider>());

        builder.ProduceTo("some-topic").SetCorrelationData(message => Encoding.UTF8.GetBytes(message?.Content ?? ""));

        IOutboundEnvelope enrichedEnvelope = EnrichWithSingleEnricher(builder.Build(), new TestEventOne { Content = "correlation-1" });
        enrichedEnvelope.GetMqttCorrelationData().ShouldBe(Encoding.UTF8.GetBytes("correlation-1"));
    }

    [Fact]
    public void SetCorrelationData_ShouldAddEnricherSettingStringCorrelationDataFromMessageForChildType()
    {
        MqttProducerEndpointConfigurationBuilder<IIntegrationEvent> builder = new(Substitute.For<IServiceProvider>());

        builder.ProduceTo("some-topic").SetCorrelationData<TestEventOne>(message => message?.Content);

        MqttProducerEndpointConfiguration configuration = builder.Build();
        EnrichWithSingleEnricher(configuration, new TestEventOne { Content = "correlation-1" })
            .GetMqttCorrelationDataAsString().ShouldBe("correlation-1");
        EnrichWithSingleEnricher(configuration, new TestEventTwo()).Headers.Contains(MqttMessageHeaders.CorrelationData).ShouldBeFalse();
    }

    [Fact]
    public void SetCorrelationData_ShouldAddEnricherSettingBinaryCorrelationDataFromMessageForChildType()
    {
        MqttProducerEndpointConfigurationBuilder<IIntegrationEvent> builder = new(Substitute.For<IServiceProvider>());

        builder.ProduceTo("some-topic")
            .SetCorrelationData<TestEventOne>(message => Encoding.UTF8.GetBytes(message?.Content ?? ""));

        MqttProducerEndpointConfiguration configuration = builder.Build();
        EnrichWithSingleEnricher(configuration, new TestEventOne { Content = "correlation-1" })
            .GetMqttCorrelationData().ShouldBe(Encoding.UTF8.GetBytes("correlation-1"));
        EnrichWithSingleEnricher(configuration, new TestEventTwo()).Headers.Contains(MqttMessageHeaders.CorrelationData).ShouldBeFalse();
    }

    [Fact]
    public void SetCorrelationData_ShouldAddEnricherSettingStringCorrelationDataFromEnvelope()
    {
        MqttProducerEndpointConfigurationBuilder<TestEventOne> builder = new(Substitute.For<IServiceProvider>());

        builder.ProduceTo("some-topic")
            .SetCorrelationData(envelope => envelope.Headers.GetValue("source"));

        IOutboundEnvelope enrichedEnvelope = EnrichWithSingleEnricher(builder.Build(), new TestEventOne(), "correlation-1");
        enrichedEnvelope.GetMqttCorrelationDataAsString().ShouldBe("correlation-1");
    }

    [Fact]
    public void SetCorrelationData_ShouldAddEnricherSettingBinaryCorrelationDataFromEnvelope()
    {
        MqttProducerEndpointConfigurationBuilder<TestEventOne> builder = new(Substitute.For<IServiceProvider>());

        builder.ProduceTo("some-topic")
            .SetCorrelationData(envelope => Encoding.UTF8.GetBytes(envelope.Headers.GetValue("source") ?? ""));

        IOutboundEnvelope enrichedEnvelope = EnrichWithSingleEnricher(builder.Build(), new TestEventOne(), "correlation-1");
        enrichedEnvelope.GetMqttCorrelationData().ShouldBe(Encoding.UTF8.GetBytes("correlation-1"));
    }

    [Fact]
    public void SetCorrelationData_ShouldAddEnricherSettingStringCorrelationDataFromEnvelopeForChildType()
    {
        MqttProducerEndpointConfigurationBuilder<IIntegrationEvent> builder = new(Substitute.For<IServiceProvider>());

        builder.ProduceTo("some-topic")
            .SetCorrelationData<TestEventOne>(envelope => envelope.Headers.GetValue("source"));

        MqttProducerEndpointConfiguration configuration = builder.Build();
        EnrichWithSingleEnricher(configuration, new TestEventOne(), "correlation-1")
            .GetMqttCorrelationDataAsString().ShouldBe("correlation-1");
        EnrichWithSingleEnricher(configuration, new TestEventTwo(), "correlation-1")
            .Headers.Contains(MqttMessageHeaders.CorrelationData).ShouldBeFalse();
    }

    [Fact]
    public void SetCorrelationData_ShouldAddEnricherSettingBinaryCorrelationDataFromEnvelopeForChildType()
    {
        MqttProducerEndpointConfigurationBuilder<IIntegrationEvent> builder = new(Substitute.For<IServiceProvider>());

        builder.ProduceTo("some-topic")
            .SetCorrelationData<TestEventOne>(
                envelope => Encoding.UTF8.GetBytes(envelope.Headers.GetValue("source") ?? ""));

        MqttProducerEndpointConfiguration configuration = builder.Build();
        EnrichWithSingleEnricher(configuration, new TestEventOne(), "correlation-1")
            .GetMqttCorrelationData().ShouldBe(Encoding.UTF8.GetBytes("correlation-1"));
        EnrichWithSingleEnricher(configuration, new TestEventTwo(), "correlation-1")
            .Headers.Contains(MqttMessageHeaders.CorrelationData).ShouldBeFalse();
    }

    private static IOutboundEnvelope EnrichWithSingleEnricher<TMessage>(
        MqttProducerEndpointConfiguration configuration,
        TMessage message,
        string? sourceHeaderValue = null)
        where TMessage : class
    {
        OutboundEnvelope<TMessage> envelope = new(message, null, configuration, Substitute.For<IProducer>());

        if (sourceHeaderValue != null)
            envelope.Headers.Add("source", sourceHeaderValue);

        configuration.MessageEnrichers.Count.ShouldBe(1);
        configuration.MessageEnrichers.Single().ShouldBeAssignableTo<CorrelationDataOutboundHeadersEnricher<TestEventOne>>();
        configuration.MessageEnrichers.Single().Enrich(envelope);

        return envelope;
    }
}
