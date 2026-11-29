// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Silverback.Messaging.Configuration.Kafka;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Testing.Messaging.Configuration.Kafka;

public class MockedKafkaOptionsBuilderTests
{
    private readonly MockedKafkaOptions _options = new();

    private readonly MockedKafkaOptionsBuilder _builder;

    public MockedKafkaOptionsBuilderTests()
    {
        ServiceCollection services = [];
        services.AddSingleton<IMockedKafkaOptions>(_options);

        _builder = new MockedKafkaOptionsBuilder(services);
    }

    [Fact]
    public void MockedKafkaOptions_ShouldReturnRegisteredOptions() => _builder.MockedKafkaOptions.ShouldBeSameAs(_options);

    [Fact]
    public void MockedKafkaOptions_ShouldThrow_WhenOptionsNotRegistered()
    {
        MockedKafkaOptionsBuilder builder = new(new ServiceCollection());

        Should.Throw<InvalidOperationException>(() => builder.WithDefaultPartitionsCount(1));
    }

    [Fact]
    public void WithDefaultPartitionsCount_ShouldSetDefaultPartitionsCount()
    {
        IMockedKafkaOptionsBuilder result = _builder.WithDefaultPartitionsCount(42);

        result.ShouldBeSameAs(_builder);
        _options.DefaultPartitionsCount.ShouldBe(42);
    }

    [Fact]
    public void WithPartitionsCount_ShouldSetPartitionsCountPerTopic()
    {
        IMockedKafkaOptionsBuilder result = _builder
            .WithPartitionsCount("topic1", 1)
            .WithPartitionsCount("topic2", 2)
            .WithPartitionsCount("topic1", 3);

        result.ShouldBeSameAs(_builder);
        _options.TopicPartitionsCount.Count.ShouldBe(2);
        _options.TopicPartitionsCount["topic1"].ShouldBe(3);
        _options.TopicPartitionsCount["topic2"].ShouldBe(2);
        _options.DefaultPartitionsCount.ShouldBe(5);
    }

    [Theory]
    [InlineData(1000)]
    [InlineData(null)]
    public void OverrideAutoCommitIntervalMs_ShouldSetOverriddenAutoCommitInterval(int? intervalMs)
    {
        IMockedKafkaOptionsBuilder result = _builder.OverrideAutoCommitIntervalMs(intervalMs);

        result.ShouldBeSameAs(_builder);
        _options.OverriddenAutoCommitIntervalMs.ShouldBe(intervalMs);
    }

    [Fact]
    public void DelayPartitionsAssignment_ShouldSetPartitionsAssignmentDelay()
    {
        IMockedKafkaOptionsBuilder result = _builder.DelayPartitionsAssignment(TimeSpan.FromSeconds(3));

        result.ShouldBeSameAs(_builder);
        _options.PartitionsAssignmentDelay.ShouldBe(TimeSpan.FromSeconds(3));
    }
}
