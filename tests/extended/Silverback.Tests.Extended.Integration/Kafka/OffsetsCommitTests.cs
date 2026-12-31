// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Configuration.Kafka;
using Silverback.Tests.Extended.Integration.TestHost;
using Silverback.Tests.Extended.Integration.TestHost.Kafka;
using Silverback.Tests.Extended.Shared.Kafka;
using Xunit;

namespace Silverback.Tests.Extended.Integration.Kafka;

// The client library never lowers a committed offset by itself, except for the auto-commit when the partitions are released
[Collection(KafkaCollection.Name)]
[Trait("Type", "Integration")]
[Trait("Dependency", "Docker")]
[Trait("Broker", "Kafka")]
public class OffsetsCommitTests : BrokerHarnessTests<KafkaTestHarness>
{
    private readonly ConcurrentQueue<int> _received = new();

    private readonly TopicPartition _partition;

    private readonly TopicPartition _otherPartition;

    private readonly string _groupId;

    private int _blockingSequence = -1;

    [SuppressMessage("Style", "IDE0060:Remove unused parameter", Justification = "Declares the fixture starting the infrastructure, so that xUnit verifies that the collection provides it")]
    [SuppressMessage("ReSharper", "UnusedParameter.Local", Justification = "Declares the fixture starting the infrastructure, so that xUnit verifies that the collection provides it")]
    public OffsetsCommitTests(KafkaFixture fixture, ITestOutputHelper output)
        : base(new KafkaTestHarness("commit", output))
    {
        _partition = new TopicPartition(Harness.Prefix + "-records", 0);
        _otherPartition = new TopicPartition(_partition.Topic, 1);
        _groupId = Harness.Prefix + "-group";
    }

    private KafkaConsumer Consumer => Harness.Services.GetRequiredService<IConsumerCollection>().OfType<KafkaConsumer>().Single();

    // With the long interval, only the unassignment and the explicit commits can send the offsets
    [Theory]
    [InlineData(null)]
    [InlineData(100)]
    [InlineData(3_600_000)]
    public async Task Commit_ShouldLowerOffset_WhenMessageIsProcessedAfterSeekingBack(int? autoCommitIntervalMs)
    {
        await Harness.CreateTopicsAsync(_partition.Topic);
        ConfigureConsumer(false, consumer => ConfigureCommit(consumer, autoCommitIntervalMs));
        await Harness.StartHostAsync();
        await ProduceAsync(0, 5);
        await Harness.WaitUntilAsync(() => _received.Count == 5, "the messages");
        await Consumer.Client.DisconnectAsync();
        ReadCommittedOffset().ShouldBe(new Offset(5));

        await Consumer.Client.ConnectAsync();
        await ProduceAsync(5, 1);
        await Harness.WaitUntilAsync(() => _received.Count == 6, "the message after the reconnection");
        _blockingSequence = 2;
        Consumer.Seek(new TopicPartitionOffset(_partition, 1));
        await Harness.WaitUntilAsync(() => _received.Count == 8, "the messages after the seek");
        _blockingSequence = -1;
        await Consumer.Client.DisconnectAsync();

        ReadCommittedOffset().ShouldBe(new Offset(2));

        await Consumer.Client.ConnectAsync();
        await Harness.WaitUntilAsync(() => _received.Count == 12, "the messages after the restart");
        await Harness.StopHostAsync();

        _received.ShouldBe([0, 1, 2, 3, 4, 5, 1, 2, 2, 3, 4, 5]);
        ReadCommittedOffset().ShouldBe(new Offset(6));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(100)]
    public async Task Seek_ShouldNotChangeCommittedOffset_WhenNothingIsProcessedAfterIt(int? autoCommitIntervalMs)
    {
        await Harness.CreateTopicsAsync(_partition.Topic);
        ConfigureConsumer(false, consumer => ConfigureCommit(consumer, autoCommitIntervalMs));
        await Harness.StartHostAsync();
        await ProduceAsync(0, 3);
        await Harness.WaitUntilAsync(() => _received.Count == 3, "the messages");

        _blockingSequence = 1;
        Consumer.Seek(new TopicPartitionOffset(_partition, 1));
        await Harness.WaitUntilAsync(() => _received.Count == 4, "the message after the seek");
        await Harness.StopHostAsync();

        ReadCommittedOffset().ShouldBe(new Offset(3));
    }

    // The new offsets of the partitions are lower, and the ones committed before aren't valid anymore, also in the partition that didn't
    // receive any message yet
    [Theory]
    [InlineData(null, false)]
    [InlineData(null, true)]
    [InlineData(100, false)]
    [InlineData(100, true)]
    public async Task Commit_ShouldLowerOffset_WhenTopicIsRecreated(int? autoCommitIntervalMs, bool isStaticAssignment)
    {
        await Harness.CreateTopicsAsync(2, _partition.Topic);
        ConfigureConsumer(isStaticAssignment, consumer => ConfigureCommit(consumer, autoCommitIntervalMs));
        await Harness.StartHostAsync();
        await ProduceAsync(0, 5);
        await ProduceAsync(_otherPartition, 5, 4);
        await Harness.WaitUntilAsync(
            () => _received.Count == 9 && ReadCommittedOffset() == 5 && ReadCommittedOffset(_otherPartition) == 4,
            "the commit of the messages");

        await RecreateTopicAsync();
        await ProduceAsync(10, 2);
        await Harness.WaitUntilAsync(() => _received.Contains(11), "the messages of the new topic", TimeSpan.FromSeconds(60));

        // Left to the release of the partitions with the auto-commit
        if (autoCommitIntervalMs == null)
            await Harness.WaitUntilAsync(() => ReadCommittedOffset() == 2, "the commit of the messages of the new topic");

        ReadCommittedOffset(_otherPartition).ShouldBeOneOf(Offset.Unset, new Offset(4));

        await ProduceAsync(_otherPartition, 12, 1);
        await Harness.WaitUntilAsync(() => _received.Contains(12), "the message of the other partition");
        await Harness.StopHostAsync();

        ReadCommittedOffset().ShouldBe(new Offset(2));
        ReadCommittedOffset(_otherPartition).ShouldBe(new Offset(1));
    }

    private static void ConfigureCommit(KafkaConsumerConfigurationBuilder consumer, int? autoCommitIntervalMs)
    {
        if (autoCommitIntervalMs == null)
            consumer.CommitOffsetEach(1);
        else
            consumer.EnableAutoCommit().WithAutoCommitIntervalMs(autoCommitIntervalMs);
    }

    private void ConfigureConsumer(bool isStaticAssignment, Action<KafkaConsumerConfigurationBuilder> configure)
    {
        Harness.ConfigureSilverback(silverback => silverback
            .AddDelegateSubscriber<ReconciliationMessage, CancellationToken>(HandleAsync));
        Harness.AddClients(clients => clients
            .AddConsumer(consumer =>
            {
                consumer
                    .WithGroupId(_groupId)
                    .AutoResetOffsetToEarliest()
                    .Consume<ReconciliationMessage>(endpoint =>
                    {
                        if (isStaticAssignment)
                        {
                            endpoint.ConsumeFrom(
                                new TopicPartitionOffset(_partition, Offset.Beginning),
                                new TopicPartitionOffset(_otherPartition, Offset.Beginning));
                        }
                        else
                        {
                            endpoint.ConsumeFrom(_partition.Topic);
                        }

                        endpoint.DeserializeJson(deserializer => deserializer.IgnoreMessageTypeHeader());
                    });

                configure.Invoke(consumer);
            }));

        Task HandleAsync(ReconciliationMessage message, CancellationToken cancellationToken)
        {
            // Read first, since a test can change it as soon as the message is received
            int blockingSequence = _blockingSequence;
            _received.Enqueue(message.Sequence);

            return message.Sequence == blockingSequence
                ? Task.Delay(Timeout.Infinite, cancellationToken)
                : Task.CompletedTask;
        }
    }

    private Task ProduceAsync(int firstSequence, int count) => ProduceAsync(_partition, firstSequence, count);

    private async Task ProduceAsync(TopicPartition partition, int firstSequence, int count)
    {
        for (int i = 0; i < count; i++)
        {
            await Harness.ProduceJsonAsync(partition, new ReconciliationMessage(0, firstSequence + i));
        }
    }

    private async Task RecreateTopicAsync()
    {
        await Harness.Admin.DeleteTopicsAsync([_partition.Topic]);
        Stopwatch stopwatch = Stopwatch.StartNew();

        while (true)
        {
            try
            {
                await Harness.CreateTopicsAsync(2, _partition.Topic);
                return;
            }
            catch (CreateTopicsException ex) when (
                ex.Results.All(result => result.Error.Code == ErrorCode.TopicAlreadyExists) && stopwatch.Elapsed < Harness.Timeout)
            {
                // The deletion is asynchronous
                await Task.Delay(100);
            }
        }
    }

    private Offset ReadCommittedOffset() => ReadCommittedOffset(_partition);

    private Offset ReadCommittedOffset(TopicPartition partition)
    {
        using IConsumer<Ignore, Ignore> observer = new ConsumerBuilder<Ignore, Ignore>(
            new ConsumerConfig
            {
                BootstrapServers = KafkaFixture.BootstrapServers,
                GroupId = _groupId,
                EnableAutoCommit = false
            }).Build();

        return observer.Committed([partition], TimeSpan.FromSeconds(5)).Single().Offset;
    }
}
