// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Diagnostics.CodeAnalysis;
using Silverback.Util;

namespace Silverback.Storage;

/// <summary>
///     Adds the storage-specific methods to the <see cref="ISilverbackContext" />.
/// </summary>
public static class SilverbackContextStorageExtensions
{
    internal static readonly Guid StorageTransactionObjectTypeId = new("f6c8c224-392a-4d57-8344-46e190624e3c");

    /// <summary>
    ///     Specifies the transaction to be used for storage operations.
    /// </summary>
    /// <param name="context">
    ///     The <see cref="ISilverbackContext" />.
    /// </param>
    /// <param name="transaction">
    ///     The transaction.
    /// </param>
    /// <exception cref="InvalidOperationException">
    ///     A different transaction is already enlisted.
    /// </exception>
    public static void EnlistTransaction(this ISilverbackContext context, IStorageTransaction transaction)
    {
        Check.NotNull(context);

        // First, since the transaction must not stay enlisted if it can't be read
        EnlistedDbTransaction.Track(transaction);

        context.AddObject(StorageTransactionObjectTypeId, transaction);
    }

    /// <summary>
    ///     Gets the current storage transaction.
    /// </summary>
    /// <param name="context">
    ///     The <see cref="ISilverbackContext" />.
    /// </param>
    /// <returns>
    ///     The current <see cref="IStorageTransaction" /> or <c>null</c> if no transaction is set.
    /// </returns>
    public static IStorageTransaction? GetStorageTransaction(this ISilverbackContext context) =>
        Check.NotNull(context).TryGetStorageTransaction(out IStorageTransaction? transaction) ? transaction : null;

    /// <summary>
    ///     Checks whether a storage transaction is set and returns it.
    /// </summary>
    /// <param name="context">
    ///     The <see cref="ISilverbackContext" />.
    /// </param>
    /// <param name="transaction">
    ///     The transaction.
    /// </param>
    /// <returns>
    ///     A value indicating whether the transaction was found.
    /// </returns>
    public static bool TryGetStorageTransaction(
        this ISilverbackContext context,
        [NotNullWhen(true)] out IStorageTransaction? transaction) =>
        Check.NotNull(context).TryGetObject(StorageTransactionObjectTypeId, out transaction);

    /// <summary>
    ///     Clears the storage transaction.
    /// </summary>
    /// <param name="context">
    ///     The <see cref="ISilverbackContext" />.
    /// </param>
    public static void ClearStorageTransaction(this ISilverbackContext context) =>
        Check.NotNull(context).RemoveObject(StorageTransactionObjectTypeId);
}
