// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Collections.Generic;
using System.IO;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Messages;
using Silverback.Testing;
using Silverback.Tests.Types;
using Silverback.Tests.Types.Domain;
using Xunit;

namespace Silverback.Tests.Integration.Testing.Testing;

public class IntegrationSpyTests
{
    [Fact]
    public void Constructor_ShouldInitializeEmptyCollections()
    {
        IntegrationSpy spy = new();

        spy.OutboundEnvelopes.ShouldBeEmpty();
        spy.RawOutboundEnvelopes.ShouldBeEmpty();
        spy.RawInboundEnvelopes.ShouldBeEmpty();
        spy.InboundEnvelopes.ShouldBeEmpty();
    }

    [Fact]
    public void AddOutboundEnvelope_ShouldAddToOutboundEnvelopesOnly()
    {
        IntegrationSpy spy = new();
        IOutboundEnvelope envelope1 = CreateOutboundEnvelope();
        IOutboundEnvelope envelope2 = CreateOutboundEnvelope();

        spy.AddOutboundEnvelope(envelope1);
        spy.AddOutboundEnvelope(envelope2);

        spy.OutboundEnvelopes.ShouldBe([envelope1, envelope2]);
        spy.RawOutboundEnvelopes.ShouldBeEmpty();
        spy.RawInboundEnvelopes.ShouldBeEmpty();
        spy.InboundEnvelopes.ShouldBeEmpty();
    }

    [Fact]
    public void AddRawOutboundEnvelope_ShouldAddToRawOutboundEnvelopesOnly()
    {
        IntegrationSpy spy = new();
        IOutboundEnvelope envelope1 = CreateOutboundEnvelope();
        IOutboundEnvelope envelope2 = CreateOutboundEnvelope();

        spy.AddRawOutboundEnvelope(envelope1);
        spy.AddRawOutboundEnvelope(envelope2);

        spy.RawOutboundEnvelopes.ShouldBe([envelope1, envelope2]);
        spy.OutboundEnvelopes.ShouldBeEmpty();
        spy.RawInboundEnvelopes.ShouldBeEmpty();
        spy.InboundEnvelopes.ShouldBeEmpty();
    }

    [Fact]
    public void AddRawInboundEnvelope_ShouldAddToRawInboundEnvelopesOnly()
    {
        IntegrationSpy spy = new();
        IRawInboundEnvelope envelope1 = CreateRawInboundEnvelope();
        IRawInboundEnvelope envelope2 = CreateRawInboundEnvelope();

        spy.AddRawInboundEnvelope(envelope1);
        spy.AddRawInboundEnvelope(envelope2);

        spy.RawInboundEnvelopes.ShouldBe([envelope1, envelope2]);
        spy.OutboundEnvelopes.ShouldBeEmpty();
        spy.RawOutboundEnvelopes.ShouldBeEmpty();
        spy.InboundEnvelopes.ShouldBeEmpty();
    }

    [Fact]
    public void AddInboundEnvelope_ShouldAddToInboundEnvelopesOnly()
    {
        IntegrationSpy spy = new();
        IInboundEnvelope envelope1 = new InboundEnvelope(CreateRawInboundEnvelope());
        IInboundEnvelope envelope2 = new InboundEnvelope(CreateRawInboundEnvelope());

        spy.AddInboundEnvelope(envelope1);
        spy.AddInboundEnvelope(envelope2);

        spy.InboundEnvelopes.ShouldBe([envelope1, envelope2]);
        spy.OutboundEnvelopes.ShouldBeEmpty();
        spy.RawOutboundEnvelopes.ShouldBeEmpty();
        spy.RawInboundEnvelopes.ShouldBeEmpty();
    }

    [Fact]
    public void Envelopes_ShouldReturnSnapshot()
    {
        IntegrationSpy spy = new();
        IOutboundEnvelope outboundEnvelope = CreateOutboundEnvelope();
        IRawInboundEnvelope rawInboundEnvelope = CreateRawInboundEnvelope();
        IInboundEnvelope inboundEnvelope = new InboundEnvelope(rawInboundEnvelope);
        spy.AddOutboundEnvelope(outboundEnvelope);
        spy.AddRawOutboundEnvelope(outboundEnvelope);
        spy.AddRawInboundEnvelope(rawInboundEnvelope);
        spy.AddInboundEnvelope(inboundEnvelope);

        IReadOnlyList<IOutboundEnvelope> outboundEnvelopes = spy.OutboundEnvelopes;
        IReadOnlyList<IOutboundEnvelope> rawOutboundEnvelopes = spy.RawOutboundEnvelopes;
        IReadOnlyList<IRawInboundEnvelope> rawInboundEnvelopes = spy.RawInboundEnvelopes;
        IReadOnlyList<IInboundEnvelope> inboundEnvelopes = spy.InboundEnvelopes;

        spy.AddOutboundEnvelope(CreateOutboundEnvelope());
        spy.AddRawOutboundEnvelope(CreateOutboundEnvelope());
        spy.AddRawInboundEnvelope(CreateRawInboundEnvelope());
        spy.AddInboundEnvelope(new InboundEnvelope(CreateRawInboundEnvelope()));

        outboundEnvelopes.ShouldBe([outboundEnvelope]);
        rawOutboundEnvelopes.ShouldBe([outboundEnvelope]);
        rawInboundEnvelopes.ShouldBe([rawInboundEnvelope]);
        inboundEnvelopes.ShouldBe([inboundEnvelope]);
        spy.OutboundEnvelopes.Count.ShouldBe(2);
        spy.RawOutboundEnvelopes.Count.ShouldBe(2);
        spy.RawInboundEnvelopes.Count.ShouldBe(2);
        spy.InboundEnvelopes.Count.ShouldBe(2);
    }

    private static OutboundEnvelope CreateOutboundEnvelope() =>
        new(new TestEventOne(), null, TestProducerEndpointConfiguration.GetDefault(), Substitute.For<IProducer>());

    private static RawInboundEnvelope CreateRawInboundEnvelope() =>
        new(
            Stream.Null,
            null,
            TestConsumerEndpoint.GetDefault(),
            Substitute.For<IConsumer>(),
            new TestOffset());
}
