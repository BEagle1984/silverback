// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Data;
using System.Data.Common;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Silverback.Storage;

/// <summary>
///     Tells whether the <see cref="DbTransaction" /> of an enlisted <see cref="IStorageTransaction" /> can still be joined.
/// </summary>
/// <remarks>
///     A <see cref="DbTransaction" /> doesn't expose whether it was completed, and the providers behave differently once it was: its
///     connection isn't set or can't be read anymore, or only its isolation level can't be read. Once it was disposed, Npgsql even reuses the
///     same object for the next transaction of the connection, also if the connection was closed and opened again in the meantime. This is
///     noticed only if the connection was closed, or is another one.
/// </remarks>
internal sealed class EnlistedDbTransaction
{
    private static readonly ConditionalWeakTable<IStorageTransaction, EnlistedDbTransaction> EnlistedTransactions = [];

    // One per connection, for a single event handler to be registered, regardless of how many transactions are begun on it
    private static readonly ConditionalWeakTable<DbConnection, ClosuresCounter> ClosuresCounters = [];

    private readonly DbTransaction _transaction;

    private readonly DbConnection? _connection;

    private readonly ClosuresCounter? _closuresCounter;

    private readonly int _initialClosuresCount;

    private EnlistedDbTransaction(DbTransaction transaction)
    {
        _transaction = transaction;
        _connection = GetConnection(transaction);

        if (_connection == null)
            return;

        _closuresCounter = ClosuresCounters.GetValue(_connection, static connection => new ClosuresCounter(connection));
        _initialClosuresCount = _closuresCounter.Count;
    }

    /// <summary>
    ///     Starts tracking the specified transaction, if it wraps a <see cref="DbTransaction" />. To be called when it's enlisted.
    /// </summary>
    /// <param name="storageTransaction">
    ///     The transaction.
    /// </param>
    public static void Track(IStorageTransaction storageTransaction)
    {
        if (storageTransaction is { UnderlyingTransaction: DbTransaction dbTransaction })
            EnlistedTransactions.GetValue(storageTransaction, _ => new EnlistedDbTransaction(dbTransaction));
    }

    /// <summary>
    ///     Checks whether the specified transaction can still be joined.
    /// </summary>
    /// <param name="storageTransaction">
    ///     The transaction.
    /// </param>
    /// <returns>
    ///     <c>false</c> if the transaction was completed or its connection was closed, otherwise <c>true</c>. The transactions that aren't
    ///     a <see cref="DbTransaction" /> are always considered open.
    /// </returns>
    public static bool IsOpen(IStorageTransaction storageTransaction) =>
        !EnlistedTransactions.TryGetValue(storageTransaction, out EnlistedDbTransaction? enlistedTransaction) || enlistedTransaction.IsOpen();

    private static DbConnection? GetConnection(DbTransaction transaction)
    {
        try
        {
            return transaction.Connection;
        }
        catch (Exception exception) when (exception is InvalidOperationException or NotSupportedException)
        {
            return null;
        }
    }

    private bool IsOpen()
    {
        if (_connection == null || GetConnection(_transaction) != _connection || _closuresCounter!.Count != _initialClosuresCount)
            return false;

        try
        {
            _ = _transaction.IsolationLevel;
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private sealed class ClosuresCounter
    {
        private int _count;

        public ClosuresCounter(DbConnection connection)
        {
            connection.StateChange += (_, args) =>
            {
                if (args.CurrentState == ConnectionState.Closed)
                    Interlocked.Increment(ref _count);
            };
        }

        public int Count => _count;
    }
}
