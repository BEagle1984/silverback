// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Threading.Tasks;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Sequences;
using Silverback.Tests.Integration.E2E.TestTypes.Messages;

namespace Silverback.Tests.Integration.E2E.TestTypes;

// Groups each three consecutive TestEventOne, ignoring the messages of other types received in the meantime
public sealed class TestEventOneSequenceReader : SequenceReaderBase
{
    public override ValueTask<bool> CanHandleAsync(ConsumerPipelineContext context) =>
        ValueTask.FromResult(context.Envelope is IInboundEnvelope<TestEventOne>);

    protected override ValueTask<string> GetSequenceIdAsync(ConsumerPipelineContext context) => ValueTask.FromResult("triplet");

    protected override async ValueTask<bool> IsNewSequenceAsync(string sequenceId, ConsumerPipelineContext context) =>
        await context.SequenceStore.GetAsync<TripletSequence>(sequenceId, true) is not { IsPending: true };

    protected override ISequence CreateNewSequenceCore(string sequenceId, ConsumerPipelineContext context) =>
        new TripletSequence(sequenceId, context);
}
