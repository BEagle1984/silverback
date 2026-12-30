// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Sequences.Unbounded;
using Silverback.Util;

namespace Silverback.Messaging.Sequences;

internal sealed class SequenceStore : ISequenceStore
{
    private readonly Guid _id = Guid.NewGuid();

    // Locked because the store is also accessed outside the consume loop (e.g., when stopping or aborting), and enumerated through
    // a snapshot, since a sequence can be added or removed while it is enumerated
    private readonly Dictionary<string, ISequence> _store = [];

    private readonly System.Threading.Lock _storeLock = new();

    private readonly ISilverbackLogger _logger;

    private readonly Func<bool>? _isReadingCanceled;

    public SequenceStore(ISilverbackLogger logger, Func<bool>? isReadingCanceled = null)
    {
        _logger = logger;
        _isReadingCanceled = isReadingCanceled;
    }

    // The reading of the channel owning the store was canceled (e.g. to stop the consumer, roll back or revoke the partition): the
    // messages being processed are consumed again (or by another consumer) and must not start new sequences
    public bool IsReadingCanceled => _isReadingCanceled?.Invoke() ?? false;

    // The current life of the channel owning the store, or null if the channel isn't reading yet
    public ChannelIncarnation? Incarnation { get; set; }

    public int Count
    {
        get
        {
            lock (_storeLock)
            {
                return _store.Count;
            }
        }
    }

    public bool IsDisposed { get; private set; }

    public ValueTask<TSequence?> GetAsync<TSequence>(string sequenceId, bool matchPrefix = false)
        where TSequence : class, ISequence
    {
        Check.ThrowObjectDisposedIf(IsDisposed, this);

        ISequence? sequence;

        lock (_storeLock)
        {
            if (matchPrefix)
            {
                sequence = _store.FirstOrDefault(keyValuePair => keyValuePair.Key.StartsWith(sequenceId, StringComparison.Ordinal)).Value;
            }
            else
            {
                _store.TryGetValue(sequenceId, out sequence);
            }
        }

        // It takes no other message: the next one with the same identifier starts another sequence, or its beginning is missing. This doesn't
        // apply to the batches and the unbounded sequences, which are looked up by their prefix.
        if (!matchPrefix && sequence is ISequenceImplementation { IsCompletedByTimeout: true })
            return ValueTask.FromResult<TSequence?>(null);

        if (sequence is ISequenceImplementation sequenceImpl)
            sequenceImpl.SetIsNew(false);

        return ValueTask.FromResult((TSequence?)sequence);
    }

    public async ValueTask<TSequence> AddAsync<TSequence>(TSequence sequence)
        where TSequence : class, ISequence
    {
        Check.NotNull(sequence);
        Check.ThrowObjectDisposedIf(IsDisposed, this);

        _logger.LogSequenceAddedToStore(sequence, _id);

        ISequence? oldSequence;

        lock (_storeLock)
        {
            _store.TryGetValue(sequence.SequenceId, out oldSequence);
        }

        // The processing of a complete sequence isn't awaited: the reader must go on, for the other pending sequences to get their messages
        if (oldSequence != null)
            await oldSequence.AbortIfIncompleteAsync().ConfigureAwait(false);

        lock (_storeLock)
        {
            _store[sequence.SequenceId] = sequence;
        }

        return sequence;
    }

    public ValueTask RemoveAsync(ISequence sequence)
    {
        Check.NotNull(sequence);

        lock (_storeLock)
        {
            if (!_store.TryGetValue(sequence.SequenceId, out ISequence? storedSequence) || storedSequence != sequence)
                return default;

            _store.Remove(sequence.SequenceId);
        }

        _logger.LogSequenceRemovedFromStore(sequence.SequenceId, _id);

        return default;
    }

    public IReadOnlyCollection<ISequence> GetPendingSequences(bool includeUnbounded = false) =>
        [.. GetSnapshot().Where(sequence => sequence.IsPending && (includeUnbounded || sequence is not UnboundedSequence))];

    public IEnumerator<ISequence> GetEnumerator() => ((IEnumerable<ISequence>)GetSnapshot()).GetEnumerator();

    public void Dispose() => DisposeAsync().SafeWait();

    public async ValueTask DisposeAsync()
    {
        if (IsDisposed)
            return;

        _logger.LogSequenceStoreDisposing(_id);

        await GetSnapshot().AbortAllAsync(SequenceAbortReason.Disposing).ConfigureAwait(false);

        IsDisposed = true;
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    private ISequence[] GetSnapshot()
    {
        lock (_storeLock)
        {
            return [.. _store.Values];
        }
    }
}
