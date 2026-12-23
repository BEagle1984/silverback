// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Diagnostics.CodeAnalysis;
using Silverback.Messaging.Broker;

namespace Silverback.Tests.Integration.TestTypes;

/// <summary>
///     Base of the consumer substitutes whose chunked messages are collected in memory and whose commit is cumulative, like with Kafka.
/// </summary>
[SuppressMessage("ReSharper", "ClassNeverInstantiated.Global", Justification = "Substituted")]
public abstract class CumulativeChunkAssemblingConsumer : ChunkAssemblingConsumer, ICumulativeCommitConsumer;
