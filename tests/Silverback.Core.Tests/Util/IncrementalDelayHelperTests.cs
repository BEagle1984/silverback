// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using Shouldly;
using Silverback.Util;
using Xunit;

namespace Silverback.Tests.Core.Util;

public class IncrementalDelayHelperTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void Compute_ShouldReturnInitialDelay_WhenFirstRetry(int failedAttempts)
    {
        TimeSpan initialDelay = TimeSpan.FromSeconds(42);

        TimeSpan delay = IncrementalDelayHelper.Compute(
            failedAttempts,
            initialDelay,
            TimeSpan.FromSeconds(42),
            42.0,
            null);

        delay.ShouldBe(initialDelay);
    }

    [Theory]
    [InlineData(1, 42)]
    [InlineData(2, 84)]
    [InlineData(3, 126)]
    public void Compute_ShouldIncrementDelay(int failedAttempts, int expectedDelay)
    {
        TimeSpan initialDelay = TimeSpan.FromSeconds(42);
        TimeSpan delayIncrement = TimeSpan.FromSeconds(42);

        TimeSpan delay = IncrementalDelayHelper.Compute(
            failedAttempts,
            initialDelay,
            delayIncrement,
            1.0,
            null);

        delay.TotalSeconds.ShouldBe(expectedDelay);
    }

    [Theory]
    [InlineData(1, 42)]
    [InlineData(2, 105)]
    [InlineData(3, 262.5)]
    public void Compute_ShouldApplyDelayFactor(int failedAttempts, double expectedDelay)
    {
        TimeSpan initialDelay = TimeSpan.FromSeconds(42);
        double delayFactor = 2.5;

        TimeSpan delay = IncrementalDelayHelper.Compute(
            failedAttempts,
            initialDelay,
            TimeSpan.Zero,
            delayFactor,
            null);

        delay.TotalSeconds.ShouldBe(expectedDelay);
    }

    [Fact]
    public void Compute_ShouldReturnMaxDelay_WhenMaxDelayExceeded()
    {
        TimeSpan initialDelay = TimeSpan.FromSeconds(42);
        TimeSpan delayIncrement = TimeSpan.FromSeconds(10);
        TimeSpan maxDelay = TimeSpan.FromSeconds(100);
        int failedAttempts = 10;

        TimeSpan delay = IncrementalDelayHelper.Compute(
            failedAttempts,
            initialDelay,
            delayIncrement,
            1.0,
            maxDelay);

        delay.ShouldBe(maxDelay);
    }

    [Fact]
    public void Compute_ShouldReturnComputedValue_WhenMaxDelayNotExceeded()
    {
        TimeSpan initialDelay = TimeSpan.FromSeconds(42);
        TimeSpan delayIncrement = TimeSpan.FromSeconds(10);
        TimeSpan maxDelay = TimeSpan.FromSeconds(200);
        int failedAttempts = 11;

        TimeSpan delay = IncrementalDelayHelper.Compute(
            failedAttempts,
            initialDelay,
            delayIncrement,
            1.0,
            maxDelay);

        delay.ShouldBe(TimeSpan.FromSeconds(142));
    }

    [Fact]
    public void Compute_ShouldReturnComputedValue_WhenMaxDelayIsNull()
    {
        TimeSpan initialDelay = TimeSpan.FromSeconds(42);
        TimeSpan delayIncrement = TimeSpan.FromSeconds(10);
        TimeSpan? maxDelay = null;
        int failedAttempts = 11;

        TimeSpan delay = IncrementalDelayHelper.Compute(
            failedAttempts,
            initialDelay,
            delayIncrement,
            1.0,
            maxDelay);

        delay.ShouldBe(TimeSpan.FromSeconds(142));
    }

    [Fact]
    public void Compute_ShouldRoundToNearestTick()
    {
        TimeSpan delay = IncrementalDelayHelper.Compute(
            2,
            TimeSpan.FromTicks(5),
            TimeSpan.Zero,
            1.5,
            null);

        delay.ShouldBe(TimeSpan.FromTicks(8));
    }

    [Theory]
    [InlineData(2.0)]
    [InlineData(3.0)]
    [InlineData(10.0)]
    public void Compute_ShouldReturnZero_WhenDelayIsZeroAndFactorOverflows(double delayFactor)
    {
        TimeSpan delay = IncrementalDelayHelper.Compute(
            2000,
            TimeSpan.Zero,
            TimeSpan.Zero,
            delayFactor,
            null);

        delay.ShouldBe(TimeSpan.Zero);
    }

    [Theory]
    [InlineData(50)]
    [InlineData(2000)]
    [InlineData(int.MaxValue)]
    public void Compute_ShouldReturnMaxDelay_WhenDelayOverflows(int failedAttempts)
    {
        TimeSpan maxDelay = TimeSpan.FromSeconds(30);

        TimeSpan delay = IncrementalDelayHelper.Compute(
            failedAttempts,
            TimeSpan.FromMilliseconds(100),
            TimeSpan.FromDays(1),
            2.0,
            maxDelay);

        delay.ShouldBe(maxDelay);
    }

    [Fact]
    public void Compute_ShouldReturnMaxValue_WhenDelayOverflowsAndMaxDelayIsNull()
    {
        TimeSpan delay = IncrementalDelayHelper.Compute(
            2000,
            TimeSpan.FromMilliseconds(100),
            TimeSpan.Zero,
            2.0,
            null);

        delay.ShouldBe(TimeSpan.MaxValue);
    }
}
