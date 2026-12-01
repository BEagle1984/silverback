// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Producing.EndpointResolvers;
using Silverback.Tests.Types;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Configuration;

public class EndpointConfigurationTests
{
    [Theory]
    [InlineData(null, "topic")]
    [InlineData("", "topic")]
    [InlineData("friendly", "friendly (topic)")]
    public void DisplayName_ShouldBeFriendlyNamePlusRawName(string? friendlyName, string expectedDisplayName)
    {
        TestProducerEndpointConfiguration configuration1 = new("topic")
        {
            FriendlyName = friendlyName
        };
        TestConsumerEndpointConfiguration configuration2 = new("topic")
        {
            FriendlyName = friendlyName
        };

        configuration1.DisplayName.ShouldBe(expectedDisplayName);
        configuration2.DisplayName.ShouldBe(expectedDisplayName);
    }

    [Fact]
    public void Validate_ShouldThrow_WhenRawNameIsEmpty()
    {
        IProducerEndpointResolver<TestProducerEndpoint> endpointResolver =
            Substitute.For<IProducerEndpointResolver<TestProducerEndpoint>>();
        endpointResolver.RawName.Returns("");
        TestProducerEndpointConfiguration configuration = new()
        {
            EndpointResolver = endpointResolver
        };

        Action act = configuration.Validate;

        Exception exception = act.ShouldThrow<BrokerConfigurationException>();
        exception.Message.ShouldBe("RawName is null or empty. There could be an error in the endpoint implementation.");
    }
}
