// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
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

    ChunkedMessageKey? IChunkAssemblingConsumer.GetChunkedMessageKey(IInboundEnvelope envelope) =>
        envelope.Headers.GetValue(KeyHeaderName) is { } key ? new ChunkedMessageKey(envelope.Endpoint.RawName, key) : null;

    void IChunkAssemblingConsumer.GroupChunks(IReadOnlyCollection<IBrokerMessageIdentifier> brokerMessageIdentifiers) =>
        _groupedChunks.Add([.. brokerMessageIdentifiers]);
}
