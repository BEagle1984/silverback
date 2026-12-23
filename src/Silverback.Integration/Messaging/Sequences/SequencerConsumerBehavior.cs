// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Util;

namespace Silverback.Messaging.Sequences;

/// <inheritdoc cref="SequencerConsumerBehaviorBase" />
public class SequencerConsumerBehavior : SequencerConsumerBehaviorBase
{
    /// <summary>
    ///     Initializes a new instance of the <see cref="SequencerConsumerBehavior" /> class.
    /// </summary>
    /// <param name="sequenceReaders">
    ///     The <see cref="ISequenceReader" /> implementations to be used.
    /// </param>
    /// <param name="logger">
    ///     The <see cref="ISilverbackLogger" />.
    /// </param>
    public SequencerConsumerBehavior(
        IEnumerable<ISequenceReader> sequenceReaders,
        ISilverbackLogger<SequencerConsumerBehavior> logger)
        : base(sequenceReaders.Where(reader => !reader.HandlesRawMessages), logger)
    {
    }

    /// <inheritdoc cref="ISorted.SortIndex" />
    public override int SortIndex => BrokerBehaviorsSortIndexes.Consumer.Sequencer;

    /// <inheritdoc cref="SequencerConsumerBehaviorBase.HandleAsync" />
    public override async ValueTask HandleAsync(ConsumerPipelineContext context, ConsumerBehaviorHandler next, CancellationToken cancellationToken)
    {
        ISequenceImplementation? rawSequence = Check.NotNull(context).Sequence as ISequenceImplementation;

        try
        {
            await base.HandleAsync(context, next, cancellationToken).ConfigureAwait(false);

            // Abort all pending sequences if the current message doesn't belong to a sequence. A chunked message leaves them pending, whether
            // its chunks are read as a sequence or collected in memory.
            if (context is { Sequence: null, ChunkedMessage: null })
            {
                await context.SequenceStore
                    .GetPendingSequences()
                    .ForEachAsync(sequence => sequence.AbortAsync(SequenceAbortReason.IncompleteSequence))
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            rawSequence?.CompleteSequencerBehaviorsTask();
        }
    }

    /// <inheritdoc cref="SequencerConsumerBehaviorBase.PublishSequenceAsync" />
    protected override ValueTask PublishSequenceAsync(ConsumerPipelineContext context, ConsumerBehaviorHandler next, CancellationToken cancellationToken)
    {
        Check.NotNull(next);

        return next(context, cancellationToken);
    }
}
