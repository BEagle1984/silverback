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

            // The message was discarded, being part of an incomplete or already completed sequence
            await BreakPendingSequencesAsync(context).ConfigureAwait(false);
        }
        finally
        {
            rawSequence?.CompleteSequencerBehaviorsTask();
        }
    }

    /// <inheritdoc cref="SequencerConsumerBehaviorBase.PublishSequenceAsync" />
    protected override ValueTask PublishSequenceAsync(ConsumerPipelineContext context, ConsumerBehaviorHandler next, CancellationToken cancellationToken)
    {
        Check.NotNull(context);
        Check.NotNull(next);

        return new ValueTask(CallNextAsync(context, next, cancellationToken));
    }

    /// <inheritdoc cref="SequencerConsumerBehaviorBase.BreakPendingSequencesAsync" />
    /// <remarks>
    ///     Called before publishing the message, for its offset to be stored or sent to a transaction by its subscriber. A chunked message
    ///     leaves the sequences pending, whether its chunks are read as a sequence or collected in memory.
    /// </remarks>
    private protected override async ValueTask BreakPendingSequencesAsync(ConsumerPipelineContext context)
    {
        if (context is not { Sequence: null, ChunkedMessage: null })
            return;

        await context.SequenceStore
            .GetPendingSequences()
            .ForEachAsync(sequence => sequence.AbortIfIncompleteAsync())
            .ConfigureAwait(false);
    }
}
