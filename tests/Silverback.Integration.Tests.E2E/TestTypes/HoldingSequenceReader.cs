// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Threading.Tasks;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Sequences;

namespace Silverback.Tests.Integration.E2E.TestTypes;

// Adds each three consecutive messages to a custom sequence that holds them until it's complete
public sealed class HoldingSequenceReader : SequenceReaderBase
{
    public override ValueTask<bool> CanHandleAsync(ConsumerPipelineContext context) => ValueTask.FromResult(true);

    protected override ValueTask<string> GetSequenceIdAsync(ConsumerPipelineContext context) => ValueTask.FromResult("holding");

    protected override async ValueTask<bool> IsNewSequenceAsync(string sequenceId, ConsumerPipelineContext context) =>
        await context.SequenceStore.GetAsync<HoldingSequence>(sequenceId) is not { IsPending: true };

    protected override ISequence CreateNewSequenceCore(string sequenceId, ConsumerPipelineContext context) =>
        new HoldingSequence(sequenceId, context);
}
