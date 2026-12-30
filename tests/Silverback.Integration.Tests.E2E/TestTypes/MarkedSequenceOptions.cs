// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Threading.Tasks;
using Silverback.Messaging.Sequences;

namespace Silverback.Tests.Integration.E2E.TestTypes;

public sealed record MarkedSequenceOptions
{
    public bool TrackIdentifiers { get; init; } = true;

    public bool AwaitsPreviousSequence { get; init; } = true;

    // The sequence is completed by its timeout, instead of being aborted
    public TimeSpan? CompletionTimeout { get; init; }

    // The only sequence that the timeout completes, or null for the timeout to complete every sequence
    public string? TimedOutSequenceId { get; init; }

    // Whether a sequence starts with its first message, whatever its content is, instead of with the ":start" one
    public bool StartsWithAnyMessage { get; init; }

    // Whether the sequence completes itself after adding its last message, instead of declaring that it's the last one
    public bool CompletesItself { get; init; }

    // The message that the sequence keeps, to push it together with the next one
    public string? HeldMessage { get; init; }

    // Whether the reader looks the sequences up by prefix, which returns also the ones that were completed by their timeout
    public bool ReturnsTimedOutSequence { get; init; }

    // Awaited with the content of the message, after the sequence it belongs to was found
    public Func<string, ISequence, Task>? SequenceFound { get; init; }

    // Awaited with the content of the message, before it's added to the sequence
    public Func<string, ISequence, Task>? Adding { get; init; }
}
