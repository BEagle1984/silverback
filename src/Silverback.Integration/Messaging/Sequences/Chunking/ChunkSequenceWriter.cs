// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Threading.Tasks;
using Silverback.Messaging.Messages;
using Silverback.Util;

namespace Silverback.Messaging.Sequences.Chunking;

/// <summary>
///     Creates the chunks sequence according to the <see cref="ProducerChunkSettings" />.
/// </summary>
public class ChunkSequenceWriter : ISequenceWriter
{
    private readonly IServiceProvider _serviceProvider;

    private readonly IChunkEnricherFactory _chunkEnricherFactory;

    private readonly ArrayPool<byte> _arrayPool;

    /// <summary>
    ///     Initializes a new instance of the <see cref="ChunkSequenceWriter" /> class.
    /// </summary>
    /// <param name="chunkEnricherFactory">
    ///     The <see cref="IChunkEnricherFactory" />.
    /// </param>
    /// <param name="serviceProvider">
    ///     The <see cref="IServiceProvider" />.
    /// </param>
    public ChunkSequenceWriter(IChunkEnricherFactory chunkEnricherFactory, IServiceProvider serviceProvider)
        : this(chunkEnricherFactory, serviceProvider, ArrayPool<byte>.Shared)
    {
    }

    internal ChunkSequenceWriter(IChunkEnricherFactory chunkEnricherFactory, IServiceProvider serviceProvider, ArrayPool<byte> arrayPool)
    {
        _chunkEnricherFactory = Check.NotNull(chunkEnricherFactory);
        _serviceProvider = Check.NotNull(serviceProvider);
        _arrayPool = Check.NotNull(arrayPool);
    }

    /// <inheritdoc cref="ISequenceWriter.CanHandle" />
    public bool CanHandle(IOutboundEnvelope envelope)
    {
        Check.NotNull(envelope);

        ProducerChunkSettings? chunkSettings = envelope.EndpointConfiguration.Chunk;
        if (chunkSettings == null || chunkSettings.Size == int.MaxValue)
            return false;

        // A null payload (tombstone) can't be split and is produced as is
        if (envelope.RawMessage == null)
            return false;

        if (chunkSettings.AlwaysAddHeaders || !envelope.RawMessage.CanSeek)
            return true;

        return envelope.RawMessage.Length > chunkSettings.Size;
    }

    /// <inheritdoc cref="ISequenceWriter.ProcessMessageAsync" />
    public async IAsyncEnumerable<IOutboundEnvelope> ProcessMessageAsync(IOutboundEnvelope envelope)
    {
        Check.NotNull(envelope);

        if (envelope.RawMessage == null)
            throw new InvalidOperationException("RawMessage is null");

        // Ensure that chunk message id and message key (as kafka key) are set to ensure that the chunks can be correlated and will land on
        // the same Kafka partition
        string messageId = envelope.Headers.GetValue(DefaultMessageHeaders.MessageKey) ?? Guid.NewGuid().ToString("N");
        envelope.AddHeaderIfNotExists(DefaultMessageHeaders.MessageKey, messageId);

        ProducerChunkSettings? settings = envelope.EndpointConfiguration.Chunk;
        int chunkSize = settings?.Size ?? int.MaxValue;

        // The length is read only once, since the stream can grow in the meantime
        long? endPosition = envelope.RawMessage.CanSeek ? envelope.RawMessage.Length : null;
        long? remainingLength = endPosition == null ? null : Math.Max(0, endPosition.Value - envelope.RawMessage.Position);

        int? chunksCount = remainingLength == null ? null : (int)Math.Ceiling(remainingLength.Value / (double)chunkSize);

        // Don't rent more than the message length, to avoid keeping chunk-sized arrays in the pool for small messages (at least 1 byte,
        // since reading into an empty buffer would be taken as the end of the stream)
        int bufferSize = (int)Math.Max(1, Math.Min(chunkSize, remainingLength ?? chunkSize));

        // The buffer never escapes: each chunk envelope gets a copy of the read bytes. Non-seekable streams (e.g. encrypted messages)
        // always rent the full chunk size, so with large chunk sizes the shared pool retains up to one such array per concurrent producer
        // until it trims its idle arrays on a Gen2 GC. This is accepted, since it avoids a large object heap allocation per message.
        byte[] bufferArray = _arrayPool.Rent(bufferSize);

        try
        {
            Memory<byte> bufferMemory = bufferArray.AsMemory(0, bufferSize);

            MessageHeader? firstChunkMessageHeader = null;

            int chunkIndex = 0;

            int readBytesCount = await ReadChunkAsync(envelope.RawMessage, bufferMemory, endPosition).ConfigureAwait(false);

            // Produce a single empty chunk when there is nothing to read, to avoid silently dropping the message (its chunks count is 1,
            // whereas the computed chunksCount is 0 or unknown)
            if (readBytesCount == 0)
            {
                IOutboundEnvelope emptyChunkEnvelope = CreateChunkEnvelope(0, 1, [], envelope);
                emptyChunkEnvelope.Headers.AddOrReplace(DefaultMessageHeaders.IsLastChunk, true.ToString());

                yield return emptyChunkEnvelope;
                yield break;
            }

            while (readBytesCount > 0)
            {
                IOutboundEnvelope chunkEnvelope = CreateChunkEnvelope(
                    chunkIndex,
                    chunksCount,
                    bufferMemory[..readBytesCount].ToArray(),
                    envelope);

                if (chunkIndex > 0 && firstChunkMessageHeader != null)
                    chunkEnvelope.Headers.Add(firstChunkMessageHeader);

                // Read the next chunk and check if we were at the end of the stream (to not rely on Length property)
                readBytesCount = await ReadChunkAsync(envelope.RawMessage, bufferMemory, endPosition).ConfigureAwait(false);

                if (readBytesCount == 0)
                    chunkEnvelope.Headers.AddOrReplace(DefaultMessageHeaders.IsLastChunk, true.ToString());

                yield return chunkEnvelope;

                // Read and store the offset of the first chunk, after it has been produced (after yield return)
                if (chunkIndex == 0)
                {
                    firstChunkMessageHeader = _chunkEnricherFactory
                        .GetEnricher(chunkEnvelope.EndpointConfiguration, _serviceProvider)
                        .GetFirstChunkMessageHeader(chunkEnvelope);
                }

                chunkIndex++;
            }
        }
        finally
        {
            _arrayPool.Return(bufferArray);
        }
    }

    // A stream can return less than requested, or grow while it's read, but the chunks count computed from the length is right only if all the
    // chunks but the last one are full and nothing is read beyond that length. Without the length no count is sent, and the message can be
    // produced while its stream is still being written.
    private static ValueTask<int> ReadChunkAsync(Stream stream, Memory<byte> buffer, long? endPosition)
    {
        if (endPosition == null)
            return stream.ReadAsync(buffer);

        int length = (int)Math.Clamp(endPosition.Value - stream.Position, 0, buffer.Length);

        return stream.ReadAtLeastAsync(buffer[..length], length, throwOnEndOfStream: false);
    }

    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "Stream ownership is transferred to the envelope")]
    private static IOutboundEnvelope CreateChunkEnvelope(
        in int chunkIndex,
        in int? chunksCount,
        byte[] rawContent,
        IOutboundEnvelope originalEnvelope)
    {
        // The chunk content is a fresh copy that nobody else references, so the producer can use it without copying it again
        IOutboundEnvelope envelope = originalEnvelope.CloneReplacingRawMessage(new OwnedReadOnlyMemoryStream(rawContent));

        envelope.Headers.AddOrReplace(DefaultMessageHeaders.ChunkIndex, chunkIndex);

        if (chunksCount != null)
            envelope.Headers.AddOrReplace(DefaultMessageHeaders.ChunksCount, chunksCount);

        return envelope;
    }
}
