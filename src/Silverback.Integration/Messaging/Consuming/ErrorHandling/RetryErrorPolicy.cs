// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Messages;
using Silverback.Util;

namespace Silverback.Messaging.Consuming.ErrorHandling;

/// <summary>
///     This policy retries to process the message that previously failed to be to processed. An optional
///     delay can be specified.
/// </summary>
public record RetryErrorPolicy : ErrorPolicyBase
{
    internal RetryErrorPolicy()
    {
    }

    /// <summary>
    ///     Gets the delay to be applied to the first retry.
    /// </summary>
    public TimeSpan InitialDelay { get; init; } = TimeSpan.Zero;

    /// <summary>
    ///     Gets the increment to the delay to be applied at each retry.
    /// </summary>
    public TimeSpan DelayIncrement { get; init; } = TimeSpan.Zero;

    /// <summary>
    ///     Gets the factor to be applied to the delay to be applied at each retry.
    /// </summary>
    public double DelayFactor { get; init; } = 1.0;

    /// <summary>
    ///     Gets the maximum delay to be applied.
    /// </summary>
    public TimeSpan? MaxDelay { get; init; }

    /// <inheritdoc cref="ErrorPolicyBase.Validate" />
    public override void Validate()
    {
        base.Validate();

        if (InitialDelay < TimeSpan.Zero)
            throw new BrokerConfigurationException($"{nameof(RetryErrorPolicy)}.{nameof(InitialDelay)} must be greater than or equal to zero.");

        if (DelayIncrement < TimeSpan.Zero)
        {
            throw new BrokerConfigurationException(
                $"{nameof(RetryErrorPolicy)}.{nameof(DelayIncrement)} must be greater than or equal to zero.");
        }

        if (DelayFactor is not > 0)
            throw new BrokerConfigurationException($"{nameof(RetryErrorPolicy)}.{nameof(DelayFactor)} must be greater than zero.");

        if (MaxDelay <= TimeSpan.Zero)
            throw new BrokerConfigurationException($"{nameof(RetryErrorPolicy)}.{nameof(MaxDelay)} must be greater than zero.");
    }

    /// <inheritdoc cref="ErrorPolicyBase.BuildCore" />
    protected override ErrorPolicyImplementation BuildCore(IServiceProvider serviceProvider) =>
        new RetryErrorPolicyImplementation(
            InitialDelay,
            DelayIncrement,
            DelayFactor,
            MaxDelay,
            MaxFailedAttempts,
            ExcludedExceptions,
            IncludedExceptions,
            ApplyRule,
            MessageToPublishFactory,
            serviceProvider,
            serviceProvider.GetRequiredService<TimeProvider>(),
            serviceProvider.GetRequiredService<ISilverbackLogger<RetryErrorPolicy>>());

    private sealed class RetryErrorPolicyImplementation : ErrorPolicyImplementation
    {
        private readonly TimeSpan _initialDelay;

        private readonly TimeSpan _delayIncrement;

        private readonly double _delayFactor;

        private readonly TimeSpan? _maxDelay;

        private readonly TimeProvider _timeProvider;

        private readonly ISilverbackLogger<RetryErrorPolicy> _logger;

        public RetryErrorPolicyImplementation(
            TimeSpan initialDelay,
            TimeSpan delayIncrement,
            double delayFactor,
            TimeSpan? maxDelay,
            int? maxFailedAttempts,
            IReadOnlyCollection<Type> excludedExceptions,
            IReadOnlyCollection<Type> includedExceptions,
            Func<IInboundEnvelope, Exception, bool>? applyRule,
            Func<IInboundEnvelope, Exception, object?>? messageToPublishFactory,
            IServiceProvider serviceProvider,
            TimeProvider timeProvider,
            ISilverbackLogger<RetryErrorPolicy> logger)
            : base(
                maxFailedAttempts,
                excludedExceptions,
                includedExceptions,
                applyRule,
                messageToPublishFactory,
                serviceProvider,
                logger)
        {
            _initialDelay = initialDelay;
            _delayIncrement = delayIncrement;
            _delayFactor = delayFactor;
            _maxDelay = maxDelay;
            _timeProvider = timeProvider;
            _logger = logger;
        }

        internal override ValueTask InvokePolicyCallbacksAsync(
            ErrorPolicyCallbacksInvoker callbacksInvoker,
            IInboundEnvelope envelope,
            Exception exception) =>
            callbacksInvoker.InvokeAsync<IRetryErrorPolicyCallback>(callback => callback.OnRetryingMessageAsync(envelope, exception));

        protected override async Task<bool> ApplyPolicyAsync(
            ConsumerPipelineContext context,
            Exception exception)
        {
            Check.NotNull(context);
            Check.NotNull(exception);

            if (!await TryRollbackAsync(context, exception).ConfigureAwait(false))
            {
                context.Incarnation.RequestReconnect();
                return true;
            }

            // The delay is canceled by the stop and by the revocation of the partitions, which wait for this processing to complete, and by the
            // loss of the partitions. The message isn't retried until the consumer is started again or the partition is read again (by this or
            // another consumer).
            using CancellationTokenSource cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(
                context.StoppingToken,
                context.Incarnation.DelaysCancellationToken);

            await ApplyDelayAsync(context, cancellationTokenSource.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

            _logger.LogRetryProcessing(context.Envelope);

            return true;
        }

        [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Exception logged")]
        private async Task<bool> TryRollbackAsync(ConsumerPipelineContext context, Exception exception)
        {
            try
            {
                await context.TransactionManager.RollbackAsync(exception, stopConsuming: false).ConfigureAwait(false);

                return true;
            }
            catch (Exception ex)
            {
                _logger.LogRollbackToRetryFailed(context.Envelope, ex);
                return false;
            }
        }

        private Task ApplyDelayAsync(ConsumerPipelineContext context, CancellationToken cancellationToken)
        {
            int failedAttempts = context.Envelope.Headers.GetValueOrDefault<int>(DefaultMessageHeaders.FailedAttempts);

            TimeSpan delay = IncrementalDelayHelper.Compute(failedAttempts, _initialDelay, _delayIncrement, _delayFactor, _maxDelay);

            if (delay <= TimeSpan.Zero)
                return Task.CompletedTask;

            _logger.LogRetryDelayWaiting(context.Envelope, delay);

            return _timeProvider.DelayAsync(delay, cancellationToken);
        }
    }
}
