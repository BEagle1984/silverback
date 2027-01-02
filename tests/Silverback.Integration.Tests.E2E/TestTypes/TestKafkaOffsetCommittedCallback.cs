// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Confluent.Kafka;
using Silverback.Messaging.Broker.Callbacks;

namespace Silverback.Tests.Integration.E2E.TestTypes;

public class TestKafkaOffsetCommittedCallback : IKafkaOffsetCommittedCallback
{
    private int _callsCount;

    public ConcurrentDictionary<TopicPartition, Offset> Offsets { get; } = new();

    public int CallsCount => _callsCount;

    public Task OnOffsetsCommittedAsync(KafkaOffsetCommittedCallbackContext context)
    {
        foreach (TopicPartitionOffsetError? offset in context.CommittedOffsets.Offsets)
        {
            Offsets.AddOrUpdate(offset.TopicPartition, _ => offset.Offset, (_, _) => offset.Offset);
        }

        Interlocked.Increment(ref _callsCount);

        return Task.CompletedTask;
    }
}
