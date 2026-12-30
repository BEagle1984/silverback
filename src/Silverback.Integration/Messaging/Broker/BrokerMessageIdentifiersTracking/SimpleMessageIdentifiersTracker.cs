// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Collections.Generic;

namespace Silverback.Messaging.Broker.BrokerMessageIdentifiersTracking;

/// <summary>
///     Keeps track of the identifiers (offsets or similar) of the messages being produced or consumed.
/// </summary>
public sealed class SimpleMessageIdentifiersTracker : IBrokerMessageIdentifiersTracker
{
    private readonly HashSet<IBrokerMessageIdentifier> _identifiers = [];

    // The identifiers are added by the reader, while the commit or the rollback of another sequence can read them (see
    // ConsumerPipelineContext.GetRollbackIdentifiers)
    private readonly System.Threading.Lock _lock = new();

    /// <inheritdoc cref="IBrokerMessageIdentifiersTracker.TrackIdentifier" />
    public void TrackIdentifier(IBrokerMessageIdentifier identifier)
    {
        lock (_lock)
        {
            _identifiers.Add(identifier);
        }
    }

    /// <inheritdoc cref="IBrokerMessageIdentifiersTracker.GetCommitIdentifiers" />
    public IReadOnlyCollection<IBrokerMessageIdentifier> GetCommitIdentifiers() => GetSnapshot();

    /// <inheritdoc cref="IBrokerMessageIdentifiersTracker.GetRollbackIdentifiers" />
    public IReadOnlyCollection<IBrokerMessageIdentifier> GetRollbackIdentifiers() => GetSnapshot();

    private IBrokerMessageIdentifier[] GetSnapshot()
    {
        lock (_lock)
        {
            return [.. _identifiers];
        }
    }
}
