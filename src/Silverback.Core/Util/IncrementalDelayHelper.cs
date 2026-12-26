// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;

namespace Silverback.Util;

internal static class IncrementalDelayHelper
{
    // The failed attempts include the one being retried: the first retry (1 failed attempt) is delayed by the initial delay, and the
    // increment and the factor are applied once per subsequent retry
    public static TimeSpan Compute(int failedAttempts, TimeSpan initialDelay, TimeSpan delayIncrement, double delayFactor, TimeSpan? maxDelay)
    {
        int previousRetries = Math.Max(failedAttempts - 1, 0);
        double baseTicks = initialDelay.Ticks + ((double)previousRetries * delayIncrement.Ticks);

        // The factor can grow to infinity, and zero multiplied by infinity is not a number
        if (baseTicks <= 0)
            return TimeSpan.Zero;

        double ticks = Math.Round(baseTicks * Math.Pow(delayFactor, previousRetries));
        TimeSpan limit = maxDelay ?? TimeSpan.MaxValue;

        // Compared before the conversion, since the ticks can exceed the range of a TimeSpan
        return ticks >= limit.Ticks ? limit : TimeSpan.FromTicks((long)ticks);
    }
}
