// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

namespace Silverback.Messaging.Sequences.Chunking;

/// <summary>
///     A chunk that leaves the pipeline without an outcome: it's neither committed nor rolled back yet.
/// </summary>
/// <param name="Message">
///     The message that the chunk is added to, which decides its outcome, or <c>null</c> if the chunk is left to be consumed again because
///     the reading is stopping.
/// </param>
/// <param name="Index">
///     The index of the chunk.
/// </param>
/// <param name="Payload">
///     The payload of the chunk.
/// </param>
internal sealed record BufferedChunk(BufferedChunkedMessage? Message = null, int Index = 0, byte[]? Payload = null);
