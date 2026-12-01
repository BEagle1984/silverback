// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Consuming.Transaction;
using Silverback.Util;

namespace Silverback.Messaging.Transactions;

/// <summary>
///     Adds the <see cref="InitKafkaTransaction" /> method to the <see cref="SilverbackContext" />.
/// </summary>
public static class SilverbackContextKafkaTransactionExtensions
{
    private static readonly Guid KafkaTransactionObjectTypeId = new("638570b5-501f-4963-992a-3c6c1c465f51");

    /// <summary>
    ///     Initializes the Kafka transaction.
    /// </summary>
    /// <param name="context">
    ///     The <see cref="ISilverbackContext" />.
    /// </param>
    /// <param name="transactionalIdSuffix">
    ///     The optional suffix to be appended to the transactional Id. This must be used to allow multiple concurrent transactions.
    /// </param>
    /// <returns>
    ///     The created <see cref="IKafkaTransaction" />.
    /// </returns>
    /// <exception cref="InvalidOperationException">
    ///     A Kafka transaction has already been initialized in the context and not disposed yet.
    /// </exception>
    public static IKafkaTransaction InitKafkaTransaction(this ISilverbackContext context, string? transactionalIdSuffix = null)
    {
        Check.NotNull(context);

        // The found context is never null (see ISilverbackContext.TryGetObject)
        if (context.TryGetConsumerPipelineContext(out ConsumerPipelineContext? consumerPipelineContext) &&
            consumerPipelineContext!.Consumer is KafkaConsumer kafkaConsumer &&
            kafkaConsumer.Configuration.ProcessPartitionsIndependently &&
            consumerPipelineContext.Envelope.BrokerMessageIdentifier is KafkaOffset offset)
        {
            transactionalIdSuffix = $"{transactionalIdSuffix}|{offset.TopicPartition.Topic}[{offset.TopicPartition.Partition.Value}]";
        }

        return new KafkaTransaction(context, transactionalIdSuffix);
    }

    internal static void AddKafkaTransaction(this ISilverbackContext context, KafkaTransaction kafkaTransaction) =>
        Check.NotNull(context).AddObject(KafkaTransactionObjectTypeId, kafkaTransaction);

    internal static void ClearKafkaTransaction(this ISilverbackContext context) =>
        Check.NotNull(context).RemoveObject(KafkaTransactionObjectTypeId);

    internal static KafkaTransaction GetKafkaTransaction(this ISilverbackContext context) =>
        Check.NotNull(context).GetObject<KafkaTransaction>(KafkaTransactionObjectTypeId);
}
