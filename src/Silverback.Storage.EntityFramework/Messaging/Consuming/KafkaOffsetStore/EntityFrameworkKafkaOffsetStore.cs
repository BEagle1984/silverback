// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.Extensions.DependencyInjection;
using Silverback.Messaging.Broker;
using Silverback.Storage;
using Silverback.Util;

namespace Silverback.Messaging.Consuming.KafkaOffsetStore;

/// <summary>
///     Stores the latest consumed offsets in EntityFramework.
/// </summary>
public class EntityFrameworkKafkaOffsetStore : IKafkaOffsetStore
{
    private const int MaxAttempts = 10;

    private readonly EntityFrameworkKafkaOffsetStoreSettings _settings;

    private readonly IServiceScopeFactory _serviceScopeFactory;

    /// <summary>
    ///     Initializes a new instance of the <see cref="EntityFrameworkKafkaOffsetStore" /> class.
    /// </summary>
    /// <param name="settings">
    ///     The offset store settings.
    /// </param>
    /// <param name="serviceScopeFactory">
    ///     The <see cref="IServiceScopeFactory" />.
    /// </param>
    public EntityFrameworkKafkaOffsetStore(EntityFrameworkKafkaOffsetStoreSettings settings, IServiceScopeFactory serviceScopeFactory)
    {
        _settings = Check.NotNull(settings);
        _serviceScopeFactory = Check.NotNull(serviceScopeFactory);
    }

    /// <inheritdoc cref="IKafkaOffsetStore.GetStoredOffsets" />
    public IReadOnlyCollection<KafkaOffset> GetStoredOffsets(string groupId)
    {
        using IServiceScope scope = _serviceScopeFactory.CreateScope();
        using DbContext dbContext = _settings.GetDbContext(scope.ServiceProvider);

        IQueryable<KafkaOffset> offsets = dbContext.Set<SilverbackStoredOffset>()
            .AsNoTracking()
            .Where(storedOffset => storedOffset.GroupId == groupId)
            .Select(storedOffset => new KafkaOffset(storedOffset.Topic, storedOffset.Partition, storedOffset.Offset));

        return [.. offsets];
    }

    /// <inheritdoc cref="IKafkaOffsetStore.StoreOffsetsAsync" />
    public async Task StoreOffsetsAsync(string groupId, IReadOnlyCollection<KafkaOffsetUpdate> offsets, ISilverbackContext? context = null)
    {
        Check.NotNull(offsets);

        using IServiceScope scope = _serviceScopeFactory.CreateScope();
        using DbContext dbContext = _settings.GetDbContext(scope.ServiceProvider, context);

        dbContext.UseTransactionIfAvailable(context);

        int attempt = 0;

        while (true)
        {
            attempt++;

            await ApplyUpdatesAsync(dbContext, groupId, offsets).ConfigureAwait(false);

            try
            {
                await dbContext.SaveChangesAsync().ConfigureAwait(false);
                return;
            }
            catch (DbUpdateConcurrencyException exception) when (attempt < MaxAttempts && GetUnsavedOffsets(dbContext, exception).Any())
            {
                // Another store changed the offset meanwhile: they are compared again
                dbContext.ChangeTracker.Clear();
            }
            catch (DbUpdateException exception) when (attempt < MaxAttempts && System.Transactions.Transaction.Current == null)
            {
                SilverbackStoredOffset[] addedOffsets =
                [
                    .. GetUnsavedOffsets(dbContext, exception)
                        .Where(entry => entry.State == EntityState.Added)
                        .Select(entry => entry.Entity)
                ];

                dbContext.ChangeTracker.Clear();

                // The offsets are compared again if another store inserted them meanwhile. Not in an ambient transaction, which can be doomed
                // by the failed statement.
                if (!await IsAnyStoredAsync(dbContext, addedOffsets).ConfigureAwait(false))
                    throw;
            }
        }
    }

    // Empty if something else failed after the offsets were saved (e.g. an interceptor of the DbContext, maybe with another DbContext): the
    // store isn't repeated. Which rows the exception reports doesn't matter, since some providers report another one than the refused one.
    private static IEnumerable<EntityEntry<SilverbackStoredOffset>> GetUnsavedOffsets(DbContext dbContext, DbUpdateException exception) =>
        exception.Entries.Any(entry => ReferenceEquals(entry.Context, dbContext))
            ? dbContext.ChangeTracker.Entries<SilverbackStoredOffset>().Where(entry => entry.State != EntityState.Unchanged)
            : [];

    private static async Task ApplyUpdatesAsync(
        DbContext dbContext,
        string groupId,
        IReadOnlyCollection<KafkaOffsetUpdate> offsets)
    {
        foreach (IGrouping<string, KafkaOffsetUpdate> updates in offsets.GroupBy(update => update.Offset.TopicPartition.Topic))
        {
            Dictionary<int, SilverbackStoredOffset> storedOffsets =
                await GetStoredOffsetsAsync(dbContext, groupId, updates.Key, updates).ConfigureAwait(false);

            foreach (KafkaOffsetUpdate update in updates)
            {
                int partition = update.Offset.TopicPartition.Partition.Value;
                long offset = update.Offset.Offset.Value;

                if (!storedOffsets.TryGetValue(partition, out SilverbackStoredOffset? storedOffset))
                {
                    storedOffset = new SilverbackStoredOffset
                    {
                        GroupId = groupId,
                        Topic = updates.Key,
                        Partition = partition,
                        Offset = offset
                    };

                    dbContext.Add(storedOffset);
                    storedOffsets.Add(partition, storedOffset);
                }
                else if (update.Replace || storedOffset.Offset < offset)
                {
                    storedOffset.Offset = offset;
                }
            }
        }
    }

    // Reads only the rows being stored, topic by topic, since the others can be locked by the transactions of other subscribers
    private static async Task<Dictionary<int, SilverbackStoredOffset>> GetStoredOffsetsAsync(
        DbContext dbContext,
        string groupId,
        string topic,
        IEnumerable<KafkaOffsetUpdate> updates)
    {
        int[] partitions = [.. updates.Select(update => update.Offset.TopicPartition.Partition.Value).Distinct()];

        List<SilverbackStoredOffset> storedOffsets = await dbContext.Set<SilverbackStoredOffset>()
            .AsTracking()
            .Where(storedOffset =>
                storedOffset.GroupId == groupId &&
                storedOffset.Topic == topic &&
                partitions.Contains(storedOffset.Partition))
            .ToListAsync()
            .ConfigureAwait(false);

        // The database might ignore the case, unlike Kafka: storing the second topic must fail, rather than overwrite the offset of the first
        return storedOffsets
            .Where(storedOffset => string.Equals(storedOffset.Topic, topic, StringComparison.Ordinal))
            .ToDictionary(storedOffset => storedOffset.Partition);
    }

    private static async Task<bool> IsAnyStoredAsync(DbContext dbContext, SilverbackStoredOffset[] addedOffsets)
    {
        foreach (SilverbackStoredOffset addedOffset in addedOffsets)
        {
            if (await FindAsync(dbContext, addedOffset.GroupId, addedOffset.Topic, addedOffset.Partition).ConfigureAwait(false) != null)
                return true;
        }

        return false;
    }

    private static ValueTask<SilverbackStoredOffset?> FindAsync(DbContext dbContext, string groupId, string topic, int partition) =>
        dbContext.FindAsync<SilverbackStoredOffset>(groupId, topic, partition);
}
