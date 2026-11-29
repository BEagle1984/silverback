// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Diagnostics.CodeAnalysis;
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

    [Theory]
    [InlineData("topic", true)]
    [InlineData("other-topic", false)]
    public void Equals_ShouldCompareRawName(string otherTopic, bool expected)
    {
        TestStaticProducerEndpointResolver resolver = new("topic");
        TestStaticProducerEndpointResolver otherResolver = new(otherTopic);

        resolver.Equals(otherResolver).ShouldBe(expected);
    }

    [Fact]
    public void Equals_ShouldReturnTrue_WhenSameInstance()
    {
        TestStaticProducerEndpointResolver resolver = new("topic");
        TestStaticProducerEndpointResolver sameResolver = resolver;

        resolver.Equals(sameResolver).ShouldBeTrue();
    }

    [Fact]
    [SuppressMessage("Maintainability", "CA1508:Avoid dead conditional code", Justification = "Test code")]
    public void Equals_ShouldReturnFalse_WhenNull()
    {
        TestStaticProducerEndpointResolver resolver = new("topic");

        resolver.Equals(null).ShouldBeFalse();
    }

    [Theory]
    [InlineData("topic", true)]
    [InlineData("other-topic", false)]
    public void EqualsObject_ShouldCompareRawName(string otherTopic, bool expected)
    {
        TestStaticProducerEndpointResolver resolver = new("topic");
        object otherResolver = new TestStaticProducerEndpointResolver(otherTopic);

        resolver.Equals(otherResolver).ShouldBe(expected);
    }

    [Fact]
    public void EqualsObject_ShouldReturnTrue_WhenSameInstance()
    {
        TestStaticProducerEndpointResolver resolver = new("topic");
        object sameResolver = resolver;

        resolver.Equals(sameResolver).ShouldBeTrue();
    }

    [Fact]
    [SuppressMessage("Maintainability", "CA1508:Avoid dead conditional code", Justification = "Test code")]
    public void EqualsObject_ShouldReturnFalse_WhenNull()
    {
        TestStaticProducerEndpointResolver resolver = new("topic");

        resolver.Equals((object?)null).ShouldBeFalse();
    }

    [Fact]
    public void EqualsObject_ShouldReturnFalse_WhenDifferentTypeWithSameRawName()
    {
        TestStaticProducerEndpointResolver resolver = new("topic");
        object otherResolver = new OtherStaticProducerEndpointResolver("topic");

        resolver.Equals(otherResolver).ShouldBeFalse();
    }

    [Fact]
    public void EqualityOperators_ShouldCompareRawName()
    {
        TestStaticProducerEndpointResolver resolver = new("topic");
        TestStaticProducerEndpointResolver sameNameResolver = new("topic");
        TestStaticProducerEndpointResolver otherNameResolver = new("other-topic");

        (resolver == sameNameResolver).ShouldBeTrue();
        (resolver != sameNameResolver).ShouldBeFalse();
        (resolver == otherNameResolver).ShouldBeFalse();
        (resolver != otherNameResolver).ShouldBeTrue();
    }

    [Fact]
    public void GetHashCode_ShouldReturnSameValue_WhenRawNameIsEqual()
    {
        TestStaticProducerEndpointResolver resolver = new("topic");
        TestStaticProducerEndpointResolver otherResolver = new("topic");

        resolver.GetHashCode().ShouldBe(otherResolver.GetHashCode());
    }

    private sealed class OtherStaticProducerEndpointResolver
        : StaticProducerEndpointResolver<TestProducerEndpoint, TestProducerEndpointConfiguration>
    {
        public OtherStaticProducerEndpointResolver(string topic)
            : base(topic)
        {
        }

        protected override TestProducerEndpoint GetEndpointCore(TestProducerEndpointConfiguration configuration) =>
            new(RawName, configuration);
    }
}
