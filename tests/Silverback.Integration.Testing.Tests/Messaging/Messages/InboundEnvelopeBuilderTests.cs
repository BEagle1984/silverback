// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.IO;
using Shouldly;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Messages;
using Silverback.Tests.Types;
using Silverback.Tests.Types.Domain;
using Xunit;

namespace Silverback.Tests.Integration.Testing.Messaging.Messages;

public class InboundEnvelopeBuilderTests
{
    [Fact]
    public void WithRawMessage_ShouldSetRawMessage()
    {
        InboundEnvelopeBuilder<TestEventOne> builder = new();
        Stream rawMessage = new MemoryStream();

        builder.WithRawMessage(rawMessage);

        IInboundEnvelope<TestEventOne> envelope = builder.Build();
        envelope.RawMessage.ShouldBeSameAs(rawMessage);
    }

    [Fact]
    public void Build_ShouldCreateTypedEnvelope()
    {
        InboundEnvelopeBuilder<TestEventOne> builder = new();

        IInboundEnvelope<TestEventOne> envelope = builder.Build();

        envelope.ShouldBeOfType<InboundEnvelope<TestEventOne>>();
    }

    [Fact]
    public void WithMessage_ShouldSetMessage()
    {
        InboundEnvelopeBuilder<TestEventOne> builder = new();
        TestEventOne message = new();

        builder.WithMessage(message);

        IInboundEnvelope<TestEventOne> envelope = builder.Build();
        envelope.Message.ShouldBeSameAs(message);
    }

    [Fact]
    public void WithHeaders_ShouldSetHeaders()
    {
        InboundEnvelopeBuilder<TestEventOne> builder = new();
        MessageHeader[] headers = [new("one", "1"), new("two", "2")];

        builder.WithHeaders(headers);

        IInboundEnvelope<TestEventOne> envelope = builder.Build();
        envelope.Headers.ShouldBe(headers);
    }

    [Fact]
    public void WithHeaders_ShouldSetEmptyHeaders_WhenHeadersIsNull()
    {
        InboundEnvelopeBuilder<TestEventOne> builder = new();
        builder.AddHeader("one", "1");

        builder.WithHeaders(null);

        IInboundEnvelope<TestEventOne> envelope = builder.Build();
        envelope.Headers.ShouldBeEmpty();
    }

    [Fact]
    public void WithHeaders_ShouldCopyHeaders()
    {
        InboundEnvelopeBuilder<TestEventOne> builder = new();
        List<MessageHeader> headers = [new("one", "1")];

        builder.WithHeaders(headers);
        headers.Add(new MessageHeader("two", "2"));

        IInboundEnvelope<TestEventOne> envelope = builder.Build();
        envelope.Headers.ShouldBe([new MessageHeader("one", "1")]);
    }

    [Fact]
    public void AddHeader_ShouldAddHeader()
    {
        InboundEnvelopeBuilder<TestEventOne> builder = new();

        builder.AddHeader("one", "1");

        IInboundEnvelope<TestEventOne> envelope = builder.Build();
        envelope.Headers.ShouldContain(new MessageHeader("one", "1"));
    }

    [Fact]
    public void AddHeader_ShouldAppendToExistingHeaders()
    {
        InboundEnvelopeBuilder<TestEventOne> builder = new();
        builder.WithHeaders([new MessageHeader("one", "1")]);

        builder
            .AddHeader("two", "2")
            .AddHeader("three", 3)
            .AddHeader(new MessageHeader("four", "4"))
            .AddHeader("one", "1-bis");

        IInboundEnvelope<TestEventOne> envelope = builder.Build();
        envelope.Headers.ShouldBe(
            [
                new MessageHeader("one", "1"),
                new MessageHeader("two", "2"),
                new MessageHeader("three", "3"),
                new MessageHeader("four", "4"),
                new MessageHeader("one", "1-bis")
            ]);
    }

    [Fact]
    public void AddHeader_ShouldAddHeaderWithObjectValue()
    {
        InboundEnvelopeBuilder<TestEventOne> builder = new();

        builder.AddHeader("one", 1);

        IInboundEnvelope<TestEventOne> envelope = builder.Build();
        envelope.Headers.ShouldContain(new MessageHeader("one", "1"));
    }

    [Fact]
    public void AddOrReplaceHeader_ShouldAddHeader()
    {
        InboundEnvelopeBuilder<TestEventOne> builder = new();
        builder.AddHeader("one", "1");

        builder.AddOrReplaceHeader("two", "2");

        IInboundEnvelope<TestEventOne> envelope = builder.Build();
        envelope.Headers.Count.ShouldBe(2);
        envelope.Headers.ShouldContain(new MessageHeader("two", "2"));
    }

    [Fact]
    public void AddOrReplaceHeader_ShouldAddHeaderWithObjectValue()
    {
        InboundEnvelopeBuilder<TestEventOne> builder = new();
        builder.AddHeader("one", "1");

        builder.AddOrReplaceHeader("two", 2);

        IInboundEnvelope<TestEventOne> envelope = builder.Build();
        envelope.Headers.Count.ShouldBe(2);
        envelope.Headers.ShouldContain(new MessageHeader("two", "2"));
    }

    [Fact]
    public void AddOrReplaceHeader_ShouldAddHeader_WhenNoHeadersWereSet()
    {
        InboundEnvelopeBuilder<TestEventOne> builder = new();

        builder.AddOrReplaceHeader("one", "1");

        IInboundEnvelope<TestEventOne> envelope = builder.Build();
        envelope.Headers.ShouldBe([new MessageHeader("one", "1")]);
    }

    [Fact]
    public void AddOrReplaceHeader_ShouldAddHeaderWithObjectValue_WhenNoHeadersWereSet()
    {
        InboundEnvelopeBuilder<TestEventOne> builder = new();

        builder.AddOrReplaceHeader("one", 1);

        IInboundEnvelope<TestEventOne> envelope = builder.Build();
        envelope.Headers.ShouldBe([new MessageHeader("one", "1")]);
    }

    [Fact]
    public void AddOrReplaceHeader_ShouldReplaceHeaderWithObjectValue()
    {
        InboundEnvelopeBuilder<TestEventOne> builder = new();
        builder.AddHeader("one", "1");

        builder.AddOrReplaceHeader("one", 2);

        IInboundEnvelope<TestEventOne> envelope = builder.Build();
        envelope.Headers.ShouldBe([new MessageHeader("one", "2")]);
    }

    [Fact]
    public void AddOrReplaceHeader_ShouldReplaceHeader()
    {
        InboundEnvelopeBuilder<TestEventOne> builder = new();
        builder.AddHeader("one", "1");

        builder.AddOrReplaceHeader("one", "2");

        IInboundEnvelope<TestEventOne> envelope = builder.Build();
        envelope.Headers.Count.ShouldBe(1);
        envelope.Headers.ShouldContain(new MessageHeader("one", "2"));
    }

    [Fact]
    public void AddHeader_ShouldAddHeaderObject()
    {
        InboundEnvelopeBuilder<TestEventOne> builder = new();
        MessageHeader header = new("one", "1");

        builder.AddHeader(header);

        IInboundEnvelope<TestEventOne> envelope = builder.Build();
        envelope.Headers.ShouldContain(header);
    }

    [Fact]
    public void WithEndpoint_ShouldSetEndpoint()
    {
        InboundEnvelopeBuilder<TestEventOne> builder = new();
        InboundEnvelopeBuilder<TestEventOne>.MockConsumerEndpoint endpoint = new();

        builder.WithEndpoint(endpoint);

        IInboundEnvelope<TestEventOne> envelope = builder.Build();
        envelope.Endpoint.ShouldBeSameAs(endpoint);
    }

    [Fact]
    public void WithConsumer_ShouldSetConsumer()
    {
        InboundEnvelopeBuilder<TestEventOne> builder = new();
        InboundEnvelopeBuilder<TestEventOne>.MockConsumer consumer = new();

        builder.WithConsumer(consumer);

        IInboundEnvelope<TestEventOne> envelope = builder.Build();
        envelope.Consumer.ShouldBeSameAs(consumer);
    }

    [Fact]
    public void WithIdentifier_ShouldSetIdentifier()
    {
        InboundEnvelopeBuilder<TestEventOne> builder = new();
        InboundEnvelopeBuilder<TestEventOne>.MockBrokerMessageIdentifier identifier = new();

        builder.WithIdentifier(identifier);

        IInboundEnvelope<TestEventOne> envelope = builder.Build();
        envelope.BrokerMessageIdentifier.ShouldBeSameAs(identifier);
    }

    [Fact]
    public void Build_ShouldSetMockEndpoint_WhenEndpointNotSpecified()
    {
        InboundEnvelopeBuilder<TestEventOne> builder = new();

        IInboundEnvelope<TestEventOne> envelope = builder.Build();

        envelope.Endpoint.ShouldBeOfType<InboundEnvelopeBuilder<TestEventOne>.MockConsumerEndpoint>();
        envelope.Endpoint.Configuration.ShouldBeOfType<InboundEnvelopeBuilder<TestEventOne>.MockConsumerEndpointConfiguration>();
    }

    [Fact]
    public void Build_ShouldSetMockConsumer_WhenConsumerNotSpecified()
    {
        InboundEnvelopeBuilder<TestEventOne> builder = new();

        IInboundEnvelope<TestEventOne> envelope = builder.Build();

        envelope.Consumer.ShouldBeOfType<InboundEnvelopeBuilder<TestEventOne>.MockConsumer>();
    }

    [Fact]
    public void Build_ShouldSetMockIdentifier_WhenIdentifierNotSpecified()
    {
        InboundEnvelopeBuilder<TestEventOne> builder = new();

        IInboundEnvelope<TestEventOne> envelope = builder.Build();

        envelope.BrokerMessageIdentifier.ShouldBeOfType<InboundEnvelopeBuilder<TestEventOne>.MockBrokerMessageIdentifier>();
    }

    [Fact]
    public void MockConsumer_ShouldHaveMockNameAndEndpointConfiguration()
    {
        IConsumer consumer = new InboundEnvelopeBuilder<TestEventOne>().Build().Consumer;

        consumer.Name.ShouldBe("mock");
        consumer.DisplayName.ShouldBe("mock");
        consumer.EndpointsConfiguration.ShouldHaveSingleItem()
            .ShouldBeOfType<InboundEnvelopeBuilder<TestEventOne>.MockConsumerEndpointConfiguration>();
    }

    [Fact]
    public void MockConsumer_ShouldThrowNotSupportedException_WhenOperated()
    {
        IInboundEnvelope<TestEventOne> envelope = new InboundEnvelopeBuilder<TestEventOne>().Build();
        IConsumer consumer = envelope.Consumer;
        IBrokerMessageIdentifier identifier = envelope.BrokerMessageIdentifier;

        Should.Throw<NotSupportedException>(() => consumer.Client);
        Should.Throw<NotSupportedException>(() => consumer.StatusInfo);
        Should.Throw<NotSupportedException>(() => consumer.TriggerReconnectAsync().AsTask());
        Should.Throw<NotSupportedException>(() => consumer.StartAsync().AsTask());
        Should.Throw<NotSupportedException>(() => consumer.StopAsync().AsTask());
        Should.Throw<NotSupportedException>(() => consumer.StopAsync(identifier).AsTask());
        Should.Throw<NotSupportedException>(() => consumer.CommitAsync(identifier).AsTask());
        Should.Throw<NotSupportedException>(() => consumer.CommitAsync([identifier]).AsTask());
        Should.Throw<NotSupportedException>(() => consumer.RollbackAsync(identifier).AsTask());
        Should.Throw<NotSupportedException>(() => consumer.RollbackAsync([identifier]).AsTask());
        Should.Throw<NotSupportedException>(() => consumer.IncrementFailedAttempts(envelope));
    }

    [Fact]
    public void MockBrokerMessageIdentifier_ShouldBeEqualOnlyToItself()
    {
        InboundEnvelopeBuilder<TestEventOne>.MockBrokerMessageIdentifier identifier = new();

        identifier.Equals(identifier).ShouldBeTrue();
        identifier.Equals(new InboundEnvelopeBuilder<TestEventOne>.MockBrokerMessageIdentifier()).ShouldBeFalse();
        identifier.Equals(new TestOffset()).ShouldBeFalse();
    }

    [Fact]
    public void MockBrokerMessageIdentifier_ShouldReturnMockLogStrings()
    {
        InboundEnvelopeBuilder<TestEventOne>.MockBrokerMessageIdentifier identifier = new();

        identifier.ToLogString().ShouldBe("mock");
        identifier.ToVerboseLogString().ShouldBe("mock");
    }
}
