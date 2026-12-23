// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Sequences.Chunking;
using Silverback.Tests.Types;

namespace Silverback.Tests.Integration.TestTypes;

/// <summary>
///     Base of the consumer substitutes whose chunked messages are collected in memory. The key of the chunks is read from a test header.
/// </summary>
[SuppressMessage("Design", "CA1033:Interface methods should be callable by child types", Justification = "Internal interface")]
public abstract class ChunkAssemblingConsumer : RequestHandlingConsumer, IChunkAssemblingConsumer
{
    public const string KeyHeaderName = "test-key";

    private readonly List<IReadOnlyCollection<IBrokerMessageIdentifier>> _groupedChunks = [];

    public IReadOnlyList<IReadOnlyCollection<IBrokerMessageIdentifier>> GroupedChunks => _groupedChunks;

    public bool AlwaysBuffersChunks { get; set; } = true;

    // As with MQTT, while with Kafka a missing key is matched too
    public bool IsKeyRequired { get; set; }

    ChunkedMessageKey? IChunkAssemblingConsumer.GetChunkedMessageKey(IInboundEnvelope envelope)
    {
        string? key = envelope.Headers.GetValue(KeyHeaderName);

        return key == null && (IsKeyRequired || this is not ICumulativeCommitConsumer)
            ? null
            : new ChunkedMessageKey(envelope.Endpoint.RawName, key);
    }

    IReadOnlyCollection<IBrokerMessageIdentifier> IChunkAssemblingConsumer.GroupChunks(
        IReadOnlyCollection<IBrokerMessageIdentifier> brokerMessageIdentifiers)
    {
        _groupedChunks.Add([.. brokerMessageIdentifiers]);

        return this is ICumulativeCommitConsumer ? [brokerMessageIdentifiers.Last()] : brokerMessageIdentifiers;
    }
}
