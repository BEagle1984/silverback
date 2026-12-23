// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Diagnostics.CodeAnalysis;

namespace Silverback.Messaging.Sequences.Chunking;

/// <summary>
///     Identifies the message that a chunk belongs to.
/// </summary>
/// <param name="Source">
///     The source that the chunk was received from (e.g. the topic): the same key can be used in different sources.
/// </param>
/// <param name="Key">
///     The key of the message, as received, or <c>null</c> if it doesn't have any and its chunks are matched by their source only.
/// </param>
[SuppressMessage("ReSharper", "NotAccessedPositionalProperty.Global", Justification = "Used by the generated equality members")]
internal readonly record struct ChunkedMessageKey(string Source, string? Key)
{
    /// <summary>
    ///     Gets the identifier used to trace the message, in the same format as the one of a <see cref="ChunkSequence" />.
    /// </summary>
    public string SequenceId => $"chunk-{Key ?? "[no-key]"}";
}
