// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using Shouldly;
using Silverback.Configuration;
using Silverback.Lock;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Producing.TransactionalOutbox;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Configuration;

public class OutboxWorkerSettingsBuilderTests
{
    [Fact]
    public void Build_ShouldReturnSettings()
    {
        OutboxWorkerSettingsBuilder builder = new();

        OutboxWorkerSettings settings = builder
            .ProcessOutbox(_ => new TestOutboxSettingsBuilder())
            .Build();

        settings.ShouldNotBeNull();
    }

    [Fact]
    public void Build_ShouldThrow_WhenOutboxSettingsNotSpecified()
    {
        OutboxWorkerSettingsBuilder builder = new();

        Action act = () => builder.Build();

        act.ShouldThrow<SilverbackConfigurationException>();
    }

    [Fact]
    public void Build_ShouldThrow_WhenSettingsAreNotValid()
    {
        OutboxWorkerSettingsBuilder builder = new OutboxWorkerSettingsBuilder()
            .ProcessOutbox(_ => new TestOutboxSettingsBuilder())
            .WithBatchSize(0);

        Action act = () => builder.Build();

        act.ShouldThrow<SilverbackConfigurationException>().Message.ShouldBe("BatchSize must be greater than or equal to 1.");
    }

    [Fact]
    public void ProcessOutbox_ShouldSetOutboxSettings()
    {
        OutboxWorkerSettingsBuilder builder = new();

        OutboxWorkerSettings settings = builder
            .ProcessOutbox(_ => new TestOutboxSettingsBuilder())
            .Build();

        settings.ShouldNotBeNull();
    }

    [Fact]
    public void WithInterval_ShouldSetInterval()
    {
        OutboxWorkerSettingsBuilder builder = new();

        OutboxWorkerSettings settings = builder
            .ProcessOutbox(_ => new TestOutboxSettingsBuilder())
            .WithInterval(TimeSpan.FromSeconds(42))
            .Build();

        settings.Interval.ShouldBe(TimeSpan.FromSeconds(42));
    }

    [Fact]
    public void WithIncrementalRetryDelay_ShouldSetInitialDelayAndIncrement()
    {
        OutboxWorkerSettingsBuilder builder = new();

        OutboxWorkerSettings settings = builder
            .ProcessOutbox(_ => new TestOutboxSettingsBuilder())
            .WithIncrementalRetryDelay(TimeSpan.FromMinutes(42), TimeSpan.FromDays(42))
            .Build();

        settings.InitialRetryDelay.ShouldBe(TimeSpan.FromMinutes(42));
        settings.RetryDelayIncrement.ShouldBe(TimeSpan.FromDays(42));
        settings.RetryDelayFactor.ShouldBe(1.0);
        settings.MaxRetryDelay.ShouldBeNull();
    }

    [Fact]
    public void WithIncrementalRetryDelay_ShouldSetInitialDelayAndIncrementAndMaxDelay()
    {
        OutboxWorkerSettingsBuilder builder = new();

        OutboxWorkerSettings settings = builder
            .ProcessOutbox(_ => new TestOutboxSettingsBuilder())
            .WithIncrementalRetryDelay(TimeSpan.FromMinutes(42), TimeSpan.FromDays(42), TimeSpan.FromHours(42))
            .Build();

        settings.InitialRetryDelay.ShouldBe(TimeSpan.FromMinutes(42));
        settings.RetryDelayIncrement.ShouldBe(TimeSpan.FromDays(42));
        settings.RetryDelayFactor.ShouldBe(1.0);
        settings.MaxRetryDelay.ShouldBe(TimeSpan.FromHours(42));
    }

    [Fact]
    public void WithExponentialRetryDelay_ShouldSetInitialDelayAndFactor()
    {
        OutboxWorkerSettingsBuilder builder = new();

        OutboxWorkerSettings settings = builder
            .ProcessOutbox(_ => new TestOutboxSettingsBuilder())
            .WithExponentialRetryDelay(TimeSpan.FromMinutes(42), 2.0)
            .Build();

        settings.InitialRetryDelay.ShouldBe(TimeSpan.FromMinutes(42));
        settings.RetryDelayIncrement.ShouldBe(TimeSpan.Zero);
        settings.RetryDelayFactor.ShouldBe(2.0);
        settings.MaxRetryDelay.ShouldBeNull();
    }

    [Fact]
    public void WithExponentialRetryDelay_ShouldSetInitialDelayAndFactorAndMaxDelay()
    {
        OutboxWorkerSettingsBuilder builder = new();

        OutboxWorkerSettings settings = builder
            .ProcessOutbox(_ => new TestOutboxSettingsBuilder())
            .WithExponentialRetryDelay(TimeSpan.FromMinutes(42), 2.0, TimeSpan.FromHours(42))
            .Build();

        settings.InitialRetryDelay.ShouldBe(TimeSpan.FromMinutes(42));
        settings.RetryDelayIncrement.ShouldBe(TimeSpan.Zero);
        settings.RetryDelayFactor.ShouldBe(2.0);
        settings.MaxRetryDelay.ShouldBe(TimeSpan.FromHours(42));
    }

    [Fact]
    public void EnforceMessageOrder_ShouldSetEnforceMessageOrder()
    {
        OutboxWorkerSettingsBuilder builder = new();

        OutboxWorkerSettings settings = builder
            .ProcessOutbox(_ => new TestOutboxSettingsBuilder())
            .EnforceMessageOrder()
            .Build();

        settings.EnforceMessageOrder.ShouldBeTrue();
    }

    [Fact]
    public void DisableMessageOrderEnforcement_ShouldSetEnforceMessageOrder()
    {
        OutboxWorkerSettingsBuilder builder = new();

        OutboxWorkerSettings settings = builder
            .ProcessOutbox(_ => new TestOutboxSettingsBuilder())
            .DisableMessageOrderEnforcement()
            .Build();

        settings.EnforceMessageOrder.ShouldBeFalse();
    }

    [Fact]
    public void WithBatchSize_ShouldSetBatchSize()
    {
        OutboxWorkerSettingsBuilder builder = new();

        OutboxWorkerSettings settings = builder
            .ProcessOutbox(_ => new TestOutboxSettingsBuilder())
            .WithBatchSize(42)
            .Build();

        settings.BatchSize.ShouldBe(42);
    }

    [Fact]
    public void WithDistributedLock_ShouldSetDistributedLock()
    {
        OutboxWorkerSettingsBuilder builder = new();

        OutboxWorkerSettings settings = builder
            .ProcessOutbox(_ => new TestOutboxSettingsBuilder())
            .WithDistributedLock(_ => new TestLockSettingsBuilder())
            .Build();

        settings.DistributedLock.ShouldBeOfType<TestLockSettings>();
    }

    [Fact]
    public void WithoutDistributedLock_ShouldSetDistributedLock()
    {
        OutboxWorkerSettingsBuilder builder = new();

        OutboxWorkerSettings settings = builder
            .ProcessOutbox(_ => new TestOutboxSettingsBuilder())
            .WithoutDistributedLock()
            .Build();

        settings.DistributedLock.ShouldBeNull();
    }

    private record TestOutboxSettings : OutboxSettings
    {
        public override DistributedLockSettings GetCompatibleLockSettings() => new TestLockSettings();
    }

    private record TestLockSettings() : DistributedLockSettings("test");

    private class TestOutboxSettingsBuilder : IOutboxSettingsImplementationBuilder
    {
        public OutboxSettings Build() => new TestOutboxSettings();
    }

    private class TestLockSettingsBuilder : IDistributedLockSettingsImplementationBuilder
    {
        public DistributedLockSettings Build() => new TestLockSettings();
    }
}
