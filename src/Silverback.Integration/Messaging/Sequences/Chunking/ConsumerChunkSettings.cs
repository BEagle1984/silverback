// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using Silverback.Configuration;
using Silverback.Messaging.Configuration;

namespace Silverback.Messaging.Sequences.Chunking;

/// <summary>
///     The settings of the consumed chunked messages.
/// </summary>
public sealed record ConsumerChunkSettings : IValidatableSettings
{
    /// <summary>
    ///     Gets the timeout after which an incomplete chunked message is discarded, measured from its latest new chunk. Must be
    ///     greater than zero and less than or equal to <see cref="int.MaxValue" /> milliseconds. The default is <c>null</c>, which means
    ///     that the default of the message broker is used (30 minutes for both Kafka and MQTT).
    /// </summary>
    /// <remarks>
    ///     If the chunks are collected in memory to process the message once it's complete (always with MQTT, depending on the
    ///     configuration with Kafka), the timeout elapses only while the consumer is waiting for the next message, not while it's
    ///     processing the other ones. When the messages are processed in parallel, this applies to each parallel execution on its own.
    ///     This setting applies to the chunked messages only. The batches are completed according to the
    ///     <see cref="Batch.BatchSettings.MaxWaitTime" />, while the custom sequences set their own timeout in their constructor.
    /// </remarks>
    public TimeSpan? Timeout { get; init; }

    /// <inheritdoc cref="IValidatableSettings.Validate" />
    public void Validate()
    {
        if (Timeout <= TimeSpan.Zero)
            throw new BrokerConfigurationException($"Chunk.{nameof(Timeout)} must be greater than zero.");

        if (Timeout?.TotalMilliseconds > int.MaxValue)
            throw new BrokerConfigurationException($"Chunk.{nameof(Timeout)} must be less than or equal to Int32.MaxValue milliseconds.");
    }
}
