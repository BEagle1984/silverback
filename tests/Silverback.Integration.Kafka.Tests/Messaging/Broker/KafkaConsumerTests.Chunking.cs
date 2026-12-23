// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Confluent.Kafka;
using Shouldly;
using Silverback.Messaging;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Configuration.Kafka;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Sequences.Chunking;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Messaging.Broker;

public partial class KafkaConsumerTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AlwaysBuffersChunks_ShouldBeTrueOnlyIfPartitionsAreProcessedTogether(bool independent)
    {
        await using PipelineHarness harness = new(CatchUpMode.KeepConsuming, independent: independent);

        ((IChunkAssemblingConsumer)harness.Consumer).AlwaysBuffersChunks.ShouldBe(!independent);
    }

    [Theory]
    [InlineData("key")]
    [InlineData("")]
    [InlineData(null)]
    public async Task GetChunkedMessageKey_ShouldReturnPartitionAndKeyAsReceived(string? key)
    {
        await using PipelineHarness harness = new(CatchUpMode.KeepConsuming);
        InboundEnvelope envelope = new(
            Stream.Null,
            key == null ? [] : [new MessageHeader(DefaultMessageHeaders.MessageKey, key)],
            new KafkaConsumerEndpoint("topic", Partition.Any, harness.Consumer.Configuration.Endpoints.Single()),
            harness.Consumer,
            new KafkaOffset("topic", 3, 42));

        ((IChunkAssemblingConsumer)harness.Consumer).GetChunkedMessageKey(envelope).ShouldBe(new ChunkedMessageKey("topic[3]", key));
    }

    [Fact]
    public async Task GroupChunks_ShouldReturnLastOffsetAndSetItOnFirstOne()
    {
        await using PipelineHarness harness = new(CatchUpMode.KeepConsuming);
        KafkaOffset firstOffset = new("topic", 3, 42);
        KafkaOffset lastOffset = new("topic", 3, 45);

        IReadOnlyCollection<IBrokerMessageIdentifier> commitIdentifiers =
            ((IChunkAssemblingConsumer)harness.Consumer).GroupChunks([firstOffset, new KafkaOffset("topic", 3, 43), lastOffset]);

        commitIdentifiers.ShouldBe([lastOffset]);
        firstOffset.LastChunkOffset.ShouldBe(new Offset(45));
        lastOffset.LastChunkOffset.ShouldBeNull();
    }

    [Fact]
    public async Task OnRecordReadAsync_ShouldCatchUp_WhenLastChunkedMessageIsIncomplete()
    {
        await using PipelineHarness harness = new(CatchUpMode.KeepConsuming, independent: false);
        await harness.StartAsync(0);

        await harness.DeliverAsync((0, 0));
        await harness.PollAsync(() => ChunkRecord(1, 0));
        await harness.PollAsync(() => ChunkRecord(2, 1));
        await harness.DeliverEndOfPartitionAsync(0, 3);

        // The chunks that will never be committed aren't waited for
        await harness.WaitUntilCaughtUpAsync();

        harness.StoredOffset(0).ShouldBe(1);
        harness.Subscribed.ShouldBe([(0, 0L)]);
        harness.Errors.ShouldBeEmpty();

        static ConsumeResult<byte[]?, byte[]?> ChunkRecord(long offset, int index)
        {
            ConsumeResult<byte[]?, byte[]?> record = PipelineHarness.Record(0, offset, "key");
            record.Message.Headers.Add(DefaultMessageHeaders.ChunkIndex, Encoding.UTF8.GetBytes($"{index}"));
            record.Message.Headers.Add(DefaultMessageHeaders.ChunksCount, "3"u8.ToArray());

            return record;
        }
    }
}
