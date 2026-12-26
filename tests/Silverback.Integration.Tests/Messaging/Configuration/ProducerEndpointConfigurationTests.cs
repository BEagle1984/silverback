// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Producing.EndpointResolvers;
using Silverback.Messaging.Producing.TransactionalOutbox;
using Silverback.Messaging.Sequences.Chunking;
using Silverback.Tests.Types;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Configuration;

public class ProducerEndpointConfigurationTests
{
    [Fact]
    public void RawName_ShouldReturnEndpointRawName()
    {
        IProducerEndpointResolver<TestProducerEndpoint> endpointResolver = Substitute.For<IProducerEndpointResolver<TestProducerEndpoint>>();
        endpointResolver.RawName.Returns("raw-name");

        TestProducerEndpointConfiguration configuration = new()
        {
            EndpointResolver = endpointResolver
        };

        configuration.RawName.ShouldBe("raw-name");
    }

    [Fact]
    public void Validate_ShouldNotThrow_WhenIsValid()
    {
        TestProducerEndpointConfiguration configuration = GetValidConfiguration();

        Action act = configuration.Validate;

        act.ShouldNotThrow();
    }

    [Fact]
    public void Validate_ShouldThrow_WhenSerializerIsNull()
    {
        TestProducerEndpointConfiguration configuration = GetValidConfiguration() with { Serializer = null! };

        Action act = configuration.Validate;

        act.ShouldThrow<BrokerConfigurationException>();
    }

    [Fact]
    public void Validate_ShouldThrow_WhenEndpointIsNull()
    {
        TestProducerEndpointConfiguration configuration = GetValidConfiguration() with { EndpointResolver = null! };

        Action act = configuration.Validate;

        act.ShouldThrow<BrokerConfigurationException>();
    }

    [Fact]
    public void Validate_ShouldThrow_WhenEndpointResolverIsNotSet()
    {
        TestProducerEndpointConfiguration configuration = GetValidConfiguration() with
        {
            EndpointResolver = NullProducerEndpointResolver<TestProducerEndpoint>.Instance
        };

        Action act = configuration.Validate;

        act.ShouldThrow<BrokerConfigurationException>()
            .Message.ShouldBe("EndpointResolver is required. Call ProduceTo or UseEndpointResolver to set it.");
    }

    [Theory]
    [InlineData(typeof(string), "dynamic-topic for String")]
    [InlineData(typeof(object), "dynamic-topic")]
    [InlineData(null, "dynamic-topic")]
    public void Validate_ShouldThrowNamingMessageType_WhenTopicIsDynamic(Type? messageType, string expectedName)
    {
        IDynamicProducerEndpointResolver<TestProducerEndpoint> endpointResolver =
            Substitute.For<IDynamicProducerEndpointResolver<TestProducerEndpoint>>();
        endpointResolver.RawName.Returns("dynamic-topic");
        TestProducerEndpointConfiguration configuration = new()
        {
            EndpointResolver = endpointResolver,
            MessageType = messageType!,
            Serializer = null!
        };

        Action act = configuration.Validate;

        act.ShouldThrow<BrokerConfigurationException>().Message
            .ShouldBe($"Invalid configuration for endpoint '{expectedName}'. Serializer is required.");
    }

    [Fact]
    public void Validate_ShouldThrow_WhenMessageTypeIsNull()
    {
        TestProducerEndpointConfiguration configuration = GetValidConfiguration() with { MessageType = null! };

        Action act = configuration.Validate;

        Exception exception = act.ShouldThrow<BrokerConfigurationException>();
        exception.Message.ShouldEndWith("MessageType is required.");
    }

    [Fact]
    public void Validate_ShouldThrow_WhenStrategyIsNull()
    {
        TestProducerEndpointConfiguration configuration = GetValidConfiguration() with { Strategy = null! };

        Action act = configuration.Validate;

        act.ShouldThrow<BrokerConfigurationException>();
    }

    [Fact]
    public void Validate_ShouldThrow_WhenChunkIsNotValid()
    {
        TestProducerEndpointConfiguration configuration = GetValidConfiguration() with { Chunk = new ProducerChunkSettings { Size = 0 } };

        Action act = configuration.Validate;

        act.ShouldThrow<BrokerConfigurationException>().Message.ShouldEndWith("Chunk.Size must be greater than or equal to 1.");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Validate_ShouldThrow_WhenUsingOutboxWithoutFriendlyName(string? friendlyName)
    {
        TestProducerEndpointConfiguration configuration = GetValidConfiguration() with
        {
            Strategy = new OutboxProduceStrategy(new InMemoryOutboxSettings()),
            FriendlyName = friendlyName
        };

        Action act = configuration.Validate;

        Exception exception = act.ShouldThrow<BrokerConfigurationException>();
        exception.Message.ShouldEndWith("FriendlyName is required when Strategy is OutboxProduceStrategy.");
    }

    private static TestProducerEndpointConfiguration GetValidConfiguration() => new("test");
}
