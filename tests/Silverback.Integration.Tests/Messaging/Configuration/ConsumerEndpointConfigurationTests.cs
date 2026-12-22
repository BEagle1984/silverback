// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using Shouldly;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Sequences.Batch;
using Silverback.Messaging.Sequences.Chunking;
using Silverback.Tests.Types;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Configuration;

public class ConsumerEndpointConfigurationTests
{
    [Fact]
    public void Validate_ShouldNotThrow_WhenIsValid()
    {
        TestConsumerEndpointConfiguration configuration = GetValidConfiguration();

        Action act = configuration.Validate;

        act.ShouldNotThrow();
    }

    [Fact]
    public void Validate_ShouldThrow_WhenDeserializerIsNull()
    {
        TestConsumerEndpointConfiguration configuration = GetValidConfiguration() with { Deserializer = null! };

        Action act = configuration.Validate;

        act.ShouldThrow<BrokerConfigurationException>();
    }

    [Fact]
    public void Validate_ShouldThrow_WhenChunkIsNull()
    {
        TestConsumerEndpointConfiguration configuration = GetValidConfiguration() with { Chunk = null! };

        Action act = configuration.Validate;

        act.ShouldThrow<BrokerConfigurationException>();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Validate_ShouldThrow_WhenChunkTimeoutIsNotPositive(int milliseconds)
    {
        TestConsumerEndpointConfiguration configuration = GetValidConfiguration() with
        {
            Chunk = new ConsumerChunkSettings { Timeout = TimeSpan.FromMilliseconds(milliseconds) }
        };

        Action act = configuration.Validate;

        act.ShouldThrow<BrokerConfigurationException>().Message.ShouldBe("Chunk.Timeout must be greater than zero.");
    }

    [Fact]
    public void Validate_ShouldThrow_WhenChunkTimeoutExceedsInt32MaxValueMilliseconds()
    {
        TestConsumerEndpointConfiguration configuration = GetValidConfiguration() with
        {
            Chunk = new ConsumerChunkSettings { Timeout = TimeSpan.FromMilliseconds(int.MaxValue + 1.0) }
        };

        Action act = configuration.Validate;

        act.ShouldThrow<BrokerConfigurationException>().Message
            .ShouldBe("Chunk.Timeout must be less than or equal to Int32.MaxValue milliseconds.");
    }

    [Fact]
    public void Validate_ShouldThrow_WhenErrorPolicyIsNull()
    {
        TestConsumerEndpointConfiguration configuration = GetValidConfiguration() with { ErrorPolicy = null! };

        Action act = configuration.Validate;

        act.ShouldThrow<BrokerConfigurationException>();
    }

    [Fact]
    public void Validate_ShouldThrow_WhenBothBatchAndStreamingAreEnabled()
    {
        TestConsumerEndpointConfiguration configuration = GetValidConfiguration() with
        {
            Batch = new BatchSettings(),
            AllowStreaming = true
        };

        Action act = configuration.Validate;

        act.ShouldThrow<BrokerConfigurationException>();
    }

    [Fact]
    public void Validate_ShouldThrow_WhenErrorPoliciesDefinedForStreaming()
    {
        TestConsumerEndpointConfiguration configuration = GetValidConfiguration() with
        {
            ErrorPolicy = new RetryErrorPolicyBuilder().Build(),
            AllowStreaming = true
        };

        Action act = configuration.Validate;

        act.ShouldThrow<BrokerConfigurationException>();
    }

    [Fact]
    public void EffectiveChunkTimeout_ShouldReturnDefault_WhenTimeoutIsNull()
    {
        TestConsumerEndpointConfiguration configuration = GetValidConfiguration();

        configuration.EffectiveChunkTimeout.ShouldBe(TimeSpan.FromMinutes(30));
    }

    [Fact]
    public void EffectiveChunkTimeout_ShouldReturnDefaultOfBroker_WhenOverridden()
    {
        CustomDefaultConsumerEndpointConfiguration configuration = new();

        configuration.EffectiveChunkTimeout.ShouldBe(TimeSpan.FromMinutes(5));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(int.MaxValue)]
    public void EffectiveChunkTimeout_ShouldReturnConfiguredTimeout(int milliseconds)
    {
        CustomDefaultConsumerEndpointConfiguration configuration = new()
        {
            Chunk = new ConsumerChunkSettings { Timeout = TimeSpan.FromMilliseconds(milliseconds) }
        };

        configuration.EffectiveChunkTimeout.ShouldBe(TimeSpan.FromMilliseconds(milliseconds));
    }

    private static TestConsumerEndpointConfiguration GetValidConfiguration() => new("test");

    private sealed record CustomDefaultConsumerEndpointConfiguration : ConsumerEndpointConfiguration
    {
        protected override TimeSpan DefaultChunkTimeout => TimeSpan.FromMinutes(5);
    }
}
