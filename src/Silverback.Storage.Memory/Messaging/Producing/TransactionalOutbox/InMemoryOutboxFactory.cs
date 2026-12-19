// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Concurrent;

namespace Silverback.Messaging.Producing.TransactionalOutbox;

/// <summary>
///     The in-memory outbox factory.
/// </summary>
public sealed class InMemoryOutboxFactory
{
    private readonly ConcurrentDictionary<OutboxSettings, InMemoryOutbox> _outboxes = new();

    /// <summary>
    ///     Gets the outbox matching the specified settings.
    /// </summary>
    /// <param name="settings">
    ///     The outbox settings.
    /// </param>
    /// <param name="timeProvider">
    ///     The <see cref="TimeProvider" /> used to compute the age of the messages. It is ignored if the outbox was already created.
    /// </param>
    /// <returns>
    ///     The <see cref="InMemoryOutbox" />.
    /// </returns>
    public InMemoryOutbox GetOutbox(OutboxSettings settings, TimeProvider timeProvider) =>
        _outboxes.GetOrAdd(settings, _ => new InMemoryOutbox(timeProvider));
}
