// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Confluent.Kafka;
using Shouldly;
using Silverback.Messaging.Broker.Kafka.Mocks;
using Silverback.Messaging.Configuration.Kafka;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Testing.Messaging.Broker.Kafka.Mocks;

public partial class MockedConsumerGroupTests
{
    private const string BootstrapServers = "PLAINTEXT://mock";

    // The rebalances rely on the thread pool, which the tests running in parallel may starve: the timeout only detects what never
    // completes, like the default timeout of the testing helpers
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(30);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WaitUntilAllMessagesAreConsumedAsync_ShouldUseStoredOffsets_RegardlessOfCommit(bool commit)
    {
        MockedKafkaOptions options = new()
        {
            DefaultPartitionsCount = 1,
            PartitionsAssignmentDelay = TimeSpan.Zero
        };
        InMemoryTopicCollection topics = new(options, TimeProvider.System);
        using MockedConsumerGroup group = new("group", BootstrapServers, topics);
        using MockedConfluentConsumer consumer = GetConsumer(group, topics, options, PartitionAssignmentStrategy.RoundRobin);
        TopicPartition partition = new("topic", 0);
        topics.Get("topic", consumer.Config).Push(0, new Message<byte[]?, byte[]?> { Value = [1] }, Guid.Empty);
        consumer.Assign(new TopicPartitionOffset(partition, 0));
        consumer.Consume(TimeSpan.FromSeconds(1)).ShouldNotBeNull();

        using CancellationTokenSource timeout = new(WaitTimeout);
        Task wait = group.WaitUntilAllMessagesAreConsumedAsync([], timeout.Token).AsTask();
        Task committedWait = group.WaitUntilAllMessagesAreCommittedAsync([], timeout.Token).AsTask();

        wait.IsCompleted.ShouldBeFalse();

        consumer.StoreOffset(new TopicPartitionOffset(partition, 1));

        if (commit)
            consumer.Commit();

        await wait;
        await group.WaitUntilAllMessagesAreConsumedAsync([], timeout.Token);

        consumer.GetStoredOffset(partition).Offset.ShouldBe(new Offset(1));
        group.CommittedOffsets.Count.ShouldBe(commit ? 1 : 0);

        if (!commit)
            committedWait.IsCompleted.ShouldBeFalse();

        consumer.Commit().Count.ShouldBe(commit ? 0 : 1);
        await committedWait;

        consumer.Seek(new TopicPartitionOffset(partition, 0));
        Task replayWait = group.WaitUntilAllMessagesAreConsumedAsync([], timeout.Token).AsTask();

        replayWait.IsCompleted.ShouldBeFalse();

        consumer.StoreOffset(new TopicPartitionOffset(partition, 1));
        await replayWait;
    }

    [Fact]
    public async Task Rebalance_ShouldRevokeAndReassignUnchangedConsumer_WhenUsingRoundRobin()
    {
        RebalanceObservation observation =
            await ObserveDisjointConsumerDuringJoinAsync(PartitionAssignmentStrategy.RoundRobin);

        observation.AssignedCallbacks.Count.ShouldBe(2);
        observation.AssignedCallbacks[0].ShouldBe(observation.InitialAssignment, true);
        observation.AssignedCallbacks[1].ShouldBe(observation.InitialAssignment, true);
        observation.RevokedCallbacks.Count.ShouldBe(1);
        observation.RevokedCallbacks[0].ShouldBe(observation.InitialAssignment, true);
        observation.FinalAssignment.ShouldBe(observation.InitialAssignment, true);
    }

    [Fact]
    public async Task Rebalance_ShouldRetainPartitionsAndAssignEmptyIncrement_WhenUsingCooperativeSticky()
    {
        RebalanceObservation observation =
            await ObserveDisjointConsumerDuringJoinAsync(PartitionAssignmentStrategy.CooperativeSticky);

        observation.AssignedCallbacks.Count.ShouldBe(2);
        observation.AssignedCallbacks[0].ShouldBe(observation.InitialAssignment, true);
        observation.AssignedCallbacks[1].ShouldBeEmpty();
        observation.RevokedCallbacks.ShouldBeEmpty();
        observation.FinalAssignment.ShouldBe(observation.InitialAssignment, true);
    }

    [Fact]
    public async Task Remove_ShouldNotRebalance_WhenConsumerAlreadyUnsubscribed()
    {
        MockedKafkaOptions options = new()
        {
            PartitionsAssignmentDelay = TimeSpan.Zero
        };

        options.TopicPartitionsCount.Add("topic", 2);

        InMemoryTopicCollection topics = new(options, TimeProvider.System);
        using MockedConsumerGroup consumerGroup = new("group", BootstrapServers, topics);
        MockedConfluentConsumer leavingConsumer = GetConsumer(consumerGroup, topics, options, PartitionAssignmentStrategy.RoundRobin);
        MockedConfluentConsumer remainingConsumer = GetConsumer(consumerGroup, topics, options, PartitionAssignmentStrategy.RoundRobin);
        int revokedCallbacks = 0;

        remainingConsumer.PartitionsRevokedHandler = (_, partitions) =>
        {
            Interlocked.Increment(ref revokedCallbacks);
            return partitions;
        };

        leavingConsumer.Subscribe("topic");
        remainingConsumer.Subscribe("topic");

        using CancellationTokenSource consumerCancellationTokenSource = new();
        List<Task> consumerTasks =
        [
            StartConsumer(leavingConsumer, consumerCancellationTokenSource.Token),
            StartConsumer(remainingConsumer, consumerCancellationTokenSource.Token)
        ];

        try
        {
            await WaitUntilAllPartitionsAreAssignedAsync(consumerGroup);

            leavingConsumer.Unsubscribe();
            await WaitUntilAllPartitionsAreAssignedAsync(consumerGroup);
            int revokedCallbacksBeforeClose = revokedCallbacks;

            leavingConsumer.Close();
            consumerGroup.IsRebalanceScheduled.ShouldBeFalse();
            await WaitUntilAllPartitionsAreAssignedAsync(consumerGroup);

            revokedCallbacks.ShouldBe(revokedCallbacksBeforeClose);
            remainingConsumer.Assignment.Count.ShouldBe(2);
        }
        finally
        {
            await consumerCancellationTokenSource.CancelAsync();
            await Task.WhenAll(consumerTasks);
        }
    }

    [Theory]
    [InlineData(PartitionAssignmentStrategy.CooperativeSticky, true)]
    [InlineData(PartitionAssignmentStrategy.CooperativeSticky, false)]
    [InlineData(PartitionAssignmentStrategy.RoundRobin, true)]
    [InlineData(PartitionAssignmentStrategy.RoundRobin, false)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Invoked by Consume, before the disposal")]
    public async Task Subscribe_ShouldRevokePreviousPartitions_WhenSubscribingToOtherTopic(
        PartitionAssignmentStrategy assignmentStrategy,
        bool rebalanceWhileAssigning)
    {
        MockedKafkaOptions options = new()
        {
            DefaultPartitionsCount = 1,
            PartitionsAssignmentDelay = TimeSpan.Zero
        };
        InMemoryTopicCollection topics = new(options, TimeProvider.System);
        using MockedConsumerGroup group = new("group", BootstrapServers, topics);
        using MockedConfluentConsumer consumer = GetConsumer(group, topics, options, assignmentStrategy);
        using CancellationTokenSource timeout = new(WaitTimeout);
        List<string> callbacks = [];

        consumer.PartitionsAssignedHandler = (_, partitions) =>
        {
            callbacks.AddRange(partitions.Select(partition => $"assigned {partition.Topic}"));

            if (callbacks.Count == 1 && rebalanceWhileAssigning)
                group.Rebalance();

            return partitions.Select(partition => new TopicPartitionOffset(partition, Offset.Unset));
        };

        consumer.PartitionsRevokedHandler = (_, partitions) =>
        {
            callbacks.AddRange(partitions.Select(partition => $"revoked {partition.Topic}"));

            return partitions;
        };

        consumer.Subscribe("topic1");

        while (callbacks.Count == 0)
        {
            consumer.Consume(TimeSpan.FromMilliseconds(10));
            await Task.Delay(10, timeout.Token);
        }

        consumer.Subscribe("topic2");

        while (!consumer.PartitionsAssigned || consumer.Assignment.Exists(partition => partition.Topic == "topic1"))
        {
            consumer.Consume(TimeSpan.FromMilliseconds(10));
            await Task.Delay(10, timeout.Token);
        }

        // The overlapping rebalance might revoke and assign the first topic once more before the subscription changes
        callbacks.Count(callback => callback == "revoked topic1")
            .ShouldBe(callbacks.Count(callback => callback == "assigned topic1"));
        callbacks.Count(callback => callback == "assigned topic2").ShouldBe(1);
        callbacks[^1].ShouldBe("assigned topic2");
        consumer.Assignment.ShouldBe([new TopicPartition("topic2", 0)]);
    }

    [Fact]
    public async Task Subscribe_ShouldAssignPartitionsOfExistingTopicsMatchingPattern()
    {
        MockedKafkaOptions options = new()
        {
            DefaultPartitionsCount = 2,
            PartitionsAssignmentDelay = TimeSpan.Zero
        };
        InMemoryTopicCollection topics = new(options, TimeProvider.System);
        topics.Get("topic-a", BootstrapServers);
        topics.Get("topic-b", BootstrapServers);
        topics.Get("other", BootstrapServers);
        topics.Get("topic-c", "PLAINTEXT://other-cluster");
        using MockedConsumerGroup consumerGroup = new("group", BootstrapServers, topics);
        MockedConfluentConsumer consumer = GetConsumer(consumerGroup, topics, options, PartitionAssignmentStrategy.RoundRobin);

        consumer.Subscribe("^topic-");

        using CancellationTokenSource consumerCancellationTokenSource = new();
        Task consumerTask = StartConsumer(consumer, consumerCancellationTokenSource.Token);

        try
        {
            await WaitUntilAllPartitionsAreAssignedAsync(consumerGroup);

            consumer.Assignment.ShouldBe(
                [
                    new TopicPartition("topic-a", 0),
                    new TopicPartition("topic-a", 1),
                    new TopicPartition("topic-b", 0),
                    new TopicPartition("topic-b", 1)
                ],
                true);
            topics.Count.ShouldBe(4);
        }
        finally
        {
            await consumerCancellationTokenSource.CancelAsync();
            await consumerTask;
        }
    }

    [Fact]
    public async Task Subscribe_ShouldAssignPartitionsOfTopicsMatchingEntirePattern_WhenUsingConsumerProtocol()
    {
        MockedKafkaOptions options = new()
        {
            DefaultPartitionsCount = 1,
            PartitionsAssignmentDelay = TimeSpan.Zero
        };
        InMemoryTopicCollection topics = new(options, TimeProvider.System);
        topics.Get("topic", BootstrapServers);
        topics.Get("topic-a", BootstrapServers);
        using MockedConsumerGroup consumerGroup = new("group", BootstrapServers, topics);
        MockedConfluentConsumer consumer = new(
            new ConsumerConfig
            {
                BootstrapServers = BootstrapServers,
                EnableAutoCommit = false,
                GroupId = "group",
                GroupProtocol = GroupProtocol.Consumer
            },
            topics,
            consumerGroup,
            options);

        consumer.Subscribe("^topic");

        using CancellationTokenSource consumerCancellationTokenSource = new();
        Task consumerTask = StartConsumer(consumer, consumerCancellationTokenSource.Token);

        try
        {
            await WaitUntilAllPartitionsAreAssignedAsync(consumerGroup);

            // Like the broker, the consumer protocol requires the pattern to match the entire topic name
            consumer.Assignment.ShouldBe([new TopicPartition("topic", 0)]);

            consumerGroup.OnTopicCreated(topics.Get("topic-b", BootstrapServers));

            consumerGroup.IsRebalanceScheduled.ShouldBeFalse();
        }
        finally
        {
            await consumerCancellationTokenSource.CancelAsync();
            await consumerTask;
        }
    }

    [Fact]
    public async Task OnTopicCreated_ShouldAssignPartitionsOfNewTopic_WhenMatchingPattern()
    {
        MockedKafkaOptions options = new()
        {
            DefaultPartitionsCount = 1,
            PartitionsAssignmentDelay = TimeSpan.Zero
        };
        InMemoryTopicCollection topics = new(options, TimeProvider.System);
        topics.Get("topic-a", BootstrapServers);
        using MockedConsumerGroup consumerGroup = new("group", BootstrapServers, topics);
        MockedConfluentConsumer consumer = GetConsumer(consumerGroup, topics, options, PartitionAssignmentStrategy.RoundRobin);

        consumer.Subscribe(["other", "^topic-"]);

        using CancellationTokenSource consumerCancellationTokenSource = new();
        Task consumerTask = StartConsumer(consumer, consumerCancellationTokenSource.Token);

        try
        {
            await WaitUntilAllPartitionsAreAssignedAsync(consumerGroup);

            consumer.Assignment.ShouldBe([new TopicPartition("other", 0), new TopicPartition("topic-a", 0)], true);

            consumerGroup.OnTopicCreated(topics.Get("unrelated", BootstrapServers));
            consumerGroup.OnTopicCreated(topics.Get("topic-b", "PLAINTEXT://other-cluster"));

            consumerGroup.IsRebalanceScheduled.ShouldBeFalse();

            consumerGroup.OnTopicCreated(topics.Get("topic-b", BootstrapServers));
            await WaitUntilAllPartitionsAreAssignedAsync(consumerGroup);

            consumer.Assignment.ShouldBe(
                [
                    new TopicPartition("other", 0),
                    new TopicPartition("topic-a", 0),
                    new TopicPartition("topic-b", 0)
                ],
                true);
        }
        finally
        {
            await consumerCancellationTokenSource.CancelAsync();
            await consumerTask;
        }
    }

    [Fact]
    public async Task WaitUntilAllMessagesAreConsumedAsync_ShouldWaitForTopicsMatchingPattern()
    {
        MockedKafkaOptions options = new()
        {
            DefaultPartitionsCount = 1,
            PartitionsAssignmentDelay = TimeSpan.Zero
        };
        InMemoryTopicCollection topics = new(options, TimeProvider.System);
        using MockedConsumerGroup group = new("group", BootstrapServers, topics);
        using MockedConfluentConsumer consumer = GetConsumer(group, topics, options, PartitionAssignmentStrategy.RoundRobin);
        TopicPartition patternPartition = new("topic-a", 0);
        TopicPartition otherPartition = new("other", 0);
        topics.Get("topic-a", consumer.Config).Push(0, new Message<byte[]?, byte[]?> { Value = [1] }, Guid.Empty);
        topics.Get("other", consumer.Config).Push(0, new Message<byte[]?, byte[]?> { Value = [2] }, Guid.Empty);
        consumer.Assign([new TopicPartitionOffset(patternPartition, 0), new TopicPartitionOffset(otherPartition, 0)]);
        consumer.Consume(TimeSpan.FromSeconds(1)).ShouldNotBeNull();
        consumer.Consume(TimeSpan.FromSeconds(1)).ShouldNotBeNull();

        using CancellationTokenSource timeout = new(WaitTimeout);
        consumer.StoreOffset(new TopicPartitionOffset(otherPartition, 1));
        await group.WaitUntilAllMessagesAreConsumedAsync(["other"], timeout.Token);

        // The group is settled: the wait would complete synchronously if the pattern didn't match the pending partition
        Task patternWait = group.WaitUntilAllMessagesAreConsumedAsync(["^topic-"], timeout.Token).AsTask();

        patternWait.IsCompleted.ShouldBeFalse();

        consumer.StoreOffset(new TopicPartitionOffset(patternPartition, 1));
        await patternWait;
    }

    [Fact]
    public async Task Unassign_ShouldRemoveManualAssignment()
    {
        MockedKafkaOptions options = new()
        {
            DefaultPartitionsCount = 1,
            PartitionsAssignmentDelay = TimeSpan.Zero
        };
        InMemoryTopicCollection topics = new(options, TimeProvider.System);
        using MockedConsumerGroup group = new("group", BootstrapServers, topics);
        MockedConfluentConsumer consumer = GetConsumer(group, topics, options, PartitionAssignmentStrategy.RoundRobin);
        TopicPartition partition = new("topic", 0);
        topics.Get("topic", consumer.Config).Push(0, new Message<byte[]?, byte[]?> { Value = [1] }, Guid.Empty);
        consumer.Assign(new TopicPartitionOffset(partition, 0));
        using CancellationTokenSource timeout = new(WaitTimeout);

        Task wait = group.WaitUntilAllMessagesAreConsumedAsync([], timeout.Token).AsTask();

        group.GetAssignment(consumer).ShouldBe([partition]);
        wait.IsCompleted.ShouldBeFalse();

        consumer.Unassign();

        group.GetAssignment(consumer).ShouldBeEmpty();
        await wait;

        // The consumer that left the group completes its (empty) assignment once the triggered rebalance is over
        using CancellationTokenSource assignmentTimeout = new(WaitTimeout);

        while (!assignmentTimeout.IsCancellationRequested && !consumer.EnsurePartitionsAssigned(CancellationToken.None))
        {
            await Task.Delay(10, CancellationToken.None);
        }

        consumer.PartitionsAssigned.ShouldBeTrue();

        consumer.Assignment.ShouldBeEmpty();
        consumer.Consume(TimeSpan.FromMilliseconds(50)).ShouldBeNull();
    }

    [Fact]
    public void GetCommittedOffsetsCount_ShouldSumCommittedOffsetsOfTopic()
    {
        using MockedConsumerGroup group = new("group", BootstrapServers, new InMemoryTopicCollection(new MockedKafkaOptions(), TimeProvider.System));

        group.Commit(
            [
                new TopicPartitionOffset("topic1", 0, 3),
                new TopicPartitionOffset("topic1", 1, 4),
                new TopicPartitionOffset("topic2", 0, 10)
            ]);
        group.Commit([new TopicPartitionOffset("topic1", 0, 5)]);

        group.GetCommittedOffsetsCount("topic1").ShouldBe(9);
        group.GetCommittedOffsetsCount("topic2").ShouldBe(10);
        group.GetCommittedOffsetsCount("topic3").ShouldBe(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Invoked by Consume, before the disposal")]
    public async Task LoseAssignment_ShouldInvokeLostHandlerWithWholeAssignmentThenAssignPartitionsAgain(bool setLostHandler)
    {
        MockedKafkaOptions options = new()
        {
            DefaultPartitionsCount = 2,
            PartitionsAssignmentDelay = TimeSpan.Zero
        };
        InMemoryTopicCollection topics = new(options, TimeProvider.System);
        using MockedConsumerGroup group = new("group", BootstrapServers, topics);
        using MockedConfluentConsumer consumer = GetConsumer(group, topics, options, PartitionAssignmentStrategy.CooperativeSticky);
        List<string> callbacks = [];

        consumer.PartitionsAssignedHandler = (_, partitions) =>
        {
            callbacks.Add($"assigned {partitions.Count}");

            return partitions.Select(partition => new TopicPartitionOffset(partition, Offset.Unset));
        };
        consumer.PartitionsRevokedHandler = (_, partitions) =>
        {
            callbacks.Add($"revoked {partitions.Count}");

            return partitions;
        };

        if (setLostHandler)
            consumer.PartitionsLostHandler = (_, partitions) => callbacks.Add($"lost {partitions.Count} of {consumer.Assignment.Count}");

        consumer.Subscribe("topic");
        await PollUntilAssignedAsync(consumer);
        TopicPartition partition = consumer.Assignment[0];
        consumer.StoreOffset(new TopicPartitionOffset(partition, 3));

        group.LoseAssignment(partition);

        // The consumer doesn't know it until it polls, but its commits are already refused
        callbacks.ShouldBe(["assigned 2"]);
        Should.Throw<KafkaException>(consumer.Commit).Error.Code.ShouldBe(ErrorCode.Local_AssignmentLost);

        await PollUntilAssignedAsync(consumer);

        callbacks.ShouldBe(["assigned 2", setLostHandler ? "lost 2 of 2" : "revoked 2", "assigned 2"]);
        consumer.Assignment.Count.ShouldBe(2);
        consumer.Commit().ShouldBeEmpty();
        group.CommittedOffsets.ShouldBeEmpty();

        // The new assignment isn't lost
        consumer.StoreOffset(new TopicPartitionOffset(partition, 1));
        consumer.Commit().ShouldBe([new TopicPartitionOffset(partition, 1)]);
    }

    [Fact]
    public async Task LoseAssignment_ShouldNotCommitWhenReleasingPartitions_WhenAutoCommitIsEnabled()
    {
        MockedKafkaOptions options = new()
        {
            DefaultPartitionsCount = 1,
            OverriddenAutoCommitIntervalMs = 3_600_000,
            PartitionsAssignmentDelay = TimeSpan.Zero
        };
        InMemoryTopicCollection topics = new(options, TimeProvider.System);
        using MockedConsumerGroup group = new("group", BootstrapServers, topics);
        using MockedConfluentConsumer consumer = new(
            new ConsumerConfig
            {
                BootstrapServers = BootstrapServers,
                GroupId = "group",
                EnableAutoCommit = true
            },
            topics,
            group,
            options);

        consumer.Subscribe("topic");
        await PollUntilAssignedAsync(consumer);
        consumer.StoreOffset(new TopicPartitionOffset("topic", 0, 3));

        group.LoseAssignment(new TopicPartition("topic", 0));
        await PollUntilAssignedAsync(consumer);

        group.CommittedOffsets.ShouldBeEmpty();
    }

    [Fact]
    public async Task LoseAssignment_ShouldNotInvokeLostHandler_WhenConsumerDoesNotKnowAssignmentYet()
    {
        MockedKafkaOptions options = new()
        {
            DefaultPartitionsCount = 1,
            PartitionsAssignmentDelay = TimeSpan.Zero
        };
        InMemoryTopicCollection topics = new(options, TimeProvider.System);
        using MockedConsumerGroup group = new("group", BootstrapServers, topics);
        using MockedConfluentConsumer consumer = GetConsumer(group, topics, options, PartitionAssignmentStrategy.CooperativeSticky);
        TopicPartition partition = new("topic", 0);
        int lossesCount = 0;
        consumer.PartitionsLostHandler = (_, _) => lossesCount++;

        // The group assigns the partition, but the consumer never polls
        consumer.Subscribe("topic");
        await AsyncTestingUtil.WaitAsync(() => group.GetAssignment(consumer).Count == 1, WaitTimeout);

        group.LoseAssignment(partition);
        await PollUntilAssignedAsync(consumer);

        lossesCount.ShouldBe(0);
        consumer.StoreOffset(new TopicPartitionOffset(partition, 1));
        consumer.Commit().ShouldBe([new TopicPartitionOffset(partition, 1)]);
    }

    [Fact]
    public async Task LoseAssignment_ShouldInvokeLostHandlerWhenClosing_WhenNotPolledSince()
    {
        MockedKafkaOptions options = new()
        {
            DefaultPartitionsCount = 1,
            PartitionsAssignmentDelay = TimeSpan.Zero
        };
        InMemoryTopicCollection topics = new(options, TimeProvider.System);
        using MockedConsumerGroup group = new("group", BootstrapServers, topics);
        using MockedConfluentConsumer consumer = GetConsumer(group, topics, options, PartitionAssignmentStrategy.CooperativeSticky);
        List<TopicPartitionOffset> lostPartitions = [];
        consumer.PartitionsLostHandler = (_, partitions) => lostPartitions.AddRange(partitions);

        consumer.Subscribe("topic");
        await PollUntilAssignedAsync(consumer);

        group.LoseAssignment(new TopicPartition("topic", 0));
        consumer.Close();

        lostPartitions.Select(partition => partition.TopicPartition).ShouldBe([new TopicPartition("topic", 0)]);
        consumer.Assignment.ShouldBeEmpty();
    }

    [Fact]
    public async Task LoseAssignment_ShouldReportSingleLoss_WhenPolledAfterPartitionsAreAssignedAgain()
    {
        MockedKafkaOptions options = new()
        {
            DefaultPartitionsCount = 1,
            PartitionsAssignmentDelay = TimeSpan.Zero
        };
        InMemoryTopicCollection topics = new(options, TimeProvider.System);
        using MockedConsumerGroup group = new("group", BootstrapServers, topics);
        using MockedConfluentConsumer consumer = GetConsumer(group, topics, options, PartitionAssignmentStrategy.CooperativeSticky);
        int lossesCount = 0;
        consumer.PartitionsLostHandler = (_, _) => lossesCount++;

        consumer.Subscribe("topic");
        await PollUntilAssignedAsync(consumer);

        group.LoseAssignment(new TopicPartition("topic", 0));
        await AsyncTestingUtil.WaitAsync(() => group is { IsRebalanceScheduled: false, IsRebalancing: false }, WaitTimeout);
        await PollUntilAssignedAsync(consumer);
        consumer.Consume(TimeSpan.FromMilliseconds(10));

        lossesCount.ShouldBe(1);
        consumer.Assignment.ShouldBe([new TopicPartition("topic", 0)]);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Invoked by Consume, before the disposal")]
    public async Task LoseAssignment_ShouldInvokeLostHandler_WhenLostWhileAssignedHandlerIsRunning()
    {
        MockedKafkaOptions options = new()
        {
            DefaultPartitionsCount = 1,
            PartitionsAssignmentDelay = TimeSpan.Zero
        };
        InMemoryTopicCollection topics = new(options, TimeProvider.System);
        using MockedConsumerGroup group = new("group", BootstrapServers, topics);
        using MockedConfluentConsumer consumer = GetConsumer(group, topics, options, PartitionAssignmentStrategy.CooperativeSticky);
        List<string> callbacks = [];
        consumer.PartitionsAssignedHandler = (_, partitions) =>
        {
            callbacks.Add("assigned");

            if (callbacks.Count == 1)
                group.LoseAssignment(partitions[0]);

            return partitions.Select(partition => new TopicPartitionOffset(partition, Offset.Unset));
        };
        consumer.PartitionsLostHandler = (_, _) => callbacks.Add("lost");

        consumer.Subscribe("topic");
        using CancellationTokenSource timeout = new(WaitTimeout);

        while (callbacks.Count < 3 || !consumer.PartitionsAssigned)
        {
            consumer.Consume(TimeSpan.FromMilliseconds(10));
            await Task.Delay(10, timeout.Token);
        }

        callbacks.ShouldBe(["assigned", "lost", "assigned"]);
        consumer.Assignment.ShouldBe([new TopicPartition("topic", 0)]);
    }

    private static async Task<RebalanceObservation> ObserveDisjointConsumerDuringJoinAsync(PartitionAssignmentStrategy assignmentStrategy)
    {
        MockedKafkaOptions options = new()
        {
            PartitionsAssignmentDelay = TimeSpan.Zero
        };

        options.TopicPartitionsCount.Add("topic1", 4);
        options.TopicPartitionsCount.Add("topic2", 4);
        options.TopicPartitionsCount.Add("topic3", 4);
        options.TopicPartitionsCount.Add("topic4", 4);

        InMemoryTopicCollection topics = new(options, TimeProvider.System);
        using MockedConsumerGroup consumerGroup = new("group", BootstrapServers, topics);
        MockedConfluentConsumer consumer1 = GetConsumer(consumerGroup, topics, options, assignmentStrategy);
        MockedConfluentConsumer unaffectedConsumer = GetConsumer(consumerGroup, topics, options, assignmentStrategy);
        ConcurrentQueue<TopicPartition[]> assignedCallbacks = new();
        ConcurrentQueue<TopicPartition[]> revokedCallbacks = new();

        unaffectedConsumer.PartitionsAssignedHandler = (_, partitions) =>
        {
            assignedCallbacks.Enqueue([.. partitions]);
            return partitions.Select(partition => new TopicPartitionOffset(partition, Offset.Unset));
        };

        unaffectedConsumer.PartitionsRevokedHandler = (_, partitions) =>
        {
            revokedCallbacks.Enqueue([.. partitions.Select(partition => partition.TopicPartition)]);
            return partitions;
        };

        consumer1.Subscribe(["topic1", "topic2"]);
        unaffectedConsumer.Subscribe(["topic3", "topic4"]);

        using CancellationTokenSource consumerCancellationTokenSource = new();
        List<Task> consumerTasks =
        [
            StartConsumer(consumer1, consumerCancellationTokenSource.Token),
            StartConsumer(unaffectedConsumer, consumerCancellationTokenSource.Token)
        ];

        try
        {
            await WaitUntilAllPartitionsAreAssignedAsync(consumerGroup);

            TopicPartition[] initialAssignment = [.. unaffectedConsumer.Assignment];

            MockedConfluentConsumer joiningConsumer =
                GetConsumer(consumerGroup, topics, options, assignmentStrategy);

            joiningConsumer.Subscribe(["topic1", "topic2"]);
            consumerTasks.Add(StartConsumer(joiningConsumer, consumerCancellationTokenSource.Token));

            await WaitUntilAllPartitionsAreAssignedAsync(consumerGroup);

            return new RebalanceObservation(
                initialAssignment,
                [.. unaffectedConsumer.Assignment],
                [.. assignedCallbacks],
                [.. revokedCallbacks]);
        }
        finally
        {
            await consumerCancellationTokenSource.CancelAsync();
            await Task.WhenAll(consumerTasks);
        }
    }

    private static async Task PollUntilAssignedAsync(MockedConfluentConsumer consumer)
    {
        using CancellationTokenSource timeout = new(WaitTimeout);

        do
        {
            consumer.Consume(TimeSpan.FromMilliseconds(10));
            await Task.Delay(10, timeout.Token);
        }
        while (!consumer.PartitionsAssigned);
    }

    private static MockedConfluentConsumer GetConsumer(
        MockedConsumerGroup consumerGroup,
        IInMemoryTopicCollection topics,
        IMockedKafkaOptions options,
        PartitionAssignmentStrategy assignmentStrategy) =>
        new(
            new ConsumerConfig
            {
                BootstrapServers = BootstrapServers,
                EnableAutoCommit = false,
                GroupId = "group",
                PartitionAssignmentStrategy = assignmentStrategy
            },
            topics,
            consumerGroup,
            options);

    // Like the KafkaConsumer's consume loop, the blocking Consume runs on a dedicated thread: on a thread pool thread it would add to
    // the starvation that the tests running in parallel may cause, delaying the continuations the mocked rebalance relies on
    private static Task StartConsumer(MockedConfluentConsumer consumer, CancellationToken cancellationToken) =>
        Task.Factory.StartNew(
            () =>
            {
                try
                {
                    consumer.Consume(cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // Expected when stopping the background consume loop.
                }
            },
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);

    private static async Task WaitUntilAllPartitionsAreAssignedAsync(MockedConsumerGroup consumerGroup)
    {
        using CancellationTokenSource timeout = new(WaitTimeout);
        await consumerGroup.WaitUntilAllMessagesAreConsumedAsync([], timeout.Token);
    }

    private sealed record RebalanceObservation(
        TopicPartition[] InitialAssignment,
        TopicPartition[] FinalAssignment,
        IReadOnlyList<TopicPartition[]> AssignedCallbacks,
        IReadOnlyList<TopicPartition[]> RevokedCallbacks);
}
