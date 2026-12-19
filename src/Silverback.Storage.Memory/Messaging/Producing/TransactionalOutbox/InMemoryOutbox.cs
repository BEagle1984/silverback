// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Linq;
using Silverback.Util;

namespace Silverback.Messaging.Producing.TransactionalOutbox;

/// <summary>
///     The in-memory outbox.
/// </summary>
public class InMemoryOutbox
{
    private readonly List<StoredOutboxMessage> _storedOutboxMessages = [];

    private readonly System.Threading.Lock _syncLock = new();

    private readonly TimeProvider _timeProvider;

    /// <summary>
    ///     Initializes a new instance of the <see cref="InMemoryOutbox" /> class.
    /// </summary>
    /// <param name="timeProvider">
    ///     The <see cref="TimeProvider" /> used to compute the age of the messages.
    /// </param>
    public InMemoryOutbox(TimeProvider timeProvider)
    {
        _timeProvider = Check.NotNull(timeProvider);
    }

    /// <summary>
    ///     Gets the number of items in the storage.
    /// </summary>
    public int ItemsCount
    {
        get
        {
            lock (_syncLock)
            {
                return _storedOutboxMessages.Count;
            }
        }
    }

    /// <summary>
    ///     Gets a <see cref="TimeSpan" /> representing the time elapsed since the oldest message currently in the storage was written.
    /// </summary>
    /// <returns>
    ///     The <see cref="TimeSpan" /> representing the time elapsed since the oldest message currently in the storage was written.
    /// </returns>
    public TimeSpan GetMaxAge()
    {
        lock (_syncLock)
        {
            if (_storedOutboxMessages.Count == 0)
                return TimeSpan.Zero;

            return _timeProvider.GetUtcNow().UtcDateTime - _storedOutboxMessages.Min(item => item.InsertDateTime);
        }
    }

    /// <summary>
    ///     Gets the specified number of items from the storage, starting from the oldest.
    /// </summary>
    /// <param name="count">
    ///     Specifies the number of items to retrieve.
    /// </param>
    /// <returns>
    ///     The items.
    /// </returns>
    public IReadOnlyCollection<OutboxMessage> Get(int count)
    {
        lock (_syncLock)
        {
            return [.. _storedOutboxMessages.Take(count).Select(storedOutboxMessage => storedOutboxMessage.OutboxMessage)];
        }
    }

    /// <summary>
    ///     Adds the specified item to the storage.
    /// </summary>
    /// <param name="outboxMessage">
    ///     The message to add.
    /// </param>
    public void Add(OutboxMessage outboxMessage)
    {
        lock (_syncLock)
        {
            _storedOutboxMessages.Add(new StoredOutboxMessage(outboxMessage, _timeProvider.GetUtcNow().UtcDateTime));
        }
    }

    /// <summary>
    ///     Removes the specified items from the storage.
    /// </summary>
    /// <param name="outboxMessages">
    ///     The messages to remove.
    /// </param>
    public void Remove(IEnumerable<OutboxMessage> outboxMessages)
    {
        Check.NotNull(outboxMessages);

        lock (_syncLock)
        {
            foreach (OutboxMessage outboxMessage in outboxMessages)
            {
                int index = _storedOutboxMessages.FindIndex(storedOutboxMessage => storedOutboxMessage.OutboxMessage == outboxMessage);

                if (index >= 0)
                    _storedOutboxMessages.RemoveAt(index);
            }
        }
    }

    private sealed record StoredOutboxMessage(OutboxMessage OutboxMessage, DateTime InsertDateTime);
}
