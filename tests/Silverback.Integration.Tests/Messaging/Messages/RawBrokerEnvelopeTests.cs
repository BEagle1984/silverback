// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.IO;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Messages;
using Silverback.Tests.Types;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Messages;

public class RawBrokerEnvelopeTests
{
    [Fact]
    public void GetHashCode_ShouldNotChange_WhenRawMessageIsReplaced()
    {
        RawInboundEnvelope envelope = new(
            new MemoryStream([0x1]),
            null,
            TestConsumerEndpoint.GetDefault(),
            Substitute.For<IConsumer>(),
            new TestOffset());
        int hashCode = envelope.GetHashCode();

        envelope.RawMessage = new MemoryStream([0x2]);

        envelope.GetHashCode().ShouldBe(hashCode);
    }

    [Fact]
    public void Equals_ShouldReturnFalse_WhenCloneHasSameContent()
    {
        RawInboundEnvelope envelope = new(
            new MemoryStream([0x1]),
            null,
            TestConsumerEndpoint.GetDefault(),
            Substitute.For<IConsumer>(),
            new TestOffset());

        RawInboundEnvelope clone = envelope with { };

        envelope.Equals(clone).ShouldBeFalse();
    }

    [Fact]
    public void Equals_ShouldReturnTrue_WhenSameInstance()
    {
        RawInboundEnvelope envelope = new(
            new MemoryStream([0x1]),
            null,
            TestConsumerEndpoint.GetDefault(),
            Substitute.For<IConsumer>(),
            new TestOffset());

        envelope.Equals(envelope).ShouldBeTrue();
    }
}
