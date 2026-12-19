// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Silverback.Util;
using Xunit;

namespace Silverback.Tests.Core.Util;

public class TimeProviderExtensionsTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task DelayAsync_ShouldCompleteOnceDelayElapsed()
    {
        FakeTimeProvider timeProvider = new();

        Task delayTask = timeProvider.DelayAsync(TimeSpan.FromMinutes(1));

        timeProvider.Advance(TimeSpan.FromMinutes(1) - TimeSpan.FromMilliseconds(1));
        await Task.Delay(50);
        delayTask.IsCompleted.ShouldBeFalse();

        timeProvider.Advance(TimeSpan.FromMilliseconds(1));
        await delayTask.WaitAsync(Timeout);
    }

    [Fact]
    public async Task DelayAsync_ShouldThrow_WhenCanceled()
    {
        using CancellationTokenSource cancellationTokenSource = new();

        Task delayTask = new FakeTimeProvider().DelayAsync(TimeSpan.FromMinutes(1), cancellationTokenSource.Token);
        await cancellationTokenSource.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => delayTask.WaitAsync(Timeout));
    }

    [Fact]
    public void DelayAsync_ShouldThrowSynchronously_WhenDelayIsTooLong() =>
        Should.Throw<ArgumentOutOfRangeException>(() => { _ = TimeProvider.System.DelayAsync(TimeSpan.FromDays(60)); });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DelayAsync_ShouldNotResumeOnThreadEndingDelay(bool cancel)
    {
        FakeTimeProvider timeProvider = new();
        using CancellationTokenSource cancellationTokenSource = new();
        using ManualResetEventSlim delayEnded = new();

        Task<bool> waitTask = DelayThenWaitAsync(timeProvider, delayEnded, cancellationTokenSource.Token);

        if (cancel)
            await cancellationTokenSource.CancelAsync();
        else
            timeProvider.Advance(TimeSpan.FromMinutes(1));

        delayEnded.Set();

        (await waitTask.WaitAsync(Timeout)).ShouldBeTrue();
    }

    private static async Task<bool> DelayThenWaitAsync(
        TimeProvider timeProvider,
        ManualResetEventSlim delayEnded,
        CancellationToken cancellationToken)
    {
        await timeProvider.DelayAsync(TimeSpan.FromMinutes(1), cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        return delayEnded.Wait(TimeSpan.FromSeconds(2), CancellationToken.None);
    }
}
