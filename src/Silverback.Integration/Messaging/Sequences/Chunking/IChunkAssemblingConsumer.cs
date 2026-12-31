// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Collections.Generic;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Messages;

namespace Silverback.Messaging.Sequences.Chunking;

/// <summary>
///     Implemented by the consumers whose chunked messages can be collected in memory and processed once complete (see
///     <see cref="BufferedChunkedMessage" />), instead of being processed while their chunks are received (see
///     <see cref="ChunkSequence" />).
/// </summary>
internal interface IChunkAssemblingConsumer
{
    /// <summary>
    ///     Gets a value indicating whether all the chunked messages are collected in memory, regardless of the endpoint that they are
    ///     consumed from.
    /// </summary>
    bool AlwaysBuffersChunks { get; }

    /// <summary>
    ///     Gets the key matching the chunks of the same message.
    /// </summary>
    /// <param name="envelope">
    ///     The envelope containing the chunk.
    /// </param>
    /// <returns>
    ///     The key, or <c>null</c> if the chunk was received without any.
    /// </returns>
    ChunkedMessageKey? GetChunkedMessageKey(IInboundEnvelope envelope);

    /// <summary>
    ///     Gets the identifiers to be used to commit the message, once it's complete or skipped as incomplete. With Kafka, it also sets the
    ///     offset of the last received chunk on the first one.
    /// </summary>
    /// <param name="brokerMessageIdentifiers">
    ///     The identifiers of all the received chunks of the message, in the order they were received.
    /// </param>
    /// <returns>
    ///     The identifiers to be used to commit the message.
    /// </returns>
    IReadOnlyCollection<IBrokerMessageIdentifier> GroupChunks(IReadOnlyCollection<IBrokerMessageIdentifier> brokerMessageIdentifiers);
}
