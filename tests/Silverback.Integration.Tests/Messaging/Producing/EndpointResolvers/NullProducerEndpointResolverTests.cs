// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Producing.EndpointResolvers;
using Silverback.Tests.Types;
using Silverback.Tests.Types.Domain;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Producing.EndpointResolvers;

public class NullProducerEndpointResolverTests
{
    [Fact]
    public void RawName_ShouldBeEmpty() => NullProducerEndpointResolver.Instance.RawName.ShouldBeEmpty();

    [Fact]
    public void GetEndpoint_ShouldThrow()
    {
        OutboundEnvelope<TestEventOne> envelope = new(
            new TestEventOne(),
            null,
            new TestProducerEndpointConfiguration(),
            Substitute.For<IProducer>());

        Action act = () => NullProducerEndpointResolver.Instance.GetEndpoint(envelope);

        act.ShouldThrow<NotSupportedException>();
    }
}
