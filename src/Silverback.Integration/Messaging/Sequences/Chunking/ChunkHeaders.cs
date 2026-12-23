// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using Silverback.Messaging.Messages;

namespace Silverback.Messaging.Sequences.Chunking;

/// <summary>
///     The position of a chunk in its message, according to the headers of the chunk.
/// </summary>
/// <param name="Index">
///     The index of the chunk, or <c>null</c> if the message isn't a chunk.
/// </param>
/// <param name="Count">
///     The number of chunks of the message, if known.
/// </param>
/// <param name="IsLast">
///     A value indicating whether the chunk is declared to be the last one.
/// </param>
internal readonly record struct ChunkHeaders(int? Index, int? Count, bool IsLast)
{
    /// <summary>
    ///     Gets a value indicating whether the message is only a part of the original one. It isn't if the index is missing or if the
    ///     original message consists of a single chunk.
    /// </summary>
    public bool IsPartOfMessage => Index != null && Count is null or > 1 && (!IsLast || Index > 0);

    public static ChunkHeaders Read(MessageHeaderCollection headers) =>
        new(
            headers.GetValue<int>(DefaultMessageHeaders.ChunkIndex),
            headers.GetValue<int>(DefaultMessageHeaders.ChunksCount),
            headers.GetValue<bool>(DefaultMessageHeaders.IsLastChunk) == true);

    /// <summary>
    ///     Removes the headers set on the first chunk of a message to describe it (the index, the count, the last chunk marker and the MQTT
    ///     identifier of the message).
    /// </summary>
    /// <param name="headers">
    ///     The headers.
    /// </param>
    public static void Remove(MessageHeaderCollection headers)
    {
        headers.Remove(DefaultMessageHeaders.ChunkIndex);
        headers.Remove(DefaultMessageHeaders.ChunksCount);
        headers.Remove(DefaultMessageHeaders.IsLastChunk);
        headers.Remove(DefaultMessageHeaders.ChunkMessageId);
    }
}
