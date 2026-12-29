// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Threading.Tasks;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Sequences;

namespace Silverback.Tests.Integration.E2E.TestTypes;

// Adds each four consecutive messages to a custom sequence that holds the first one until the last one is received
public sealed class ReorderingSequenceReader : SequenceReaderBase
{
    public override ValueTask<bool> CanHandleAsync(ConsumerPipelineContext context) => ValueTask.FromResult(true);

    protected override ValueTask<string> GetSequenceIdAsync(ConsumerPipelineContext context) => ValueTask.FromResult("reordering");

    protected override async ValueTask<bool> IsNewSequenceAsync(string sequenceId, ConsumerPipelineContext context) =>
        await context.SequenceStore.GetAsync<ReorderingSequence>(sequenceId) is not { IsPending: true };

    protected override ISequence CreateNewSequenceCore(string sequenceId, ConsumerPipelineContext context) =>
        new ReorderingSequence(sequenceId, context);
}
