// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Collections.Generic;
using System.Threading.Tasks;
using Silverback.Util;

namespace Silverback.Messaging.Sequences;

internal static class SequenceEnumerableExtensions
{
    public static ValueTask AbortAllAsync(this IEnumerable<ISequence> sequences, SequenceAbortReason abortReason) =>
        sequences.ParallelForEachAsync(async sequence =>
        {
            if (sequence.IsPending)
                await AbortAsync(sequence, abortReason).ConfigureAwait(false);

            await sequence.AwaitProcessingAsync(false).ConfigureAwait(false);
        });

    public static ValueTask AwaitAllProcessingAsync(this IEnumerable<ISequence> sequences) =>
        sequences.ParallelForEachAsync(async sequence => await sequence.AwaitProcessingAsync(false).ConfigureAwait(false));

    // Executed as part of the incarnation that processes the sequence, whoever aborts it (e.g. the thread stopping the consumer): the
    // abort invokes the user code handling the rollback, which must be able to stop or disconnect the consumer without waiting for itself
    private static Task AbortAsync(ISequence sequence, SequenceAbortReason abortReason) =>
        sequence.Context.Incarnation.RunAsync(() => sequence.AbortAsync(abortReason));
}
