// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using Silverback.Messaging.Sequences.Batch;
using Silverback.Messaging.Sequences.Chunking;

namespace Silverback.Messaging.Sequences;

internal static class SequenceReaderExtensions
{
    /// <summary>
    ///     Checks whether the reader isn't one of the built-in ones, creating the chunk sequences and the batches.
    /// </summary>
    /// <param name="sequenceReader">
    ///     The sequence reader.
    /// </param>
    /// <returns>
    ///     <c>true</c> if the reader is a custom one, otherwise <c>false</c>.
    /// </returns>
    public static bool IsCustom(this ISequenceReader sequenceReader)
    {
        Type readerType = sequenceReader.GetType();

        return readerType != typeof(ChunkSequenceReader) && readerType != typeof(BatchSequenceReader);
    }
}
