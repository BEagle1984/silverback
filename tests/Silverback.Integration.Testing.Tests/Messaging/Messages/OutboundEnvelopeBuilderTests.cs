// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.IO;
using Shouldly;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Messages;
using Silverback.Tests.Types.Domain;
using Xunit;

namespace Silverback.Tests.Integration.Testing.Messaging.Messages;

public class OutboundEnvelopeBuilderTests
{
    [Fact]
    public void Build_ShouldCreateTypedEnvelope()
    {
        OutboundEnvelopeBuilder<TestEventOne> builder = new();

        IOutboundEnvelope<TestEventOne> envelope = builder.Build();

        envelope.ShouldBeOfType<OutboundEnvelope<TestEventOne>>();
    }

    [Fact]
    public void WithMessage_ShouldSetMessage()
    {
        OutboundEnvelopeBuilder<TestEventOne> builder = new();
        TestEventOne message = new();

        builder.WithMessage(message);

        IOutboundEnvelope<TestEventOne> envelope = builder.Build();
        envelope.Message.ShouldBeSameAs(message);
    }

    [Fact]
    public void WithHeaders_ShouldSetHeaders()
    {
        OutboundEnvelopeBuilder<TestEventOne> builder = new();
        MessageHeader[] headers = [new("one", "1"), new("two", "2")];

        builder.WithHeaders(headers);

        IOutboundEnvelope<TestEventOne> envelope = builder.Build();
        envelope.Headers.ShouldBe(headers);
    }

    [Fact]
    public void WithHeaders_ShouldSetEmptyHeaders_WhenHeadersIsNull()
    {
        OutboundEnvelopeBuilder<TestEventOne> builder = new();
        builder.AddHeader("one", "1");

        builder.WithHeaders(null);

        IOutboundEnvelope<TestEventOne> envelope = builder.Build();
        envelope.Headers.ShouldBeEmpty();
    }

    [Fact]
    public void WithHeaders_ShouldCopyHeaders()
    {
        OutboundEnvelopeBuilder<TestEventOne> builder = new();
        List<MessageHeader> headers = [new("one", "1")];

        builder.WithHeaders(headers);
        headers.Add(new MessageHeader("two", "2"));

        IOutboundEnvelope<TestEventOne> envelope = builder.Build();
        envelope.Headers.ShouldBe([new MessageHeader("one", "1")]);
    }

    [Fact]
    public void AddHeader_ShouldAppendToExistingHeaders()
    {
        OutboundEnvelopeBuilder<TestEventOne> builder = new();
        builder.WithHeaders([new MessageHeader("one", "1")]);

        builder
            .AddHeader("two", "2")
            .AddHeader(new MessageHeader("three", "3"))
            .AddHeader("one", "1-bis");

        IOutboundEnvelope<TestEventOne> envelope = builder.Build();
        envelope.Headers.ShouldBe(
            [
                new MessageHeader("one", "1"),
                new MessageHeader("two", "2"),
                new MessageHeader("three", "3"),
                new MessageHeader("one", "1-bis")
            ]);
    }

    [Fact]
    public void AddHeader_ShouldAddHeader()
    {
        OutboundEnvelopeBuilder<TestEventOne> builder = new();

        builder.AddHeader("one", "1");

        IOutboundEnvelope<TestEventOne> envelope = builder.Build();
        envelope.Headers.ShouldContain(new MessageHeader("one", "1"));
    }

    [Fact]
    public void AddHeader_ShouldAddHeaderObject()
    {
        OutboundEnvelopeBuilder<TestEventOne> builder = new();
        MessageHeader header = new("one", "1");

        builder.AddHeader(header);

        IOutboundEnvelope<TestEventOne> envelope = builder.Build();
        envelope.Headers.ShouldContain(header);
    }

    [Fact]
    public void WithEndpointConfiguration_ShouldSetEndpointConfiguration()
    {
        OutboundEnvelopeBuilder<TestEventOne> builder = new();
        OutboundEnvelopeBuilder<TestEventOne>.MockProducerEndpointConfiguration endpointConfiguration = new();

        builder.WithEndpointConfiguration(endpointConfiguration);

        IOutboundEnvelope<TestEventOne> envelope = builder.Build();
        envelope.EndpointConfiguration.ShouldBeSameAs(endpointConfiguration);
    }

    [Fact]
    public void WithProducer_ShouldSetProducer()
    {
        OutboundEnvelopeBuilder<TestEventOne> builder = new();
        OutboundEnvelopeBuilder<TestEventOne>.MockProducer producer = new();

        builder.WithProducer(producer);

        IOutboundEnvelope<TestEventOne> envelope = builder.Build();
        envelope.Producer.ShouldBeSameAs(producer);
    }

    [Fact]
    public void Build_ShouldSetMockEndpointConfiguration_WhenEndpointNotSpecified()
    {
        OutboundEnvelopeBuilder<TestEventOne> builder = new();

        IOutboundEnvelope<TestEventOne> envelope = builder.Build();

        envelope.EndpointConfiguration.ShouldBeOfType<OutboundEnvelopeBuilder<TestEventOne>.MockProducerEndpointConfiguration>();
    }

    [Fact]
    public void Build_ShouldSetMockProducer_WhenProducerNotSpecified()
    {
        OutboundEnvelopeBuilder<TestEventOne> builder = new();

        IOutboundEnvelope<TestEventOne> envelope = builder.Build();

        envelope.Producer.ShouldBeOfType<OutboundEnvelopeBuilder<TestEventOne>.MockProducer>();
    }

    [Fact]
    public void MockProducer_ShouldHaveMockNameAndEndpointConfiguration()
    {
        IProducer producer = new OutboundEnvelopeBuilder<TestEventOne>().Build().Producer;

        producer.Name.ShouldBe("mock");
        producer.DisplayName.ShouldBe("mock");
        producer.EndpointConfiguration.ShouldBeOfType<OutboundEnvelopeBuilder<TestEventOne>.MockProducerEndpointConfiguration>();
    }

    [Fact]
    public void MockProducer_ShouldThrowNotSupportedException_WhenOperated()
    {
        IOutboundEnvelope<TestEventOne> envelope = new OutboundEnvelopeBuilder<TestEventOne>().Build();
        IProducer producer = envelope.Producer;
        TestEventOne message = new();
        byte[] bytes = [1, 2, 3];
        using MemoryStream stream = new(bytes);

        Should.Throw<NotSupportedException>(() => producer.Produce(message));
        Should.Throw<NotSupportedException>(() => producer.Produce(envelope));
        Should.Throw<NotSupportedException>(() => producer.Produce(message, null, _ => { }, _ => { }));
        Should.Throw<NotSupportedException>(() => producer.Produce(message, null, (_, _) => { }, (_, _) => { }, 42));
        Should.Throw<NotSupportedException>(() => producer.Produce(envelope, _ => { }, _ => { }));
        Should.Throw<NotSupportedException>(() => producer.Produce(envelope, (_, _) => { }, (_, _) => { }, 42));
        Should.Throw<NotSupportedException>(() => producer.RawProduce(bytes));
        Should.Throw<NotSupportedException>(() => producer.RawProduce(stream));
        Should.Throw<NotSupportedException>(() => producer.RawProduce(bytes, null, _ => { }, _ => { }));
        Should.Throw<NotSupportedException>(() => producer.RawProduce(bytes, null, (_, _) => { }, (_, _) => { }, 42));
        Should.Throw<NotSupportedException>(() => producer.RawProduce(stream, null, _ => { }, _ => { }));
        Should.Throw<NotSupportedException>(() => producer.RawProduce(stream, null, (_, _) => { }, (_, _) => { }, 42));
        Should.Throw<NotSupportedException>(() => producer.ProduceAsync(message).AsTask());
        Should.Throw<NotSupportedException>(() => producer.ProduceAsync(envelope).AsTask());
        Should.Throw<NotSupportedException>(() => producer.RawProduceAsync(bytes).AsTask());
        Should.Throw<NotSupportedException>(() => producer.RawProduceAsync(stream).AsTask());
    }
}
