// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Threading;
using System.Threading.Tasks;
using Silverback.Diagnostics;
using Silverback.Lock;
using Silverback.Util;

namespace Silverback.Background;

/// <summary>
///     Extends the <see cref="DistributedBackgroundService" /> calling the execute method at regular
///     intervals. The distributed lock mechanism prevents concurrent executions.
/// </summary>
public abstract class RecurringDistributedBackgroundService : DistributedBackgroundService
{
    private readonly TimeSpan _interval;

    private readonly TimeProvider _timeProvider;

    private readonly ISilverbackLogger<RecurringDistributedBackgroundService> _logger;

    /// <summary>
    ///     Initializes a new instance of the <see cref="RecurringDistributedBackgroundService" /> class.
    /// </summary>
    /// <param name="interval">
    ///     The <see cref="TimeSpan" /> interval between each execution.
    /// </param>
    /// <param name="distributedLock">
    ///     The <see cref="IDistributedLock" />.
    /// </param>
    /// <param name="timeProvider">
    ///     The <see cref="TimeProvider" /> used to wait for the interval between the executions.
    /// </param>
    /// <param name="logger">
    ///     The <see cref="ISilverbackLogger" />.
    /// </param>
    protected RecurringDistributedBackgroundService(
        TimeSpan interval,
        IDistributedLock distributedLock,
        TimeProvider timeProvider,
        ISilverbackLogger<RecurringDistributedBackgroundService> logger)
        : base(distributedLock, logger)
    {
        _interval = interval;
        _timeProvider = Check.NotNull(timeProvider);
        _logger = logger;
    }

    /// <summary>
    ///     Gets a value indicating whether the execution of the recurring task is enabled (not paused).
    /// </summary>
    internal bool IsEnabled { get; private set; } = true;

    /// <summary>
    ///     Pauses the execution of the recurring task.
    /// </summary>
    public void Pause() => IsEnabled = false;

    /// <summary>
    ///     Resumes the execution of the previously paused recurring task.
    /// </summary>
    public void Resume() => IsEnabled = true;

    /// <inheritdoc cref="DistributedBackgroundService.AcquireLockAndExecuteAsync" />
    protected override async Task AcquireLockAndExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            DistributedLockHandle lockHandle = await DistributedLock.AcquireAsync(stoppingToken).ConfigureAwait(false);
            using CancellationTokenSource linkedCancellationTokenSource =
                CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, lockHandle.LockLostToken);

            await using (lockHandle)
            {
                try
                {
                    await ExecuteWhileLockedAsync(linkedCancellationTokenSource).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Ignored
                }
            }
        }

        _logger.LogRecurringBackgroundServiceStopped(this);
    }

    private async Task ExecuteWhileLockedAsync(CancellationTokenSource linkedCancellationTokenSource)
    {
        while (!linkedCancellationTokenSource.IsCancellationRequested)
        {
            if (IsEnabled)
            {
                await ExecuteLockedAsync(linkedCancellationTokenSource.Token).ConfigureAwait(false);

                if (linkedCancellationTokenSource.IsCancellationRequested)
                    break;

                await SleepAsync(_interval, _timeProvider, linkedCancellationTokenSource.Token).ConfigureAwait(false);
            }
            else
            {
                // Waits for the service to be resumed rather than for a time to elapse: polled in real time, to resume also while the
                // clock of an injected TimeProvider is frozen
                await SleepAsync(TimeSpan.FromMilliseconds(100), TimeProvider.System, linkedCancellationTokenSource.Token)
                    .ConfigureAwait(false);
            }
        }
    }

    private async Task SleepAsync(TimeSpan delay, TimeProvider timeProvider, CancellationToken stoppingToken)
    {
        if (delay <= TimeSpan.Zero)
            return;

        _logger.LogRecurringBackgroundServiceSleeping(this, delay);

        try
        {
            await timeProvider.DelayAsync(delay, stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Ignored
        }
    }
}
