// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading.Tasks;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Shouldly;
using Silverback.Tests.Extended.Integration.TestHost;
using Silverback.Tests.Extended.Integration.TestHost.Kafka;
using Silverback.Tests.Extended.Shared.Kafka;
using Xunit;

namespace Silverback.Tests.Extended.Integration.Kafka;

// The Kafka catch-up and the mocked consumer rely on the native client reporting the end of a partition again
[Collection(KafkaCollection.Name)]
[Trait("Type", "Integration")]
[Trait("Dependency", "Docker")]
[Trait("Broker", "Kafka")]
public class EndOfPartitionTests : BrokerHarnessTests<KafkaTestHarness>
{
    private static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(2);

    [SuppressMessage("Style", "IDE0060:Remove unused parameter", Justification = "Declares the fixture starting the infrastructure, so that xUnit verifies that the collection provides it")]
    [SuppressMessage("ReSharper", "UnusedParameter.Local", Justification = "Declares the fixture starting the infrastructure, so that xUnit verifies that the collection provides it")]
    public EndOfPartitionTests(KafkaFixture fixture, ITestOutputHelper output)
        : base(new KafkaTestHarness("end-of-partition", output))
    {
    }

    [Theory]
    [InlineData(0, new long[] { 0, 1, 2 })]
    [InlineData(2, new long[] { 2 })]
    [InlineData(3, new long[0])]
    [InlineData(-1, new long[0])] // Offset.End
    [InlineData(-2, new long[] { 0, 1, 2 })] // Offset.Beginning
    [InlineData(-2002, new long[] { 1, 2 })] // Offset.Tail
    public async Task Consume_ShouldReturnEndOfPartitionAgain_WhenPartitionIsSought(long offset, long[] expectedOffsets)
    {
        TopicPartition partition = await CreatePartitionAsync(3);
        using IConsumer<byte[]?, byte[]?> consumer = CreateConsumer();
        consumer.Assign(new TopicPartitionOffset(partition, 0));
        ConsumeUntilEnd(consumer).ShouldBe([0, 1, 2, 3]);

        consumer.Seek(new TopicPartitionOffset(partition, offset));

        ConsumeUntilEnd(consumer).ShouldBe([.. expectedOffsets, 3]);
        ConsumeNothing(consumer);
    }

    [Fact]
    public async Task Consume_ShouldReturnEndOfPartitionAgain_WhenPartitionIsPausedAndResumed()
    {
        TopicPartition partition = await CreatePartitionAsync(1);
        using IConsumer<byte[]?, byte[]?> consumer = CreateConsumer();
        consumer.Assign(new TopicPartitionOffset(partition, 0));
        ConsumeUntilEnd(consumer).ShouldBe([0, 1]);

        consumer.Pause([partition]);
        ConsumeNothing(consumer);
        consumer.Resume([partition]);

        ConsumeUntilEnd(consumer).ShouldBe([1]);
        ConsumeNothing(consumer);
    }

    [Fact]
    public async Task Consume_ShouldReturnEndOfPartitionOnceResumed_WhenPausedPartitionIsSought()
    {
        TopicPartition partition = await CreatePartitionAsync(2);
        using IConsumer<byte[]?, byte[]?> consumer = CreateConsumer();
        consumer.Assign(new TopicPartitionOffset(partition, 0));
        ConsumeUntilEnd(consumer).ShouldBe([0, 1, 2]);

        consumer.Pause([partition]);
        consumer.Seek(new TopicPartitionOffset(partition, 1));
        ConsumeNothing(consumer);
        consumer.Resume([partition]);

        ConsumeUntilEnd(consumer).ShouldBe([1, 2]);
        ConsumeNothing(consumer);
    }

    [Fact]
    public async Task Consume_ShouldReturnEndOfPartitionAgain_WhenTopicIsRecreatedWithFewerMessages()
    {
        TopicPartition partition = await CreatePartitionAsync(3);
        using IConsumer<byte[]?, byte[]?> consumer = CreateConsumer();
        consumer.Assign(new TopicPartitionOffset(partition, 0));
        ConsumeUntilEnd(consumer).ShouldBe([0, 1, 2, 3]);

        await Harness.Admin.DeleteTopicsAsync([partition.Topic]);
        await RecreateTopicAsync(partition.Topic);
        await Harness.ProduceJsonAsync(partition, new ReconciliationMessage(0, 4));

        ConsumeUntilEnd(consumer).ShouldBe([0, 1]);
    }

    private static IConsumer<byte[]?, byte[]?> CreateConsumer() =>
        new ConsumerBuilder<byte[]?, byte[]?>(
            new ConsumerConfig
            {
                BootstrapServers = KafkaFixture.BootstrapServers,
                GroupId = $"end-of-partition-{Guid.NewGuid():N}",
                EnableAutoCommit = false,
                EnablePartitionEof = true,
                AutoOffsetReset = AutoOffsetReset.Earliest,
                TopicMetadataRefreshIntervalMs = 1000
            }).Build();

    private static void ConsumeNothing(IConsumer<byte[]?, byte[]?> consumer) => consumer.Consume(SettleTime).ShouldBeNull();

    // Returns the offsets of the consumed records, followed by the one of the end of the partition
    private List<long> ConsumeUntilEnd(IConsumer<byte[]?, byte[]?> consumer)
    {
        List<long> offsets = [];
        Stopwatch stopwatch = Stopwatch.StartNew();

        while (stopwatch.Elapsed < Harness.Timeout)
        {
            ConsumeResult<byte[]?, byte[]?>? result;

            try
            {
                result = consumer.Consume(TimeSpan.FromMilliseconds(100));
            }
            catch (ConsumeException exception)
            {
                // Expected while the topic is being recreated
                Harness.Output.WriteLine($"Consume failed: {exception.Error}");
                continue;
            }

            if (result == null)
                continue;

            offsets.Add(result.Offset.Value);

            if (result.IsPartitionEOF)
                return offsets;
        }

        throw new TimeoutException($"The end of the partition wasn't reported. Consumed offsets: {string.Join(", ", offsets)}");
    }

    private async Task<TopicPartition> CreatePartitionAsync(int messagesCount)
    {
        TopicPartition partition = new(Harness.Prefix, 0);
        await Harness.CreateTopicsAsync(partition.Topic);

        foreach (int sequence in Enumerable.Range(1, messagesCount))
        {
            await Harness.ProduceJsonAsync(partition, new ReconciliationMessage(0, sequence));
        }

        return partition;
    }

    // The broker rejects the new topic until the previous one is deleted
    private async Task RecreateTopicAsync(string topic)
    {
        Stopwatch stopwatch = Stopwatch.StartNew();

        while (true)
        {
            try
            {
                await Harness.CreateTopicsAsync(topic);

                return;
            }
            catch (CreateTopicsException) when (stopwatch.Elapsed < Harness.Timeout)
            {
                await Task.Delay(100);
            }
        }
    }
}
