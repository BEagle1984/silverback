// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;

namespace Silverback.Messaging.Transactions;

/// <summary>
///     Represents a Kafka transaction.
/// </summary>
public interface IKafkaTransaction : IDisposable
{
    /// <summary>
    ///     Gets the suffix to be appended to the configured transactional id.
    /// </summary>
    /// <remarks>
    ///     This is used to enable multiple transactions per producer configuration.
    /// </remarks>
    string? TransactionalIdSuffix { get; }

    /// <summary>
    ///     Commits the transaction.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    ///     The transaction isn't pending, because no message has been produced in it or it has already been committed or aborted. Or the
    ///     consumed offsets are sent to the transaction, and the partition of any of the messages was lost while they were being processed.
    /// </exception>
    void Commit();

    /// <summary>
    ///     Aborts the transaction.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    ///     The transaction isn't pending, because no message has been produced in it or it has already been committed or aborted.
    /// </exception>
    void Abort();
}
