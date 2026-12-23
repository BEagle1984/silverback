// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Threading.Tasks;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Sequences;

namespace Silverback.Tests.Integration.E2E.TestTypes;

// Adds each three consecutive messages to a custom sequence
public sealed class TripletSequenceReader : SequenceReaderBase
{
    public override ValueTask<bool> CanHandleAsync(ConsumerPipelineContext context) => ValueTask.FromResult(true);

    protected override ValueTask<string> GetSequenceIdAsync(ConsumerPipelineContext context) => ValueTask.FromResult("triplet");

    protected override async ValueTask<bool> IsNewSequenceAsync(string sequenceId, ConsumerPipelineContext context)
    {
        TripletSequence? currentSequence = await context.SequenceStore.GetAsync<TripletSequence>(sequenceId, true);
        return currentSequence == null || !currentSequence.IsPending || currentSequence.IsCompleting;
    }

    protected override ISequence CreateNewSequenceCore(string sequenceId, ConsumerPipelineContext context) =>
        new TripletSequence(sequenceId, context);
}
