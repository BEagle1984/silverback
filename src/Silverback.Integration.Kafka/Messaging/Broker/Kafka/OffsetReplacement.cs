// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Threading;

namespace Silverback.Messaging.Broker.Kafka;

/// <summary>
///     The replacement of the stored offset of a partition, which might be greater than the ones to be stored since the partition is consumed
///     again from a previous position.
/// </summary>
/// <remarks>
///     Each instance stands for one move of the position: a store that started before the position was moved again completes only the
///     previous instance.
/// </remarks>
internal sealed class OffsetReplacement
{
    private bool _isCompleted;

    public bool IsCompleted => _isCompleted;

    /// <summary>
    ///     Notifies that an offset was stored, and that the store can't be rolled back anymore: the next ones must not lower it.
    /// </summary>
    public void Complete() => Interlocked.Exchange(ref _isCompleted, true);
}
