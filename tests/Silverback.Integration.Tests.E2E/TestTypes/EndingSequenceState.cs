// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

namespace Silverback.Tests.Integration.E2E.TestTypes;

/// <summary>
///     The state of a batch or custom sequence when its consumer is stopped, disconnected or rebalanced.
/// </summary>
public enum EndingSequenceState
{
    /// <summary>
    ///     The subscriber is waiting for the next message.
    /// </summary>
    Pending,

    /// <summary>
    ///     The subscriber is processing the message that fills the sequence, which is completed once it asks for the next one.
    /// </summary>
    LastMessageBeingProcessed,

    /// <summary>
    ///     The sequence is full and the subscriber is processing it after having received all its messages.
    /// </summary>
    CompleteBySize,

    /// <summary>
    ///     The max wait time elapsed while the subscriber is processing a message.
    /// </summary>
    CompletingByMaxWaitTime,

    /// <summary>
    ///     The max wait time elapsed and the subscriber is processing the batch after having received all its messages.
    /// </summary>
    CompleteByMaxWaitTime
}
