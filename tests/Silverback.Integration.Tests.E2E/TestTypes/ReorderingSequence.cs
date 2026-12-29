// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Threading.Tasks;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Sequences;

namespace Silverback.Tests.Integration.E2E.TestTypes;

// Pushes the first message to the subscriber only right before the fourth and last one
public sealed class ReorderingSequence : Sequence
{
    private IInboundEnvelope? _firstEnvelope;

    public ReorderingSequence(string sequenceId, ConsumerPipelineContext context)
        : base(sequenceId, context, false)
    {
        TotalLength = 4;
    }

    protected override async Task<AddToSequenceResult> AddCoreAsync(IInboundEnvelope envelope, bool throwIfUnhandled)
    {
        if (_firstEnvelope == null)
        {
            _firstEnvelope = envelope;
            return AddToSequenceResult.Success(0);
        }

        if (Length == TotalLength - 2)
            await base.AddCoreAsync(_firstEnvelope, throwIfUnhandled);

        return await base.AddCoreAsync(envelope, throwIfUnhandled);
    }
}
