// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Silverback.Messaging.Broker;
using Silverback.Util;

namespace Silverback.Messaging.HealthChecks;

/// <inheritdoc cref="IConsumersHealthCheckService" />
public class ConsumersHealthCheckService : IConsumersHealthCheckService
{
    private readonly IConsumerCollection _consumerCollection;

    private readonly TimeProvider _timeProvider;

    private bool _applicationIsStopping;

    /// <summary>
    ///     Initializes a new instance of the <see cref="ConsumersHealthCheckService" /> class.
    /// </summary>
    /// <param name="consumerCollection">
    ///     The collection holding a reference to all consumers.
    /// </param>
    /// <param name="applicationLifetime">
    ///     The <see cref="IHostApplicationLifetime" /> used to track the application shutdown.
    /// </param>
    /// <param name="timeProvider">
    ///     The <see cref="TimeProvider" /> used to check whether the grace period elapsed.
    /// </param>
    public ConsumersHealthCheckService(
        IConsumerCollection consumerCollection,
        IHostApplicationLifetime applicationLifetime,
        TimeProvider timeProvider)
    {
        _consumerCollection = Check.NotNull(consumerCollection);
        Check.NotNull(applicationLifetime);
        _timeProvider = Check.NotNull(timeProvider);

        applicationLifetime.ApplicationStopping.Register(() => _applicationIsStopping = true);
    }

    /// <inheritdoc cref="IConsumersHealthCheckService.GetDisconnectedConsumersAsync" />
    public Task<IReadOnlyCollection<IConsumer>> GetDisconnectedConsumersAsync(ConsumerStatus minStatus, TimeSpan gracePeriod)
    {
        // The check is skipped when the application is shutting down, because all consumers will be
        // disconnected and since the shutdown could take a while we don't want to report the application
        // as unhealthy.
        if (_applicationIsStopping)
            return Task.FromResult((IReadOnlyCollection<IConsumer>)[]);

        IReadOnlyCollection<IConsumer> disconnectedConsumers =
            [.. _consumerCollection.Where(consumer => IsDisconnected(consumer, minStatus, gracePeriod))];

        return Task.FromResult(disconnectedConsumers);
    }

    private bool IsDisconnected(IConsumer consumer, ConsumerStatus minStatus, TimeSpan gracePeriod) =>
        consumer.StatusInfo.Status < minStatus &&
        (gracePeriod == TimeSpan.Zero || consumer.StatusInfo.History.Count == 0 || GracePeriodElapsed(consumer, gracePeriod));

    private bool GracePeriodElapsed(IConsumer consumer, TimeSpan gracePeriod) =>
        consumer.StatusInfo.History.Last().Timestamp <= _timeProvider.GetUtcNow().UtcDateTime.Subtract(gracePeriod);
}
