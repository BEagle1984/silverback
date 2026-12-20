// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using Shouldly;
using Silverback.Messaging;
using Silverback.Messaging.Producing.EndpointResolvers;
using Silverback.Tests.Types;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Producing.EndpointResolvers;

public class StaticProducerEndpointResolverTests
{
    [Fact]
    public void GetEndpoint_ShouldReturnEndpoint_WhenCalledWithBaseConfigurationType()
    {
        IStaticProducerEndpointResolver resolver = new TestStaticProducerEndpointResolver("topic");
        TestProducerEndpointConfiguration configuration = new("topic");

        ProducerEndpoint endpoint = resolver.GetEndpoint(configuration);

        endpoint.ShouldBeOfType<TestProducerEndpoint>().Topic.ShouldBe("topic");
        endpoint.Configuration.ShouldBeSameAs(configuration);
    }

    [Fact]
    public void GetEndpoint_ShouldReturnCachedEndpoint()
    {
        IStaticProducerEndpointResolver resolver = new TestStaticProducerEndpointResolver("topic");
        TestProducerEndpointConfiguration configuration = new("topic");

        ProducerEndpoint endpoint1 = resolver.GetEndpoint(configuration);
        ProducerEndpoint endpoint2 = resolver.GetEndpoint(configuration);

        endpoint2.ShouldBeSameAs(endpoint1);
    }
}
