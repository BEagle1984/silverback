// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Silverback.Util;

internal static class TimeProviderExtensions
{
    /// <summary>
    ///     Waits for the specified delay, like <see cref="Task.Delay(TimeSpan, TimeProvider, CancellationToken)" />, but always resumes the
    ///     caller on a thread pool thread.
    /// </summary>
    /// <remarks>
    ///     <see cref="Task.Delay(TimeSpan, TimeProvider, CancellationToken)" /> can resume the caller synchronously on the thread canceling
    ///     the token, or (with a fake <see cref="TimeProvider" />) on any thread advancing or just reading the clock. That thread might hold
    ///     a lock, or the resumed code might wait for what it does next.
    /// </remarks>
    /// <param name="timeProvider">
    ///     The <see cref="TimeProvider" /> measuring the delay.
    /// </param>
    /// <param name="delay">
    ///     The delay to wait for.
    /// </param>
    /// <param name="cancellationToken">
    ///     A <see cref="CancellationToken" /> to observe while waiting.
    /// </param>
    /// <returns>
    ///     A <see cref="Task" /> representing the delay, which is already started when this method returns.
    /// </returns>
    public static Task DelayAsync(this TimeProvider timeProvider, TimeSpan delay, CancellationToken cancellationToken = default)
    {
        // Not awaited here, to throw synchronously if the delay is invalid: the returned task can only complete or be canceled
        Task delayTask = Task.Delay(delay, timeProvider, cancellationToken);

        return ResumeOnThreadPoolAsync(delayTask);
    }

    private static async Task ResumeOnThreadPoolAsync(Task delayTask)
    {
        await delayTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);

        // Throw if canceled
        await delayTask.ConfigureAwait(false);
    }
}
