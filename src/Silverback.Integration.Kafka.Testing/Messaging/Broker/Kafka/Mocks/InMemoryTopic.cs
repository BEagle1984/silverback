// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Linq;
using Confluent.Kafka;
using Silverback.Util;

namespace Silverback.Messaging.Broker.Kafka.Mocks;

internal sealed class InMemoryTopic : IInMemoryTopic
{
    private readonly List<InMemoryPartition> _partitions;

    public InMemoryTopic(string name, string bootstrapServers, int partitions, TimeProvider timeProvider)
    {
        Name = Check.NotNullOrEmpty(name);
        BootstrapServers = Check.NotNullOrEmpty(bootstrapServers);
        TimeProvider = Check.NotNull(timeProvider);

        if (partitions < 1)
            throw new ArgumentOutOfRangeException(nameof(partitions), partitions, "The number of partitions must be greater than or equal to 1.");

        _partitions = [.. Enumerable.Range(0, partitions).Select(i => new InMemoryPartition(i, this))];
    }

    public string Name { get; }

    public string BootstrapServers { get; }

    public TimeProvider TimeProvider { get; }

    public IReadOnlyList<IInMemoryPartition> Partitions => _partitions;

    public int MessagesCount => _partitions.Sum(partition => partition.TotalMessagesCount);

    public IReadOnlyList<Message<byte[]?, byte[]?>> GetAllMessages() =>
        [.. _partitions.SelectMany(partition => partition.GetAllMessages())];

    public Offset Push(int partition, Message<byte[]?, byte[]?> message, Guid transactionalUniqueId) =>
        _partitions[partition].Add(message, transactionalUniqueId);

    public void CommitTransaction(Guid transactionalUniqueId) =>
        _partitions.ForEach(partition => partition.CommitTransaction(transactionalUniqueId));

    public void AbortTransaction(Guid transactionalUniqueId) =>
        _partitions.ForEach(partition => partition.AbortTransaction(transactionalUniqueId));

    public Offset GetFirstOffset(Partition partition) => _partitions[partition].FirstOffset;

    public Offset GetLastOffset(Partition partition) => _partitions[partition].LastOffset;
}
