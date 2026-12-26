// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Producing.EndpointResolvers;
using Silverback.Messaging.Sequences.Chunking;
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

    [Theory]
    [InlineData("topic", null, "Invalid configuration for endpoint 'topic'. Chunk.Timeout must be greater than zero.")]
    [InlineData("topic", "friendly", "Invalid configuration for endpoint 'friendly (topic)'. Chunk.Timeout must be greater than zero.")]
    [InlineData("", "friendly", "Invalid configuration for endpoint 'friendly'. Chunk.Timeout must be greater than zero.")]
    [InlineData("", null, "Chunk.Timeout must be greater than zero.")]
    public void Validate_ShouldThrowNamingEndpoint(string rawName, string? friendlyName, string expectedMessage)
    {
        TestConsumerEndpointConfiguration configuration = new(rawName)
        {
            FriendlyName = friendlyName,
            Chunk = new ConsumerChunkSettings { Timeout = TimeSpan.Zero }
        };

        Action act = configuration.Validate;

        act.ShouldThrow<BrokerConfigurationException>().Message.ShouldBe(expectedMessage);
    }
}
