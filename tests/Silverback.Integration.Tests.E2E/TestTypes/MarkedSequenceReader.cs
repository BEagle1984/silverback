// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Threading.Tasks;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Sequences;
using Silverback.Tests.Integration.E2E.TestTypes.Messages;

namespace Silverback.Tests.Integration.E2E.TestTypes;

// The content of the messages is "<sequence id>:<name>", where the name is "start" for the first one and "end" for the last one
public sealed class MarkedSequenceReader : SequenceReaderBase
{
    private readonly MarkedSequenceOptions _options;

    public MarkedSequenceReader(MarkedSequenceOptions options)
    {
        _options = options;
    }

    public override ValueTask<bool> CanHandleAsync(ConsumerPipelineContext context) =>
        ValueTask.FromResult(GetContent(context).Contains(':', StringComparison.Ordinal));

    protected override ValueTask<string> GetSequenceIdAsync(ConsumerPipelineContext context) =>
        ValueTask.FromResult(GetContent(context).Split(':')[0]);

    protected override async ValueTask<bool> IsNewSequenceAsync(string sequenceId, ConsumerPipelineContext context)
    {
        if (!_options.StartsWithAnyMessage)
            return GetContent(context).EndsWith(":start", StringComparison.Ordinal);

        return await context.SequenceStore.GetAsync<ISequence>(sequenceId) == null;
    }

    protected override async ValueTask<ISequence?> GetExistingSequenceAsync(ConsumerPipelineContext context, string sequenceId)
    {
        ISequence? sequence = _options.ReturnsTimedOutSequence
            ? await context.SequenceStore.GetAsync<ISequence>(sequenceId, true)
            : await base.GetExistingSequenceAsync(context, sequenceId);

        if (sequence != null && _options.SequenceFound != null)
            await _options.SequenceFound.Invoke(GetContent(context), sequence);

        return sequence;
    }

    protected override async ValueTask<ISequence> CreateNewSequenceAsync(string sequenceId, ConsumerPipelineContext context) =>
        _options.AwaitsPreviousSequence
            ? await base.CreateNewSequenceAsync(sequenceId, context)
            : await context.SequenceStore.AddAsync(CreateNewSequenceCore(sequenceId, context));

    protected override ISequence CreateNewSequenceCore(string sequenceId, ConsumerPipelineContext context) =>
        new MarkedSequence(sequenceId, context, _options);

    private static string GetContent(ConsumerPipelineContext context) =>
        (context.Envelope.Message as TestEventOne)?.ContentEventOne ?? "";
}
