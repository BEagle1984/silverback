// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Threading.Tasks;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Sequences;
using Silverback.Tests.Integration.E2E.TestTypes.Messages;

namespace Silverback.Tests.Integration.E2E.TestTypes;

// A sequence that ends with the "<sequence id>:end" message, or with its timeout
public sealed class MarkedSequence : Sequence
{
    private readonly MarkedSequenceOptions _options;

    private IInboundEnvelope? _heldEnvelope;

    public MarkedSequence(string sequenceId, ConsumerPipelineContext context, MarkedSequenceOptions options)
        : base(
            sequenceId,
            context,
            timeout: options.TimedOutSequenceId == null || options.TimedOutSequenceId == sequenceId ? options.CompletionTimeout : null,
            trackIdentifiers: options.TrackIdentifiers)
    {
        _options = options;
    }

    protected override async Task<AddToSequenceResult> AddCoreAsync(IInboundEnvelope envelope, bool throwIfUnhandled)
    {
        string content = ((TestEventOne)envelope.Message!).ContentEventOne!;

        if (_options.Adding != null)
            await _options.Adding.Invoke(content, this);

        if (content == _options.HeldMessage)
        {
            _heldEnvelope = envelope;
            return AddToSequenceResult.Success(0);
        }

        if (_heldEnvelope != null)
        {
            await base.AddCoreAsync(_heldEnvelope, throwIfUnhandled);
            _heldEnvelope = null;
        }

        AddToSequenceResult result = await base.AddCoreAsync(envelope, throwIfUnhandled);

        if (_options.CompletesItself && result.IsSuccess && IsEnd(envelope))
            await CompleteAsync();

        return result;
    }

    protected override bool IsLastMessage(IInboundEnvelope envelope) => !_options.CompletesItself && IsEnd(envelope);

    protected override Task OnTimeoutElapsedAsync() => CompleteAsync();

    private static bool IsEnd(IInboundEnvelope envelope) =>
        ((TestEventOne)envelope.Message!).ContentEventOne!.EndsWith(":end", StringComparison.Ordinal);
}
