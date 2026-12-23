// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Threading.Tasks;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Messages;
using Silverback.Util;

namespace Silverback.Messaging.Sequences.Chunking;

/// <summary>
///     A sequence of chunks that belong to the same message.
/// </summary>
public class ChunkSequence : RawSequence
{
    /// <summary>
    ///     Initializes a new instance of the <see cref="ChunkSequence" /> class.
    /// </summary>
    /// <param name="sequenceId">
    ///     The identifier that is used to match the consumed messages with their belonging sequence.
    /// </param>
    /// <param name="totalLength">
    ///     The expected total length of the sequence.
    /// </param>
    /// <param name="context">
    ///     The current <see cref="ConsumerPipelineContext" />, assuming that it will be the one from which the
    ///     sequence gets published via the message bus.
    /// </param>
    public ChunkSequence(string sequenceId, int? totalLength, ConsumerPipelineContext context)
        : base(sequenceId, context, timeout: Check.NotNull(context).Envelope.Endpoint.Configuration.EffectiveChunkTimeout)
    {
        TotalLength = totalLength;
    }

    /// <summary>
    ///     Gets the index of the last chunk that was added, or <c>null</c> if none was added yet.
    /// </summary>
    internal int? LastIndex { get; private set; }

    /// <inheritdoc cref="SequenceBase{TEnvelope}.AddCoreAsync" />
    protected override Task<AddToSequenceResult> AddCoreAsync(IInboundEnvelope envelope, ISequence? sequence, bool throwIfUnhandled)
    {
        Check.NotNull(envelope);

        int chunkIndex = envelope.Headers.GetValue<int>(DefaultMessageHeaders.ChunkIndex) ??
                         throw new InvalidOperationException("Chunk index header not found.");

        if (!EnsureOrdering(chunkIndex))
            return Task.FromResult(AddToSequenceResult.Success(0));

        return base.AddCoreAsync(envelope, sequence, throwIfUnhandled);
    }

    /// <inheritdoc cref="SequenceBase{TEnvelope}.IsLastMessage" />
    protected override bool IsLastMessage(IInboundEnvelope envelope)
    {
        Check.NotNull(envelope);

        return envelope.Headers.GetValue<bool>(DefaultMessageHeaders.IsLastChunk) == true;
    }

    private bool EnsureOrdering(int index)
    {
        if (LastIndex == null && index != 0)
        {
            throw new SequenceException(
                $"Sequence error. Received chunk with index {index} as first " +
                $"chunk for the sequence {SequenceId}, expected index 0. ");
        }

        if (LastIndex != null && index == LastIndex)
            return false;

        if (LastIndex is { } lastIndex && index != lastIndex + 1)
        {
            throw new SequenceException(
                $"Sequence error. Received chunk with index {index} after index " +
                $"{lastIndex}.");
        }

        LastIndex = index;

        return true;
    }
}
