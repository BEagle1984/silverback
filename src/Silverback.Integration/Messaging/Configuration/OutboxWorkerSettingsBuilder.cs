// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using Silverback.Configuration;
using Silverback.Lock;
using Silverback.Messaging.Producing.TransactionalOutbox;
using Silverback.Util;

namespace Silverback.Messaging.Configuration;

/// <summary>
///     Builds the <see cref="OutboxWorkerSettings" />.
/// </summary>
public class OutboxWorkerSettingsBuilder
{
    private OutboxSettings? _outboxSettings;

    private TimeSpan? _interval;

    private TimeSpan? _initialRetryDelay;

    private TimeSpan? _retryDelayIncrement;

    private double? _retryDelayFactor;

    private TimeSpan? _maxRetryDelay;

    private bool? _enforceMessageOrder;

    private int? _batchSize;

    private Func<DistributedLockSettings?>? _lockSettingsProvider;

    /// <summary>
    ///     Specifies the <see cref="OutboxSettings" /> to be used by the outbox worker.
    /// </summary>
    /// <param name="outboxSettingsBuilderFunc">
    ///     A <see cref="Func{T}" /> that takes the <see cref="OutboxSettingsBuilder" /> and configures it.
    /// </param>
    /// <returns>
    ///     The <see cref="OutboxWorkerSettingsBuilder" /> so that additional calls can be chained.
    /// </returns>
    public OutboxWorkerSettingsBuilder ProcessOutbox(Func<OutboxSettingsBuilder, IOutboxSettingsImplementationBuilder> outboxSettingsBuilderFunc)
    {
        Check.NotNull(outboxSettingsBuilderFunc);

        _outboxSettings = outboxSettingsBuilderFunc.Invoke(new OutboxSettingsBuilder()).Build();
        return this;
    }

    /// <summary>
    ///     Sets the interval between the outbox worker executions. The default is 500 milliseconds.
    /// </summary>
    /// <param name="interval">
    ///     The interval between the outbox worker executions. Must be greater than or equal to <see cref="TimeSpan.Zero" />.
    /// </param>
    /// <returns>
    ///     The <see cref="OutboxWorkerSettingsBuilder" /> so that additional calls can be chained.
    /// </returns>
    public OutboxWorkerSettingsBuilder WithInterval(TimeSpan interval)
    {
        _interval = Check.Range(interval, TimeSpan.Zero, TimeSpan.MaxValue);
        return this;
    }

    /// <summary>
    ///     Specifies an initial delay before the first retry and an increment to be added at each subsequent retry. The delay is applied
    ///     when the outbox processing fails or none of the messages in a batch could be produced, and it is never shorter than the
    ///     interval.
    /// </summary>
    /// <param name="initialDelay">
    ///     The initial delay before the first retry. Must be greater than <see cref="TimeSpan.Zero" />.
    /// </param>
    /// <param name="delayIncrement">
    ///     The increment to be added at each subsequent retry. Must be greater than <see cref="TimeSpan.Zero" />.
    /// </param>
    /// <param name="maxDelay">
    ///     The maximum delay to be applied. If specified, must be greater than <see cref="TimeSpan.Zero" />.
    /// </param>
    /// <returns>
    ///     The <see cref="OutboxWorkerSettingsBuilder" /> so that additional calls can be chained.
    /// </returns>
    public OutboxWorkerSettingsBuilder WithIncrementalRetryDelay(TimeSpan initialDelay, TimeSpan delayIncrement, TimeSpan? maxDelay = null)
    {
        Check.GreaterThan(initialDelay, TimeSpan.Zero);
        Check.GreaterThan(delayIncrement, TimeSpan.Zero);
        Check.GreaterThan(maxDelay, TimeSpan.Zero);

        _initialRetryDelay = initialDelay;
        _retryDelayIncrement = delayIncrement;
        _retryDelayFactor = 1.0;
        _maxRetryDelay = maxDelay;

        return this;
    }

    /// <summary>
    ///     Specifies an initial delay before the first retry and a factor to be applied to the delay at each retry. The delay is applied
    ///     when the outbox processing fails or none of the messages in a batch could be produced, and it is never shorter than the
    ///     interval.
    /// </summary>
    /// <param name="initialDelay">
    ///     The initial delay before the first retry. Must be greater than <see cref="TimeSpan.Zero" />.
    /// </param>
    /// <param name="delayFactor">
    ///     The factor to be applied at each retry. Must be greater than zero.
    /// </param>
    /// <param name="maxDelay">
    ///     The maximum delay to be applied. If specified, must be greater than <see cref="TimeSpan.Zero" />.
    /// </param>
    /// <returns>
    ///     The <see cref="OutboxWorkerSettingsBuilder" /> so that additional calls can be chained.
    /// </returns>
    public OutboxWorkerSettingsBuilder WithExponentialRetryDelay(TimeSpan initialDelay, double delayFactor, TimeSpan? maxDelay = null)
    {
        Check.GreaterThan(initialDelay, TimeSpan.Zero);
        Check.GreaterThan(delayFactor, 0);
        Check.GreaterThan(maxDelay, TimeSpan.Zero);

        _initialRetryDelay = initialDelay;
        _retryDelayIncrement = TimeSpan.Zero;
        _retryDelayFactor = delayFactor;
        _maxRetryDelay = maxDelay;

        return this;
    }

    /// <summary>
    ///     Preserve the message ordering, meaning that a failure in the produce of a message will block the whole outbox.
    ///     This is the default.
    /// </summary>
    /// <returns>
    ///     The <see cref="OutboxWorkerSettingsBuilder" /> so that additional calls can be chained.
    /// </returns>
    public OutboxWorkerSettingsBuilder EnforceMessageOrder()
    {
        _enforceMessageOrder = true;
        return this;
    }

    /// <summary>
    ///     Don't strictly enforce the message ordering, meaning that a failure in the produce of a message will cause it to be temporary
    ///     skipped to try to produce the next message in the batch. The skipped messages are retried in the next iteration, which is
    ///     delayed by the retry delay only if none of the messages in the batch could be produced.
    /// </summary>
    /// <returns>
    ///     The <see cref="OutboxWorkerSettingsBuilder" /> so that additional calls can be chained.
    /// </returns>
    public OutboxWorkerSettingsBuilder DisableMessageOrderEnforcement()
    {
        _enforceMessageOrder = false;
        return this;
    }

    /// <summary>
    ///     Sets the number of messages to be retrieved from the outbox and processed at once. The default is 1000.
    /// </summary>
    /// <param name="batchSize">
    ///     The number of messages to be processed at once. Must be greater than or equal to 1.
    /// </param>
    /// <returns>
    ///     The <see cref="OutboxWorkerSettingsBuilder" /> so that additional calls can be chained.
    /// </returns>
    public OutboxWorkerSettingsBuilder WithBatchSize(int batchSize)
    {
        _batchSize = Check.Range(batchSize, 1, int.MaxValue);
        return this;
    }

    /// <summary>
    ///     Explicitly configure the settings for the optional <see cref="IDistributedLock" /> to be used to ensure that only one instance
    ///     is running at the same time. By default it will be automatically inferred from the outbox settings.
    /// </summary>
    /// <param name="lockSettingsBuilderFunc">
    ///     A <see cref="Func{T}" /> that takes the <see cref="DistributedLockSettingsBuilder" /> and configures it.
    /// </param>
    /// <returns>
    ///     The <see cref="OutboxWorkerSettingsBuilder" /> so that additional calls can be chained.
    /// </returns>
    public OutboxWorkerSettingsBuilder WithDistributedLock(Func<DistributedLockSettingsBuilder, IDistributedLockSettingsImplementationBuilder> lockSettingsBuilderFunc)
    {
        Check.NotNull(lockSettingsBuilderFunc);

        _lockSettingsProvider = () => lockSettingsBuilderFunc.Invoke(new DistributedLockSettingsBuilder()).Build();
        return this;
    }

    /// <summary>
    ///     Explicitly disable the distributed lock.
    /// </summary>
    /// <returns>
    ///     The <see cref="OutboxWorkerSettingsBuilder" /> so that additional calls can be chained.
    /// </returns>
    public OutboxWorkerSettingsBuilder WithoutDistributedLock()
    {
        _lockSettingsProvider = () => null;
        return this;
    }

    /// <summary>
    ///     Builds <see cref="OutboxWorkerSettings" />.
    /// </summary>
    /// <returns>
    ///     The <see cref="OutboxWorkerSettings" />.
    /// </returns>
    /// <exception cref="SilverbackConfigurationException">
    ///     <see cref="ProcessOutbox" /> hasn't been called, the distributed lock can't be inferred from the outbox settings, or the
    ///     settings are not valid.
    /// </exception>
    public OutboxWorkerSettings Build()
    {
        if (_outboxSettings == null)
            throw new SilverbackConfigurationException($"{nameof(OutboxWorkerSettings.Outbox)} is required. Call {nameof(ProcessOutbox)} to set it.");

        OutboxWorkerSettings workerSettings = _lockSettingsProvider == null
            ? new OutboxWorkerSettings(_outboxSettings)
            : new OutboxWorkerSettings(_outboxSettings, _lockSettingsProvider.Invoke());

        if (_interval.HasValue)
            workerSettings = workerSettings with { Interval = _interval.Value };

        if (_initialRetryDelay.HasValue)
        {
            workerSettings = workerSettings with
            {
                InitialRetryDelay = _initialRetryDelay.Value,
                RetryDelayIncrement = _retryDelayIncrement!.Value,
                RetryDelayFactor = _retryDelayFactor!.Value,
                MaxRetryDelay = _maxRetryDelay
            };
        }

        if (_enforceMessageOrder.HasValue)
            workerSettings = workerSettings with { EnforceMessageOrder = _enforceMessageOrder.Value };

        if (_batchSize.HasValue)
            workerSettings = workerSettings with { BatchSize = _batchSize.Value };

        workerSettings.Validate();

        return workerSettings;
    }
}
