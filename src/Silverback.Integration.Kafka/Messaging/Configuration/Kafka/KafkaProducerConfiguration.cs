// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using Confluent.Kafka;
using Silverback.Collections;
using Silverback.Configuration;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Util;

namespace Silverback.Messaging.Configuration.Kafka;

/// <summary>
///     The <see cref="KafkaProducer" /> configuration.
/// </summary>
public sealed partial record KafkaProducerConfiguration : KafkaClientConfiguration<ProducerConfig>
{
    /// <summary>
    ///     Gets a value indicating whether delivery reports are enabled according to the explicit configuration and Kafka defaults.
    /// </summary>
    public bool AreDeliveryReportsEnabled => EnableDeliveryReports ?? true;

    /// <summary>
    ///     Gets a value indicating whether an exception must be thrown by the producer if the persistence is not acknowledge
    ///     by the broker. The default is <c>true</c>.
    /// </summary>
    public bool ThrowIfNotAcknowledged { get; init; } = true;

    /// <summary>
    ///     Gets a value indicating whether the producer has to be disposed and recreated if a <see cref="KafkaException" />
    ///     is thrown. This setting is ignored: the producer is disposed and recreated only after a fatal error.
    /// </summary>
    [Obsolete("This setting is ignored: the producer is disposed and recreated only after a fatal error. It will be removed in the next major version.")]
    public bool DisposeOnException { get; init; } = true;

    /// <summary>
    ///     Gets the flush operation timeout, which is the maximum time to wait for the pending messages to be acknowledged when the
    ///     producer is disconnected. The messages that aren't acknowledged within this timeout might or might not have been written and,
    ///     when the delivery reports are enabled, their produce operations fail. It must be greater than zero and less than or equal to
    ///     <see cref="int.MaxValue" /> milliseconds. The default is 30 seconds.
    /// </summary>
    public TimeSpan FlushTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    ///     Gets the transactions init operation timeout. The default is 30 seconds.
    /// </summary>
    public TimeSpan TransactionsInitTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    ///     Gets the transaction commit operation timeout. The default is 30 seconds.
    /// </summary>
    public TimeSpan TransactionCommitTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    ///     Gets the transaction abort operation timeout. The default is 30 seconds.
    /// </summary>
    public TimeSpan TransactionAbortTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    ///     Gets the timeout for sending the offset to the transaction. The default is 10 seconds.
    /// </summary>
    public TimeSpan SendOffsetToTransactionTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    ///     Gets the configured endpoints.
    /// </summary>
    public IValueReadOnlyCollection<KafkaProducerEndpointConfiguration> Endpoints { get; init; } = ValueReadOnlyCollection.Empty<KafkaProducerEndpointConfiguration>();

    /// <summary>
    ///     Gets a value indicating whether the persistence status will be returned as part of the
    ///     delivery reports according to the explicit configuration and Kafka defaults.
    /// </summary>
    internal bool ArePersistenceStatusReportsEnabled => AreDeliveryReportsEnabled;

    /// <summary>
    ///     Gets a value indicating whether a <see cref="TransactionalId" /> has been specified.
    /// </summary>
    internal bool IsTransactional => !string.IsNullOrEmpty(TransactionalId);

    /// <summary>
    ///     Gets the callbacks registered for this producer.
    /// </summary>
    internal IValueReadOnlyCollection<BrokerCallbackRegistration> Callbacks { get; init; } =
        ValueReadOnlyCollection.Empty<BrokerCallbackRegistration>();

    /// <inheritdoc cref="IValidatableSettings.Validate" />
    public override void Validate()
    {
        base.Validate();

        if (Endpoints == null || Endpoints.Count == 0)
            throw new BrokerConfigurationException("At least one endpoint is required.");

        Endpoints.ForEach(endpoint => endpoint.Validate());

        if (ThrowIfNotAcknowledged && !ArePersistenceStatusReportsEnabled)
            throw new BrokerConfigurationException($"{nameof(ThrowIfNotAcknowledged)} cannot be true when {nameof(EnableDeliveryReports)} is false.");

        if (FlushTimeout <= TimeSpan.Zero)
            throw new BrokerConfigurationException($"{nameof(FlushTimeout)} must be greater than zero.");

        if (FlushTimeout.TotalMilliseconds > int.MaxValue)
            throw new BrokerConfigurationException($"{nameof(FlushTimeout)} must be less than or equal to Int32.MaxValue milliseconds.");

        if (TransactionsInitTimeout <= TimeSpan.Zero)
            throw new BrokerConfigurationException($"{nameof(TransactionsInitTimeout)} must be greater than zero.");

        if (TransactionCommitTimeout <= TimeSpan.Zero)
            throw new BrokerConfigurationException($"{nameof(TransactionCommitTimeout)} must be greater than zero.");

        if (TransactionAbortTimeout <= TimeSpan.Zero)
            throw new BrokerConfigurationException($"{nameof(TransactionAbortTimeout)} must be greater than zero.");

        if (SendOffsetToTransactionTimeout <= TimeSpan.Zero)
            throw new BrokerConfigurationException($"{nameof(SendOffsetToTransactionTimeout)} must be greater than zero.");
    }

    internal override ProducerConfig ToConfluentConfig()
    {
        ProducerConfig confluentConfig = MapCore();

        // These properties are not exposed and hardcoded
        confluentConfig.EnableBackgroundPoll = true; // the background thread is needed
        confluentConfig.DeliveryReportFields = "key,status"; // limit to key and status since no other field is needed or forwarded

        return confluentConfig;
    }
}
