// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Collections.Generic;
using System.Threading.Tasks;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Sequences;

namespace Silverback.Tests.Integration.E2E.TestTypes;

// Pushes the messages to the subscriber only once the third and last one is received
public sealed class HoldingSequence : Sequence
{
    private readonly List<IInboundEnvelope> _heldEnvelopes = [];

    public HoldingSequence(string sequenceId, ConsumerPipelineContext context)
        : base(sequenceId, context, false)
    {
        TotalLength = 3;
    }

    protected override async Task<AddToSequenceResult> AddCoreAsync(IInboundEnvelope envelope, bool throwIfUnhandled)
    {
        if (_heldEnvelopes.Count < TotalLength - 1)
        {
            _heldEnvelopes.Add(envelope);
            return AddToSequenceResult.Success(0);
        }

        foreach (IInboundEnvelope heldEnvelope in _heldEnvelopes)
        {
            await base.AddCoreAsync(heldEnvelope, throwIfUnhandled);
        }

        return await base.AddCoreAsync(envelope, throwIfUnhandled);
    }
}
