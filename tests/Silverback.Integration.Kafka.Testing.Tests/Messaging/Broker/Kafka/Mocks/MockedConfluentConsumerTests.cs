// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Confluent.Kafka;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Broker.Kafka.Mocks;
using Silverback.Messaging.Configuration.Kafka;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Testing.Messaging.Broker.Kafka.Mocks;

public class MockedConfluentConsumerTests
{
    private const string MockBootstrapServers = "PLAINTEXT://mock";

    private static readonly TopicPartition Partition0 = new("topic", 0);

    private static readonly TopicPartition Partition1 = new("topic", 1);

    private static readonly Dictionary<string, Action<MockedConfluentConsumer>> NotSupportedMemberCalls = new()
    {
        ["Handle"] = consumer => _ = consumer.Handle,
        ["AddBrokers"] = consumer => consumer.AddBrokers("broker"),
        ["IncrementalAssign(TopicPartitionOffset)"] = consumer => consumer.IncrementalAssign([new TopicPartitionOffset(Partition0, 0)]),
        ["IncrementalAssign(TopicPartition)"] = consumer => consumer.IncrementalAssign([Partition0]),
        ["IncrementalUnassign"] = consumer => consumer.IncrementalUnassign([Partition0]),
        ["Commit(ConsumeResult)"] = consumer => consumer.Commit(new ConsumeResult<byte[]?, byte[]?>()),
        ["Committed"] = consumer => consumer.Committed(TimeSpan.Zero),
        ["Committed(TopicPartition)"] = consumer => consumer.Committed([Partition0], TimeSpan.Zero),
        ["GetWatermarkOffsets"] = consumer => consumer.GetWatermarkOffsets(Partition0),
        ["QueryWatermarkOffsets"] = consumer => consumer.QueryWatermarkOffsets(Partition0, TimeSpan.Zero),
        ["SetSaslCredentials"] = consumer => consumer.SetSaslCredentials("user", "test")
    };

    public static TheoryData<string> NotSupportedMembers => [.. NotSupportedMemberCalls.Keys];

    public static TheoryData<long, long?, long> StartingOffsets => new()
    {
        { 1, null, 1 },
        { 1, 2, 1 },
        { Offset.Beginning.Value, 2, 0 },
        { -2001, 2, 2 }, // Relative to the end: the last record
        { -2003, 2, 0 },
        { -2005, 2, 0 }, // Before the first record
        { Offset.Stored.Value, 2, 2 },
        { Offset.Stored.Value, null, 0 },
        { Offset.Unset.Value, 2, 2 },
        { Offset.Unset.Value, null, 0 }
    };

    [Fact]
    public void Constructor_ShouldJoinConsumerGroup()
    {
        MockedKafkaOptions options = new();
        InMemoryTopicCollection topics = new(options, TimeProvider.System);
        MockedConsumerGroupsCollection consumerGroups = new(topics);
        ConsumerConfig config = new()
        {
            BootstrapServers = MockBootstrapServers,
            EnableAutoCommit = false,
            GroupId = "group"
        };

        using MockedConfluentConsumer consumer = new(config, topics, consumerGroups, options);

        consumer.ConsumerGroupMetadata.ShouldBeOfType<MockedConsumerGroupMetadata>().ConsumerGroup
            .ShouldBeSameAs(consumerGroups.Get("group", MockBootstrapServers));
        consumerGroups.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Constructor_ShouldJoinNewConsumerGroup_WhenGroupIdIsNotSet(string? groupId)
    {
        MockedKafkaOptions options = new();
        InMemoryTopicCollection topics = new(options, TimeProvider.System);
        MockedConsumerGroupsCollection consumerGroups = new(topics);
        ConsumerConfig config = new()
        {
            BootstrapServers = MockBootstrapServers,
            EnableAutoCommit = false,
            GroupId = groupId
        };

        using MockedConfluentConsumer consumer1 = new(config, topics, consumerGroups, options);
        using MockedConfluentConsumer consumer2 = new(config, topics, consumerGroups, options);

        IInternalMockedConsumerGroup consumerGroup1 =
            consumer1.ConsumerGroupMetadata.ShouldBeOfType<MockedConsumerGroupMetadata>().ConsumerGroup;
        IInternalMockedConsumerGroup consumerGroup2 =
            consumer2.ConsumerGroupMetadata.ShouldBeOfType<MockedConsumerGroupMetadata>().ConsumerGroup;
        consumerGroup1.GroupId.ShouldNotBeNullOrEmpty();
        consumerGroup1.BootstrapServers.ShouldBe(MockBootstrapServers);
        consumerGroup2.ShouldNotBeSameAs(consumerGroup1);
        consumerGroups.Count.ShouldBe(2);
    }

    [Theory]
    [InlineData("client", "client.")]
    [InlineData(null, "mocked.")]
    public void Name_ShouldBePrefixedWithClientId(string? clientId, string expectedPrefix)
    {
        using MockedConfluentConsumer consumer1 = GetConsumer(
            new FakeInternalMockedConsumerGroup(),
            configure: config => config.ClientId = clientId);
        using MockedConfluentConsumer consumer2 = GetConsumer(
            new FakeInternalMockedConsumerGroup(),
            configure: config => config.ClientId = clientId);

        consumer1.Name.ShouldStartWith(expectedPrefix);
        consumer2.Name.ShouldStartWith(expectedPrefix);
        consumer2.Name.ShouldNotBe(consumer1.Name);
    }

    [Theory]
    [MemberData(nameof(NotSupportedMembers))]
    public void NotSupportedMember_ShouldThrow(string member)
    {
        MockedConfluentConsumer consumer = GetConsumer(new FakeInternalMockedConsumerGroup());

        Action act = () => NotSupportedMemberCalls[member].Invoke(consumer);

        act.ShouldThrow<NotSupportedException>();
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(10, 0)]
    [InlineData(15, 1)]
    [InlineData(20, 1)]
    [InlineData(31, -1)]
    public void OffsetsForTimes_ShouldReturnOffsetOfFirstRecordAtOrAfterTimestamp(int minutes, long expectedOffset)
    {
        InMemoryTopicCollection topics = new(new MockedKafkaOptions(), TimeProvider.System);
        IInMemoryTopic topic = topics.Get(Partition0.Topic, MockBootstrapServers);
        DateTime start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        topic.Push(0, new Message<byte[]?, byte[]?> { Timestamp = new Timestamp(start.AddMinutes(10)) }, Guid.Empty);
        topic.Push(0, new Message<byte[]?, byte[]?> { Timestamp = new Timestamp(start.AddMinutes(20)) }, Guid.Empty);
        topic.Push(0, new Message<byte[]?, byte[]?> { Timestamp = new Timestamp(start.AddMinutes(30)) }, Guid.Empty);
        using MockedConfluentConsumer consumer = GetConsumer(new FakeInternalMockedConsumerGroup(), topics: topics);

        List<TopicPartitionOffset> offsets = consumer.OffsetsForTimes(
            [
                new TopicPartitionTimestamp(Partition0, new Timestamp(start.AddMinutes(minutes))),
                new TopicPartitionTimestamp(Partition1, new Timestamp(start))
            ],
            TimeSpan.FromSeconds(1));

        offsets.ShouldBe([new TopicPartitionOffset(Partition0, expectedOffset), new TopicPartitionOffset(Partition1, Offset.End)]);
    }

    [Fact]
    public void OffsetsForTimes_ShouldReturnEnd_WhenFirstRecordAfterTimestampIsNotCommitted()
    {
        InMemoryTopicCollection topics = new(new MockedKafkaOptions(), TimeProvider.System);
        IInMemoryTopic topic = topics.Get(Partition0.Topic, MockBootstrapServers);
        Timestamp timestamp = new(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        topic.Push(0, new Message<byte[]?, byte[]?> { Timestamp = timestamp }, Guid.NewGuid());
        topic.Push(0, new Message<byte[]?, byte[]?> { Timestamp = timestamp }, Guid.Empty);
        using MockedConfluentConsumer consumer = GetConsumer(new FakeInternalMockedConsumerGroup(), topics: topics);

        List<TopicPartitionOffset> offsets = consumer.OffsetsForTimes([new TopicPartitionTimestamp(Partition0, timestamp)], TimeSpan.FromSeconds(1));

        offsets.ShouldBe([new TopicPartitionOffset(Partition0, Offset.End)]);
    }

    [Fact]
    public void Position_ShouldFollowLastReturnedRecordAndBeUnset_WhenPartitionIsSought()
    {
        InMemoryTopicCollection topics = new(new MockedKafkaOptions(), TimeProvider.System);
        PushMessages(topics, Partition0, 3);
        using MockedConfluentConsumer consumer = GetConsumer(new FakeInternalMockedConsumerGroup(), topics: topics);
        consumer.Assign(new TopicPartitionOffset(Partition0, 1));

        consumer.Position(Partition0).ShouldBe(Offset.Unset);

        consumer.Consume(TimeSpan.FromSeconds(5)).ShouldNotBeNull();
        consumer.Position(Partition0).ShouldBe(new Offset(2));

        consumer.Seek(new TopicPartitionOffset(Partition0, 0));
        consumer.Position(Partition0).ShouldBe(Offset.Unset);

        consumer.Consume(TimeSpan.FromSeconds(5)).ShouldNotBeNull();
        consumer.Position(Partition0).ShouldBe(new Offset(1));
    }

    [Fact]
    public void Position_ShouldBeUnset_WhenPartitionIsRevoked()
    {
        InMemoryTopicCollection topics = new(new MockedKafkaOptions(), TimeProvider.System);
        PushMessages(topics, Partition0, 1);
        using MockedConfluentConsumer consumer = GetConsumer(new FakeInternalMockedConsumerGroup { Assignment = [Partition0] }, topics: topics);
        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeTrue();
        consumer.Consume(TimeSpan.FromSeconds(5)).ShouldNotBeNull();
        consumer.Position(Partition0).ShouldBe(new Offset(1));

        consumer.OnPartitionsRevoked([Partition0]);

        consumer.Assignment.ShouldBeEmpty();
        consumer.Position(Partition0).ShouldBe(Offset.Unset);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Subscribe_ShouldThrow_WhenGroupIdIsNotSet(string? groupId)
    {
        MockedConfluentConsumer consumer = GetConsumer(new FakeInternalMockedConsumerGroup(), configure: config => config.GroupId = groupId);

        Action act = () => consumer.Subscribe("topic");

        act.ShouldThrow<ArgumentException>();
        consumer.Subscription.ShouldBeEmpty();
    }

    [Fact]
    public void Commit_ShouldThrow_WhenGroupIdIsNotSet()
    {
        MockedConfluentConsumer consumer = GetConsumer(new FakeInternalMockedConsumerGroup(), configure: config => config.GroupId = null);
        consumer.StoreOffset(new TopicPartitionOffset(Partition0, 1));

        Action act = () => consumer.Commit();

        act.ShouldThrow<ArgumentException>();
    }

    [Fact]
    public void Commit_ShouldThrow_WhenOffsetsAreSpecifiedAndGroupIdIsNotSet()
    {
        MockedConfluentConsumer consumer = GetConsumer(new FakeInternalMockedConsumerGroup(), configure: config => config.GroupId = null);

        Action act = () => consumer.Commit([new TopicPartitionOffset(Partition0, 1)]);

        act.ShouldThrow<ArgumentException>();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    public void Commit_ShouldSkipPartition_WhenStoredOffsetIsNotGreaterThanLastCommittedOne(long storedOffset)
    {
        FakeInternalMockedConsumerGroup consumerGroup = new();
        using MockedConfluentConsumer consumer = GetConsumer(consumerGroup);
        consumer.StoreOffset(new TopicPartitionOffset(Partition0, 5));
        consumer.Commit().ShouldBe([new TopicPartitionOffset(Partition0, 5)]);

        consumer.StoreOffset(new TopicPartitionOffset(Partition0, storedOffset));
        consumer.StoreOffset(new TopicPartitionOffset(Partition1, 1));

        consumer.Commit().ShouldBe([new TopicPartitionOffset(Partition1, 1)]);
        consumerGroup.Commits.ShouldBe([new TopicPartitionOffset(Partition0, 5), new TopicPartitionOffset(Partition1, 1)]);
    }

    [Fact]
    public void Commit_ShouldSkipPartition_WhenStoredOffsetIsLowerThanTheOneItStartedFrom()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { Assignment = [Partition0, Partition1] };
        consumerGroup.StoredCommittedOffsets[Partition0] = new TopicPartitionOffset(Partition0, 5);
        consumerGroup.StoredCommittedOffsets[Partition1] = new TopicPartitionOffset(Partition1, 5);
        using MockedConfluentConsumer consumer = GetConsumer(consumerGroup);

        // The committed offset of a partition assigned with an explicit offset isn't known by the client
        consumer.PartitionsAssignedHandler = (_, _) =>
        [
            new TopicPartitionOffset(Partition0, Offset.Unset),
            new TopicPartitionOffset(Partition1, 0)
        ];

        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeTrue();
        consumer.Seek(new TopicPartitionOffset(Partition0, 0));
        consumer.StoreOffset(new TopicPartitionOffset(Partition0, 1));
        consumer.StoreOffset(new TopicPartitionOffset(Partition1, 1));

        consumer.Commit().ShouldBe([new TopicPartitionOffset(Partition1, 1)]);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Invoked before the disposal")]
    public void Commit_ShouldSkipPartition_WhenStoredOffsetIsLowerThanTheOneCommittedDuringRebalance()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { Assignment = [Partition0] };
        consumerGroup.StoredCommittedOffsets[Partition0] = new TopicPartitionOffset(Partition0, 2);
        using MockedConfluentConsumer consumer = GetConsumer(consumerGroup);

        // The previous owner commits after the partition is assigned, before the rebalance completes
        bool isCommitted = false;
        consumerGroup.RebalancingCallback = () =>
        {
            if (consumer.Assignment.Count == 0 || isCommitted)
                return;

            isCommitted = true;
            consumerGroup.StoredCommittedOffsets[Partition0] = new TopicPartitionOffset(Partition0, 5);
        };

        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeTrue();
        consumer.StoreOffset(new TopicPartitionOffset(Partition0, 3));

        isCommitted.ShouldBeTrue();
        consumer.Commit().ShouldBeEmpty();
    }

    [Fact]
    public void Commit_ShouldSkipPartition_WhenStoredOffsetIsLowerThanTheOneManualAssignmentStartedFrom()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new();
        consumerGroup.StoredCommittedOffsets[Partition0] = new TopicPartitionOffset(Partition0, 5);
        using MockedConfluentConsumer consumer = GetConsumer(consumerGroup);
        consumer.Assign(new TopicPartitionOffset(Partition0, Offset.Stored));
        consumer.StoreOffset(new TopicPartitionOffset(Partition0, 1));

        consumer.Commit().ShouldBeEmpty();
    }

    [Fact]
    public void Commit_ShouldAdvanceFromLowerOffset_WhenItIsSpecified()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new();
        using MockedConfluentConsumer consumer = GetConsumer(consumerGroup);
        consumer.StoreOffset(new TopicPartitionOffset(Partition0, 5));
        consumer.Commit();

        consumer.StoreOffset(new TopicPartitionOffset(Partition0, 1));
        consumer.Commit([new TopicPartitionOffset(Partition0, 1)]);
        consumer.StoreOffset(new TopicPartitionOffset(Partition0, 2));

        consumer.Commit().ShouldBe([new TopicPartitionOffset(Partition0, 2)]);
        consumerGroup.Commits.Select(offset => offset.Offset.Value).ShouldBe([5, 1, 2]);
    }

    [Fact]
    public void Commit_ShouldCommitStoredOffsetAgain_WhenLowerOneWasSpecified()
    {
        using MockedConfluentConsumer consumer = GetConsumer(new FakeInternalMockedConsumerGroup());
        consumer.StoreOffset(new TopicPartitionOffset(Partition0, 2));
        consumer.Commit();

        consumer.Commit([new TopicPartitionOffset(Partition0, 1)]);

        consumer.Commit().ShouldBe([new TopicPartitionOffset(Partition0, 2)]);
    }

    [Fact]
    public void Commit_ShouldNotChangeKnownOffset_WhenItFails()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { NextCommitException = new KafkaException(ErrorCode.Local_Transport) };
        using MockedConfluentConsumer consumer = GetConsumer(consumerGroup);
        consumer.StoreOffset(new TopicPartitionOffset(Partition0, 5));

        Should.Throw<KafkaException>(consumer.Commit);

        consumer.Commit().ShouldBe([new TopicPartitionOffset(Partition0, 5)]);
    }

    [Fact]
    public void Commit_ShouldThrow_WhenAssignmentIsLost()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { Assignment = [Partition0] };
        using MockedConfluentConsumer consumer = GetConsumer(consumerGroup);
        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeTrue();
        consumer.StoreOffset(new TopicPartitionOffset(Partition0, 5));
        consumer.OnAssignmentLost();

        Should.Throw<KafkaException>(consumer.Commit).Error.Code.ShouldBe(ErrorCode.Local_AssignmentLost);
        Should.Throw<KafkaException>(() => consumer.Commit([new TopicPartitionOffset(Partition0, 5)]))
            .Error.Code.ShouldBe(ErrorCode.UnknownMemberId);

        consumerGroup.Commits.ShouldBeEmpty();
    }

    [Fact]
    public void Consume_ShouldReturnNextRecord_WhenTimeoutIsSpecifiedInMilliseconds()
    {
        InMemoryTopicCollection topics = new(new MockedKafkaOptions(), TimeProvider.System);
        PushMessages(topics, Partition0, 1);
        using MockedConfluentConsumer consumer = GetConsumer(new FakeInternalMockedConsumerGroup(), topics: topics);
        consumer.Assign(new TopicPartitionOffset(Partition0, 0));

        ConsumeResult<byte[]?, byte[]?>? result = consumer.Consume(5000);

        result.ShouldNotBeNull();
        result.TopicPartitionOffset.ShouldBe(new TopicPartitionOffset(Partition0, 0));
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Awaited before the disposal")]
    public async Task Consume_ShouldWaitForPartitionsAssignmentAndNextRecord_WhenCancellationTokenIsSpecified()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { IsRebalancing = true };
        IInMemoryPartition partition = Substitute.For<IInMemoryPartition>();
        int pulls = 0;
        partition.TryPull(Arg.Any<Offset>(), out Arg.Any<ConsumeResult<byte[]?, byte[]?>?>()).Returns(callInfo =>
        {
            if (Interlocked.Increment(ref pulls) < 3)
                return false;

            callInfo[1] = new ConsumeResult<byte[]?, byte[]?>
            {
                Topic = Partition0.Topic,
                Partition = Partition0.Partition,
                Offset = callInfo.ArgAt<Offset>(0),
                Message = new Message<byte[]?, byte[]?>()
            };

            return true;
        });
        using MockedConfluentConsumer consumer = GetConsumer(consumerGroup, topics: GetTopics(partition));
        consumer.Assign(new TopicPartitionOffset(Partition0, 0));
        consumer.OnRebalancing();
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));

        Task<ConsumeResult<byte[]?, byte[]?>> consumeTask = Task.Run(() => consumer.Consume(timeout.Token), CancellationToken.None);
        await consumerGroup.RebalancingChecked.Task.WaitAsync(TimeSpan.FromSeconds(5));

        pulls.ShouldBe(0);
        consumeTask.IsCompleted.ShouldBeFalse();

        consumerGroup.IsRebalancing = false;
        ConsumeResult<byte[]?, byte[]?> result = await consumeTask.WaitAsync(TimeSpan.FromSeconds(15));

        result.TopicPartitionOffset.ShouldBe(new TopicPartitionOffset(Partition0, 0));
        pulls.ShouldBe(3);
    }

    [Fact]
    public void Consume_ShouldReturnNull_WhenTimeoutElapsesWithoutRecords()
    {
        using MockedConfluentConsumer consumer = GetConsumer(new FakeInternalMockedConsumerGroup());
        consumer.Assign(new TopicPartitionOffset(Partition0, 0));

        ConsumeResult<byte[]?, byte[]?>? result = consumer.Consume(TimeSpan.FromMilliseconds(50));

        result.ShouldBeNull();
        consumer.PartitionsAssigned.ShouldBeTrue();
    }

    [Fact]
    public void Consume_ShouldReturnNullRightAway_WhenGroupIsRebalancing()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { Assignment = [Partition0], IsRebalancing = true };
        using MockedConfluentConsumer consumer = GetConsumer(consumerGroup);
        int assignedCallbacks = 0;
        consumer.PartitionsAssignedHandler = (_, partitions) =>
        {
            assignedCallbacks++;
            return partitions.Select(partition => new TopicPartitionOffset(partition, Offset.Unset));
        };
        Stopwatch stopwatch = Stopwatch.StartNew();

        ConsumeResult<byte[]?, byte[]?>? result = consumer.Consume(TimeSpan.FromSeconds(30));

        result.ShouldBeNull();
        stopwatch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(15));
        assignedCallbacks.ShouldBe(0);
        consumer.PartitionsAssigned.ShouldBeFalse();
    }

    [Fact]
    public void Consume_ShouldReturnNullAndAbortAssignment_WhenPartitionsAssignmentIsDelayed()
    {
        MockedKafkaOptions options = new()
        {
            PartitionsAssignmentDelay = TimeSpan.FromSeconds(30)
        };
        FakeInternalMockedConsumerGroup consumerGroup = new() { Assignment = [Partition0] };
        using MockedConfluentConsumer consumer = GetConsumer(consumerGroup, options: options);
        int assignedCallbacks = 0;
        consumer.PartitionsAssignedHandler = (_, partitions) =>
        {
            assignedCallbacks++;
            return partitions.Select(partition => new TopicPartitionOffset(partition, Offset.Unset));
        };
        Stopwatch stopwatch = Stopwatch.StartNew();

        ConsumeResult<byte[]?, byte[]?>? result = consumer.Consume(TimeSpan.FromSeconds(60));

        result.ShouldBeNull();
        stopwatch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(15));
        assignedCallbacks.ShouldBe(0);
        consumer.PartitionsAssigned.ShouldBeFalse();

        options.PartitionsAssignmentDelay = TimeSpan.Zero;

        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeTrue();
        assignedCallbacks.ShouldBe(1);
        consumer.Assignment.ShouldBe([Partition0]);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Invoked by Consume, before the disposal")]
    public void Consume_ShouldNotReturnPulledRecord_WhenPartitionIsRevokedMeanwhile()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { Assignment = [Partition0] };
        IInMemoryPartition partition = Substitute.For<IInMemoryPartition>();
        using MockedConfluentConsumer consumer = GetConsumer(consumerGroup, topics: GetTopics(partition));
        int pulls = 0;
        partition.TryPull(Arg.Any<Offset>(), out Arg.Any<ConsumeResult<byte[]?, byte[]?>?>()).Returns(callInfo =>
        {
            pulls++;
            callInfo[1] = new ConsumeResult<byte[]?, byte[]?>
            {
                Topic = Partition0.Topic,
                Partition = Partition0.Partition,
                Offset = callInfo.ArgAt<Offset>(0),
                Message = new Message<byte[]?, byte[]?>()
            };

            // A rebalance revoking the partition while the record is being pulled
            consumer.OnPartitionsRevoked([Partition0]);

            return true;
        });

        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeTrue();
        ConsumeResult<byte[]?, byte[]?>? result = consumer.Consume(TimeSpan.FromMilliseconds(200));

        result.ShouldBeNull();
        pulls.ShouldBe(1);
        consumer.Assignment.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Invoked by Consume, before the disposal")]
    public void Consume_ShouldNotReturnPulledRecord_WhenPartitionIsPausedMeanwhile(bool isSought)
    {
        IInMemoryPartition partition = Substitute.For<IInMemoryPartition>();
        using MockedConfluentConsumer consumer = GetConsumer(new FakeInternalMockedConsumerGroup(), topics: GetTopics(partition));
        bool isPausedOnce = false;
        partition.TryPull(Arg.Any<Offset>(), out Arg.Any<ConsumeResult<byte[]?, byte[]?>?>()).Returns(callInfo =>
        {
            callInfo[1] = new ConsumeResult<byte[]?, byte[]?> { TopicPartitionOffset = new TopicPartitionOffset(Partition0, 0) };

            if (isPausedOnce)
                return true;

            isPausedOnce = true;
            consumer.Pause([Partition0]);

            // To the same offset, which can't be told from the previous position
            if (isSought)
                consumer.Seek(new TopicPartitionOffset(Partition0, 0));

            return true;
        });
        consumer.Assign([new TopicPartitionOffset(Partition0, 0)]);

        ConsumeResult<byte[]?, byte[]?>? result = consumer.Consume(TimeSpan.FromMilliseconds(50));

        // The position isn't moved
        isPausedOnce.ShouldBeTrue();
        result.ShouldBeNull();
        consumer.Resume([Partition0]);
        consumer.Consume(TimeSpan.FromSeconds(10)).ShouldNotBeNull().Offset.ShouldBe(new Offset(0));
    }

    [Fact]
    public void Consume_ShouldReturnEndOfPartitionOnce_WhenPartitionEofIsEnabled()
    {
        InMemoryTopicCollection topics = new(new MockedKafkaOptions(), TimeProvider.System);
        PushMessages(topics, Partition0, 1);
        using MockedConfluentConsumer consumer = GetConsumer(
            new FakeInternalMockedConsumerGroup(),
            topics: topics,
            configure: config => config.EnablePartitionEof = true);
        consumer.Assign(new TopicPartitionOffset(Partition0, 0));

        ConsumeResult<byte[]?, byte[]?>? record1 = consumer.Consume(TimeSpan.FromSeconds(5));
        ConsumeResult<byte[]?, byte[]?>? endOfPartition1 = consumer.Consume(TimeSpan.FromSeconds(5));
        ConsumeResult<byte[]?, byte[]?>? noResult = consumer.Consume(TimeSpan.FromMilliseconds(50));
        PushMessages(topics, Partition0, 1);
        ConsumeResult<byte[]?, byte[]?>? record2 = consumer.Consume(TimeSpan.FromSeconds(5));
        ConsumeResult<byte[]?, byte[]?>? endOfPartition2 = consumer.Consume(TimeSpan.FromSeconds(5));

        record1.ShouldNotBeNull();
        record1.IsPartitionEOF.ShouldBeFalse();
        record1.TopicPartitionOffset.ShouldBe(new TopicPartitionOffset(Partition0, 0));
        endOfPartition1.ShouldNotBeNull();
        endOfPartition1.IsPartitionEOF.ShouldBeTrue();
        endOfPartition1.TopicPartitionOffset.ShouldBe(new TopicPartitionOffset(Partition0, 1));
        noResult.ShouldBeNull();
        record2.ShouldNotBeNull();
        record2.IsPartitionEOF.ShouldBeFalse();
        record2.TopicPartitionOffset.ShouldBe(new TopicPartitionOffset(Partition0, 1));
        endOfPartition2.ShouldNotBeNull();
        endOfPartition2.IsPartitionEOF.ShouldBeTrue();
        endOfPartition2.TopicPartitionOffset.ShouldBe(new TopicPartitionOffset(Partition0, 2));
    }

    [Theory]
    [InlineData("seek", true)]
    [InlineData("pause and resume", true)]
    [InlineData("resume", false)]
    public void Consume_ShouldReturnEndOfPartitionAgain_WhenPartitionIsSoughtOrResumed(string action, bool isReportedAgain)
    {
        InMemoryTopicCollection topics = new(new MockedKafkaOptions(), TimeProvider.System);
        PushMessages(topics, Partition0, 1);
        using MockedConfluentConsumer consumer = GetConsumer(
            new FakeInternalMockedConsumerGroup(),
            topics: topics,
            configure: config => config.EnablePartitionEof = true);
        consumer.Assign(new TopicPartitionOffset(Partition0, 1));
        ConsumeResult<byte[]?, byte[]?>? endOfPartition = consumer.Consume(TimeSpan.FromSeconds(5));

        switch (action)
        {
            case "seek":
                consumer.Seek(new TopicPartitionOffset(Partition0, 1));
                break;
            case "pause and resume":
                consumer.Pause([Partition0]);
                consumer.Resume([Partition0]);
                break;
            default:
                consumer.Resume([Partition0]);
                break;
        }

        ConsumeResult<byte[]?, byte[]?>? endOfPartitionAgain = consumer.Consume(TimeSpan.FromMilliseconds(200));
        ConsumeResult<byte[]?, byte[]?>? noResult = consumer.Consume(TimeSpan.FromMilliseconds(50));

        endOfPartition.ShouldNotBeNull().IsPartitionEOF.ShouldBeTrue();
        (endOfPartitionAgain?.IsPartitionEOF ?? false).ShouldBe(isReportedAgain);
        noResult.ShouldBeNull();
    }

    [Fact]
    public void Consume_ShouldReturnEndOfPartitionAtStartingOffset_WhenPartitionIsEmpty()
    {
        InMemoryTopicCollection topics = new(new MockedKafkaOptions(), TimeProvider.System);
        using MockedConfluentConsumer consumer = GetConsumer(
            new FakeInternalMockedConsumerGroup(),
            topics: topics,
            configure: config => config.EnablePartitionEof = true);
        consumer.Assign(new TopicPartitionOffset(Partition0, 0));

        ConsumeResult<byte[]?, byte[]?>? endOfPartition = consumer.Consume(TimeSpan.FromSeconds(5));

        endOfPartition.ShouldNotBeNull().IsPartitionEOF.ShouldBeTrue();
        endOfPartition.TopicPartitionOffset.ShouldBe(new TopicPartitionOffset(Partition0, 0));
    }

    [Fact]
    public void Consume_ShouldReturnEndOfPartitionAfterAbortedMessages()
    {
        InMemoryTopicCollection topics = new(new MockedKafkaOptions(), TimeProvider.System);
        PushMessages(topics, Partition0, 1);
        IInMemoryTopic topic = topics.Get(Partition0.Topic, MockBootstrapServers);
        Guid transactionalUniqueId = Guid.NewGuid();
        topic.Push(Partition0.Partition, new Message<byte[]?, byte[]?>(), transactionalUniqueId);
        topic.AbortTransaction(transactionalUniqueId);
        using MockedConfluentConsumer consumer = GetConsumer(
            new FakeInternalMockedConsumerGroup(),
            topics: topics,
            configure: config => config.EnablePartitionEof = true);
        consumer.Assign(new TopicPartitionOffset(Partition0, 0));

        ConsumeResult<byte[]?, byte[]?>? record = consumer.Consume(TimeSpan.FromSeconds(5));
        ConsumeResult<byte[]?, byte[]?>? endOfPartition = consumer.Consume(TimeSpan.FromSeconds(5));

        record.ShouldNotBeNull().TopicPartitionOffset.ShouldBe(new TopicPartitionOffset(Partition0, 0));
        endOfPartition.ShouldNotBeNull().IsPartitionEOF.ShouldBeTrue();
        endOfPartition.TopicPartitionOffset.ShouldBe(new TopicPartitionOffset(Partition0, 2));
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToModifiedClosure", Justification = "The setup applies from that point on")]
    public void Consume_ShouldNotReturnEndOfPartitionPastNextMessage_WhenMessageIsProducedWhileConsuming()
    {
        InMemoryTopicCollection topics = new(new MockedKafkaOptions(), TimeProvider.System);
        PushMessages(topics, Partition0, 1);
        IInMemoryTopic topic = topics.Get(Partition0.Topic, MockBootstrapServers);
        bool isConsuming = false;
        int accessCount = 0;
        IInMemoryTopic interceptedTopic = Substitute.For<IInMemoryTopic>();
        interceptedTopic.Partitions.Returns(_ =>
        {
            // Between reading the end offset and pulling the message
            if (isConsuming && ++accessCount == 2)
                PushMessages(topics, Partition0, 1);

            return topic.Partitions;
        });
        IInMemoryTopicCollection interceptedTopics = Substitute.For<IInMemoryTopicCollection>();
        interceptedTopics.Get(Arg.Any<string>(), Arg.Any<ClientConfig>()).Returns(interceptedTopic);
        using MockedConfluentConsumer consumer = GetConsumer(
            new FakeInternalMockedConsumerGroup(),
            topics: interceptedTopics,
            configure: config => config.EnablePartitionEof = true);
        consumer.Assign(new TopicPartitionOffset(Partition0, 1));
        isConsuming = true;

        ConsumeResult<byte[]?, byte[]?>? result = consumer.Consume(TimeSpan.FromSeconds(5));

        accessCount.ShouldBeGreaterThanOrEqualTo(2);
        result.ShouldNotBeNull().TopicPartitionOffset.ShouldBe(new TopicPartitionOffset(Partition0, 1));
    }

    [Fact]
    public void Consume_ShouldSkipPausedPartitions()
    {
        InMemoryTopicCollection topics = new(new MockedKafkaOptions(), TimeProvider.System);
        PushMessages(topics, Partition0, 1);
        PushMessages(topics, Partition1, 1);
        using MockedConfluentConsumer consumer = GetConsumer(new FakeInternalMockedConsumerGroup(), topics: topics);
        consumer.Assign([new TopicPartitionOffset(Partition0, 0), new TopicPartitionOffset(Partition1, 0)]);

        consumer.Pause([Partition0]);
        ConsumeResult<byte[]?, byte[]?>? unpausedRecord = consumer.Consume(TimeSpan.FromSeconds(5));
        ConsumeResult<byte[]?, byte[]?>? noResult = consumer.Consume(TimeSpan.FromMilliseconds(50));
        consumer.Resume([Partition0]);
        ConsumeResult<byte[]?, byte[]?>? resumedRecord = consumer.Consume(TimeSpan.FromSeconds(5));

        unpausedRecord.ShouldNotBeNull();
        unpausedRecord.TopicPartitionOffset.ShouldBe(new TopicPartitionOffset(Partition1, 0));
        noResult.ShouldBeNull();
        resumedRecord.ShouldNotBeNull();
        resumedRecord.TopicPartitionOffset.ShouldBe(new TopicPartitionOffset(Partition0, 0));
    }

    [Theory]
    [MemberData(nameof(StartingOffsets))]
    public void Assign_ShouldStartFromResolvedOffset(long offset, long? committedOffset, long expectedOffset)
    {
        FakeInternalMockedConsumerGroup consumerGroup = new();

        if (committedOffset != null)
            consumerGroup.StoredCommittedOffsets[Partition0] = new TopicPartitionOffset(Partition0, committedOffset.Value);

        InMemoryTopicCollection topics = new(new MockedKafkaOptions(), TimeProvider.System);
        PushMessages(topics, Partition0, 3);
        using MockedConfluentConsumer consumer = GetConsumer(consumerGroup, topics: topics);

        consumer.Assign(new TopicPartitionOffset(Partition0, offset));
        ConsumeResult<byte[]?, byte[]?>? result = consumer.Consume(TimeSpan.FromSeconds(5));

        result.ShouldNotBeNull();
        result.TopicPartitionOffset.ShouldBe(new TopicPartitionOffset(Partition0, expectedOffset));
    }

    [Fact]
    public void Assign_ShouldStartFromFirstRecord_WhenOffsetIsEndAndPartitionIsEmpty()
    {
        InMemoryTopicCollection topics = new(new MockedKafkaOptions(), TimeProvider.System);
        using MockedConfluentConsumer consumer = GetConsumer(new FakeInternalMockedConsumerGroup(), topics: topics);

        consumer.Assign(new TopicPartitionOffset(Partition0, Offset.End));
        ConsumeResult<byte[]?, byte[]?>? noResult = consumer.Consume(TimeSpan.FromMilliseconds(50));
        PushMessages(topics, Partition0, 1);
        ConsumeResult<byte[]?, byte[]?>? result = consumer.Consume(TimeSpan.FromSeconds(5));

        noResult.ShouldBeNull();
        result.ShouldNotBeNull();
        result.TopicPartitionOffset.ShouldBe(new TopicPartitionOffset(Partition0, 0));
    }

    [Fact]
    public void Assign_ShouldConsumeNewRecordsOnly_WhenOffsetIsEnd()
    {
        InMemoryTopicCollection topics = new(new MockedKafkaOptions(), TimeProvider.System);
        PushMessages(topics, Partition0, 3);
        using MockedConfluentConsumer consumer = GetConsumer(new FakeInternalMockedConsumerGroup(), topics: topics);

        consumer.Assign(new TopicPartitionOffset(Partition0, Offset.End));
        ConsumeResult<byte[]?, byte[]?>? noResult = consumer.Consume(TimeSpan.FromMilliseconds(50));
        PushMessages(topics, Partition0, 1);
        ConsumeResult<byte[]?, byte[]?>? result = consumer.Consume(TimeSpan.FromSeconds(5));

        noResult.ShouldBeNull();
        result.ShouldNotBeNull();
        result.TopicPartitionOffset.ShouldBe(new TopicPartitionOffset(Partition0, 3));
    }

    [Fact]
    public void Assign_ShouldStartFromPendingTransaction_WhenOffsetIsEnd()
    {
        InMemoryTopicCollection topics = new(new MockedKafkaOptions(), TimeProvider.System);
        Guid transactionalUniqueId = PushPendingTransaction(topics, Partition0);
        using MockedConfluentConsumer consumer = GetConsumer(new FakeInternalMockedConsumerGroup(), topics: topics);

        consumer.Assign(new TopicPartitionOffset(Partition0, Offset.End));
        ConsumeResult<byte[]?, byte[]?>? noResult = consumer.Consume(TimeSpan.FromMilliseconds(50));
        topics.Get(Partition0.Topic, MockBootstrapServers).CommitTransaction(transactionalUniqueId);
        ConsumeResult<byte[]?, byte[]?>? result1 = consumer.Consume(TimeSpan.FromSeconds(5));
        ConsumeResult<byte[]?, byte[]?>? result2 = consumer.Consume(TimeSpan.FromSeconds(5));

        noResult.ShouldBeNull();
        result1.ShouldNotBeNull();
        result1.TopicPartitionOffset.ShouldBe(new TopicPartitionOffset(Partition0, 1));
        result2.ShouldNotBeNull();
        result2.TopicPartitionOffset.ShouldBe(new TopicPartitionOffset(Partition0, 2));
    }

    [Fact]
    public void Seek_ShouldRestartFromFirstRecord_WhenOffsetIsBeginning()
    {
        InMemoryTopicCollection topics = new(new MockedKafkaOptions(), TimeProvider.System);
        PushMessages(topics, Partition0, 2);
        using MockedConfluentConsumer consumer = GetConsumer(new FakeInternalMockedConsumerGroup(), topics: topics);
        consumer.Assign(new TopicPartitionOffset(Partition0, 0));
        consumer.Consume(TimeSpan.FromSeconds(5)).ShouldNotBeNull();
        consumer.Consume(TimeSpan.FromSeconds(5)).ShouldNotBeNull();

        consumer.Seek(new TopicPartitionOffset(Partition0, Offset.Beginning));
        ConsumeResult<byte[]?, byte[]?>? result = consumer.Consume(TimeSpan.FromSeconds(5));

        result.ShouldNotBeNull();
        result.TopicPartitionOffset.ShouldBe(new TopicPartitionOffset(Partition0, 0));
    }

    [Fact]
    public void Seek_ShouldConsumeNewRecordsOnly_WhenOffsetIsEnd()
    {
        InMemoryTopicCollection topics = new(new MockedKafkaOptions(), TimeProvider.System);
        PushMessages(topics, Partition0, 2);
        using MockedConfluentConsumer consumer = GetConsumer(new FakeInternalMockedConsumerGroup(), topics: topics);
        consumer.Assign(new TopicPartitionOffset(Partition0, 0));
        consumer.Consume(TimeSpan.FromSeconds(5)).ShouldNotBeNull();

        consumer.Seek(new TopicPartitionOffset(Partition0, Offset.End));
        ConsumeResult<byte[]?, byte[]?>? noResult = consumer.Consume(TimeSpan.FromMilliseconds(50));
        PushMessages(topics, Partition0, 1);
        ConsumeResult<byte[]?, byte[]?>? result = consumer.Consume(TimeSpan.FromSeconds(5));

        noResult.ShouldBeNull();
        result.ShouldNotBeNull();
        result.TopicPartitionOffset.ShouldBe(new TopicPartitionOffset(Partition0, 2));
    }

    [Theory]
    [InlineData(-2000, 3)]
    [InlineData(-2002, 1)]
    [InlineData(-2004, 0)]
    public void Seek_ShouldMoveToOffsetRelativeToEnd(long offset, long expectedOffset)
    {
        InMemoryTopicCollection topics = new(new MockedKafkaOptions(), TimeProvider.System);
        PushMessages(topics, Partition0, 3);
        using MockedConfluentConsumer consumer = GetConsumer(new FakeInternalMockedConsumerGroup(), topics: topics);
        consumer.Assign(new TopicPartitionOffset(Partition0, 0));
        consumer.Consume(TimeSpan.FromSeconds(5)).ShouldNotBeNull();

        consumer.Seek(new TopicPartitionOffset(Partition0, offset));
        PushMessages(topics, Partition0, 1);
        ConsumeResult<byte[]?, byte[]?>? result = consumer.Consume(TimeSpan.FromSeconds(5));

        result.ShouldNotBeNull();
        result.TopicPartitionOffset.ShouldBe(new TopicPartitionOffset(Partition0, expectedOffset));
    }

    [Fact]
    public void Seek_ShouldMoveToPendingTransaction_WhenOffsetIsEnd()
    {
        InMemoryTopicCollection topics = new(new MockedKafkaOptions(), TimeProvider.System);
        Guid transactionalUniqueId = PushPendingTransaction(topics, Partition0);
        using MockedConfluentConsumer consumer = GetConsumer(new FakeInternalMockedConsumerGroup(), topics: topics);
        consumer.Assign(new TopicPartitionOffset(Partition0, 0));
        consumer.Consume(TimeSpan.FromSeconds(5)).ShouldNotBeNull();

        consumer.Seek(new TopicPartitionOffset(Partition0, Offset.End));
        ConsumeResult<byte[]?, byte[]?>? noResult = consumer.Consume(TimeSpan.FromMilliseconds(50));
        topics.Get(Partition0.Topic, MockBootstrapServers).CommitTransaction(transactionalUniqueId);
        ConsumeResult<byte[]?, byte[]?>? result1 = consumer.Consume(TimeSpan.FromSeconds(5));
        ConsumeResult<byte[]?, byte[]?>? result2 = consumer.Consume(TimeSpan.FromSeconds(5));

        noResult.ShouldBeNull();
        result1.ShouldNotBeNull();
        result1.TopicPartitionOffset.ShouldBe(new TopicPartitionOffset(Partition0, 1));
        result2.ShouldNotBeNull();
        result2.TopicPartitionOffset.ShouldBe(new TopicPartitionOffset(Partition0, 2));
    }

    [Fact]
    public void StoreOffset_ShouldStoreNextOffset_WhenConsumeResultIsSpecified()
    {
        InMemoryTopicCollection topics = new(new MockedKafkaOptions(), TimeProvider.System);
        PushMessages(topics, Partition0, 1);
        using MockedConfluentConsumer consumer = GetConsumer(new FakeInternalMockedConsumerGroup(), topics: topics);
        consumer.Assign(new TopicPartitionOffset(Partition0, 0));
        ConsumeResult<byte[]?, byte[]?>? result = consumer.Consume(TimeSpan.FromSeconds(5));
        result.ShouldNotBeNull();

        consumer.StoreOffset(result);

        consumer.GetStoredOffset(Partition0).ShouldBe(new TopicPartitionOffset(Partition0, 1));
        consumer.Commit().ShouldBe([new TopicPartitionOffset(Partition0, 1)]);
    }

    [Fact]
    public void Assign_ShouldStartFromCommittedOffset_WhenPartitionsAreSpecifiedWithoutOffset()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new();
        consumerGroup.StoredCommittedOffsets[Partition0] = new TopicPartitionOffset(Partition0, 2);
        InMemoryTopicCollection topics = new(new MockedKafkaOptions(), TimeProvider.System);
        PushMessages(topics, Partition0, 3);
        PushMessages(topics, Partition1, 3);
        using MockedConfluentConsumer consumer = GetConsumer(consumerGroup, topics: topics);

        consumer.Assign(Partition0);
        ConsumeResult<byte[]?, byte[]?>? committedPartitionRecord = consumer.Consume(TimeSpan.FromSeconds(5));
        consumer.Assign([Partition1]);
        ConsumeResult<byte[]?, byte[]?>? uncommittedPartitionRecord = consumer.Consume(TimeSpan.FromSeconds(5));

        committedPartitionRecord.ShouldNotBeNull();
        committedPartitionRecord.TopicPartitionOffset.ShouldBe(new TopicPartitionOffset(Partition0, 2));
        uncommittedPartitionRecord.ShouldNotBeNull();
        uncommittedPartitionRecord.TopicPartitionOffset.ShouldBe(new TopicPartitionOffset(Partition1, 0));
        consumer.Assignment.ShouldBe([Partition1]);
        consumerGroup.Assignment.ShouldBe([Partition1]);
    }

    [Fact]
    public void Unassign_ShouldClearAssignment()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new();
        InMemoryTopicCollection topics = new(new MockedKafkaOptions(), TimeProvider.System);
        using MockedConfluentConsumer consumer = GetConsumer(consumerGroup, topics: topics);
        consumer.Assign(new TopicPartitionOffset(Partition0, 0));
        consumer.PartitionsAssigned.ShouldBeTrue();

        consumer.Unassign();
        PushMessages(topics, Partition0, 1);

        consumer.Assignment.ShouldBeEmpty();
        consumer.PartitionsAssigned.ShouldBeFalse();
        consumerGroup.Assignment.ShouldBeEmpty();
        consumer.Consume(TimeSpan.FromMilliseconds(50)).ShouldBeNull();
    }

    [Fact]
    public void GetStoredOffset_ShouldReturnUnset_WhenNoOffsetIsStored()
    {
        using MockedConfluentConsumer consumer = GetConsumer(new FakeInternalMockedConsumerGroup());

        consumer.GetStoredOffset(Partition0).ShouldBe(new TopicPartitionOffset(Partition0, Offset.Unset));
    }

    [Fact]
    public void EnsurePartitionsAssigned_ShouldInvokeAssignedHandlerForAddedPartitionsOnly_WhenGroupAssignmentChangesBeforeNextPass()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { Assignment = [Partition0] };
        MockedConfluentConsumer consumer = GetConsumer(consumerGroup);
        List<IReadOnlyCollection<TopicPartition>> assignedCallbacks = [];

        consumer.PartitionsAssignedHandler = (_, partitions) =>
        {
            assignedCallbacks.Add([.. partitions]);

            if (assignedCallbacks.Count == 1)
                consumer.OnRebalancing();

            return partitions.Select(partition => new TopicPartitionOffset(partition, Offset.Unset));
        };

        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeFalse();
        consumerGroup.Assignment = [Partition0, Partition1];

        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeTrue();

        assignedCallbacks.Count.ShouldBe(2);
        assignedCallbacks[1].ShouldBe([Partition1]);
        consumer.Assignment.ShouldBe([Partition0, Partition1], true);
        consumerGroup.AssignmentCompleteCount.ShouldBe(1);
    }

    [Fact]
    public void EnsurePartitionsAssigned_ShouldApplyIncrementalAssignmentRightAway_WhenReentrantRebalanceDoesNotRevokePartitions()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { Assignment = [Partition0] };
        MockedConfluentConsumer consumer = GetConsumer(consumerGroup);
        List<IReadOnlyCollection<TopicPartition>> assignedCallbacks = [];

        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeTrue();
        consumer.OnRebalancing();
        consumerGroup.Assignment = [Partition0, Partition1];
        consumer.PartitionsAssignedHandler = (_, partitions) =>
        {
            assignedCallbacks.Add([.. partitions]);

            if (assignedCallbacks.Count == 1)
                consumer.OnRebalancing();

            return partitions.Select(partition => new TopicPartitionOffset(partition, Offset.Unset));
        };

        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeFalse();

        consumer.PartitionsAssigned.ShouldBeFalse();
        consumer.Assignment.ShouldBe([Partition0, Partition1], true);

        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeTrue();

        assignedCallbacks.Count.ShouldBe(2);
        assignedCallbacks[0].ShouldBe([Partition1]);
        assignedCallbacks[1].ShouldBeEmpty();
        consumer.Assignment.ShouldBe([Partition0, Partition1], true);
        consumerGroup.AssignmentCompleteCount.ShouldBe(2);
    }

    [Fact]
    public void Assign_ShouldNotCompleteAssignment_WhenRebalanceOverlaps()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new();
        MockedConfluentConsumer consumer = GetConsumer(consumerGroup);
        consumerGroup.AssignCallback = consumer.OnRebalancing;

        consumer.Assign(new TopicPartitionOffset(Partition0, 0));

        consumer.PartitionsAssigned.ShouldBeFalse();
        consumer.Assignment.ShouldBe([Partition0]);
        consumerGroup.AssignmentCompleteCount.ShouldBe(0);

        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeTrue();

        consumer.PartitionsAssigned.ShouldBeTrue();
        consumer.Assignment.ShouldBe([Partition0]);
        consumerGroup.AssignmentCompleteCount.ShouldBe(1);
    }

    [Fact]
    public void EnsurePartitionsAssigned_ShouldProcessQueuedRevocation_WhenAssignedHandlerFails()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { Assignment = [Partition0] };
        MockedConfluentConsumer consumer = GetConsumer(consumerGroup);
        List<TopicPartition> revokedPartitions = [];

        consumer.PartitionsRevokedHandler = (_, partitions) =>
        {
            revokedPartitions.AddRange(partitions.Select(partition => partition.TopicPartition));
            return partitions;
        };

        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeTrue();
        consumer.OnRebalancing();
        consumerGroup.Assignment = [Partition0, Partition1];
        consumer.PartitionsAssignedHandler = (_, _) =>
        {
            // Queued until this callback returns
            consumer.OnPartitionsRevoked([Partition0]);
            throw new InvalidOperationException("test");
        };

        Action act = () => consumer.EnsurePartitionsAssigned(CancellationToken.None);

        act.ShouldThrow<InvalidOperationException>();
        revokedPartitions.ShouldBe([Partition0]);
        consumer.Assignment.ShouldBeEmpty();
        consumer.PartitionsAssigned.ShouldBeFalse();
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToModifiedClosure", Justification = "Not an issue")]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Not an issue")]
    public async Task EnsurePartitionsAssigned_ShouldDiscardStaleAssignment_WhenRebalanceOverlapsAssignmentCallback()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { Assignment = [Partition0] };
        MockedConfluentConsumer consumer = GetConsumer(consumerGroup);
        TaskCompletionSource assignmentCallbackCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ManualResetEventSlim resumeAssignmentCompletion = new();
        List<IReadOnlyCollection<TopicPartition>> assignedCallbacks = [];
        int revokedCallbacks = 0;
        int connected = 0;

        consumer.PartitionsAssignedHandler = (_, partitions) =>
        {
            assignedCallbacks.Add([.. partitions]);
            connected = 1;

            if (assignedCallbacks.Count == 1)
                return GetPausedPartitionOffsets(partitions, assignmentCallbackCompleted, resumeAssignmentCompletion);

            return partitions.Select(partition => new TopicPartitionOffset(partition, Offset.Unset));
        };
        consumer.PartitionsRevokedHandler = (_, partitions) =>
        {
            Interlocked.Increment(ref revokedCallbacks);
            connected = 0;
            return partitions;
        };

        Task<bool> assignmentPass = Task.Run(() => consumer.EnsurePartitionsAssigned(CancellationToken.None));
        await assignmentCallbackCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        try
        {
            connected.ShouldBe(1);
            consumer.OnRebalancing();
            consumerGroup.Assignment = [Partition1];
            consumer.OnPartitionsRevoked([Partition0]);
        }
        finally
        {
            resumeAssignmentCompletion.Set();
        }

        (await assignmentPass.WaitAsync(TimeSpan.FromSeconds(5))).ShouldBeFalse();

        consumer.PartitionsAssigned.ShouldBeFalse();
        consumer.Assignment.ShouldBeEmpty();
        connected.ShouldBe(0);
        revokedCallbacks.ShouldBe(1);
        consumerGroup.AssignmentCompleteCount.ShouldBe(0);

        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeTrue();

        assignedCallbacks.Count.ShouldBe(2);
        assignedCallbacks[1].ShouldBe([Partition1]);
        consumer.PartitionsAssigned.ShouldBeTrue();
        consumer.Assignment.ShouldBe(consumerGroup.Assignment);
        connected.ShouldBe(1);
        consumerGroup.AssignmentCompleteCount.ShouldBe(1);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToModifiedClosure", Justification = "Not an issue")]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Not an issue")]
    public void EnsurePartitionsAssigned_ShouldDiscardStaleAssignment_WhenRebalanceIsTriggeredReentrantlyFromAssignmentCallback()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { Assignment = [Partition0] };
        MockedConfluentConsumer consumer = GetConsumer(consumerGroup);
        List<IReadOnlyCollection<TopicPartition>> assignedCallbacks = [];
        int revokedCallbacks = 0;
        int connected = 0;

        consumer.PartitionsAssignedHandler = (_, partitions) =>
        {
            assignedCallbacks.Add([.. partitions]);

            if (assignedCallbacks.Count == 1)
            {
                consumer.OnRebalancing();
                consumerGroup.Assignment = [Partition1];
                consumer.OnPartitionsRevoked([Partition0]);
            }

            connected = 1;
            return partitions.Select(partition => new TopicPartitionOffset(partition, Offset.Unset));
        };
        consumer.PartitionsRevokedHandler = (_, partitions) =>
        {
            Interlocked.Increment(ref revokedCallbacks);
            connected = 0;
            return partitions;
        };

        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeFalse();

        consumer.PartitionsAssigned.ShouldBeFalse();
        consumer.Assignment.ShouldBeEmpty();
        connected.ShouldBe(0);
        revokedCallbacks.ShouldBe(1);
        consumerGroup.AssignmentCompleteCount.ShouldBe(0);

        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeTrue();

        assignedCallbacks.Count.ShouldBe(2);
        assignedCallbacks[1].ShouldBe([Partition1]);
        consumer.PartitionsAssigned.ShouldBeTrue();
        consumer.Assignment.ShouldBe(consumerGroup.Assignment);
        connected.ShouldBe(1);
        consumerGroup.AssignmentCompleteCount.ShouldBe(1);
    }

    // The KafkaConsumer relies on the partitions accepted by the handler being assigned as soon as the poll returns, since the handler
    // isn't invoked for them again
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EnsurePartitionsAssigned_ShouldApplyAssignmentRightAway_WhenRebalanceDoesNotRevokePartitions(bool isRebalanceStarted)
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { Assignment = [Partition0] };
        MockedConfluentConsumer consumer = GetConsumer(consumerGroup);
        List<IReadOnlyCollection<TopicPartition>> assignedCallbacks = [];

        consumer.PartitionsAssignedHandler = (_, partitions) =>
        {
            assignedCallbacks.Add([.. partitions]);

            if (assignedCallbacks.Count == 1)
            {
                if (isRebalanceStarted)
                    consumer.OnRebalancing();
                else
                    consumerGroup.IsRebalanceScheduled = true;
            }

            return partitions.Select(partition => new TopicPartitionOffset(partition, 5));
        };

        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeFalse();

        consumer.PartitionsAssigned.ShouldBeFalse();
        consumer.Assignment.ShouldBe([Partition0]);
        consumer.GetStoredOffset(Partition0).Offset.ShouldBe(new Offset(5));
        consumerGroup.AssignmentCompleteCount.ShouldBe(0);

        consumer.Seek(new TopicPartitionOffset(Partition0, 3));
        consumerGroup.IsRebalanceScheduled = false;

        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeTrue();

        consumer.PartitionsAssigned.ShouldBeTrue();
        consumer.Assignment.ShouldBe([Partition0]);
        consumer.GetStoredOffset(Partition0).Offset.ShouldBe(new Offset(3));
        assignedCallbacks.Count.ShouldBe(2);
        assignedCallbacks[0].ShouldBe([Partition0]);
        assignedCallbacks[1].ShouldBeEmpty();
        consumerGroup.AssignmentCompleteCount.ShouldBe(1);
    }

    // The previous owner of the partitions might not have committed yet
    [Fact]
    public void EnsurePartitionsAssigned_ShouldNotInvokeAssignedHandler_WhenRebalanceStartsBeforeAssignmentIsRead()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { Assignment = [Partition0] };
        MockedConfluentConsumer consumer = GetConsumer(consumerGroup);
        CallbacksRecorder callbacks = new(consumer);

        consumerGroup.GetAssignmentCallback = () =>
        {
            consumerGroup.GetAssignmentCallback = null;
            consumer.OnRebalancing();
            consumerGroup.Assignment = [Partition1];
        };

        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeFalse();

        callbacks.Log.ShouldBeEmpty();
        consumer.Assignment.ShouldBeEmpty();

        consumerGroup.StoredCommittedOffsets[Partition1] = new TopicPartitionOffset(Partition1, 7);

        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeTrue();

        callbacks.Log.ShouldBe(["assigned 1"]);
        consumer.Assignment.ShouldBe([Partition1]);
        consumer.GetStoredOffset(Partition1).Offset.ShouldBe(new Offset(7));
    }

    [Fact]
    public void EnsurePartitionsAssigned_ShouldNotInvokeRevokedHandler_WhenPartitionsAreRevokedBeforeInvokingAssignedHandler()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { Assignment = [Partition0] };
        MockedConfluentConsumer consumer = GetConsumer(consumerGroup);
        CallbacksRecorder callbacks = new(consumer);

        consumerGroup.GetAssignmentCallback = () =>
        {
            consumerGroup.GetAssignmentCallback = null;
            consumer.OnRebalancing();
            consumer.OnPartitionsRevoked([Partition0]);
        };

        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeFalse();
        callbacks.Log.ShouldBeEmpty();

        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeTrue();
        callbacks.Log.ShouldBe(["assigned 0"]);

        consumer.OnRebalancing();
        consumer.OnPartitionsRevoked([Partition0]);
        callbacks.Log.ShouldBe(["assigned 0", "revoked 0"]);
    }

    [Fact]
    public void EnsurePartitionsAssigned_ShouldKeepManualAssignment_WhenAssignedWhileHandlerIsRunning()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { Assignment = [Partition0] };
        MockedConfluentConsumer consumer = GetConsumer(consumerGroup);

        consumer.PartitionsAssignedHandler = (_, partitions) =>
        {
            consumer.Assign(new TopicPartitionOffset(Partition0, 7));

            return partitions.Select(partition => new TopicPartitionOffset(partition, Offset.Unset));
        };

        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeFalse();
        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeTrue();

        consumer.Assignment.ShouldBe([Partition0]);
        consumer.GetStoredOffset(Partition0).Offset.ShouldBe(new Offset(7));
    }

    [Fact]
    public void EnsurePartitionsAssigned_ShouldDiscardHandlerResult_WhenUnassignedWhileHandlerIsRunning()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { Assignment = [Partition0] };
        MockedConfluentConsumer consumer = GetConsumer(consumerGroup);

        consumer.PartitionsAssignedHandler = (_, partitions) =>
        {
            consumer.Unassign();

            // Assigned again by a following rebalance
            consumerGroup.Assignment = [Partition0];

            return partitions.Select(partition => new TopicPartitionOffset(partition, Offset.Unset));
        };

        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeFalse();

        consumer.Assignment.ShouldBeEmpty();
        consumer.PartitionsAssigned.ShouldBeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EnsurePartitionsAssigned_ShouldRevokeAndAssignAgain_WhenRejoiningGroupWhileHandlerIsRunning(bool close)
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { Assignment = [Partition0] };
        MockedConfluentConsumer consumer = GetConsumer(consumerGroup);
        CallbacksRecorder callbacks = new(consumer)
        {
            OnFirstAssigned = () =>
            {
                if (close)
                    consumer.Close();
                else
                    consumer.Unsubscribe();

                consumer.Subscribe("topic");
                consumer.OnRebalancing();
            }
        };

        consumer.Subscribe("topic");
        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeFalse();

        callbacks.Log.ShouldBe(["assigned 0", "revoked 0"]);
        consumer.Assignment.ShouldBeEmpty();

        // Committed by the previous owner after the handler returned
        consumerGroup.StoredCommittedOffsets[Partition0] = new TopicPartitionOffset(Partition0, 7);
        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeTrue();

        callbacks.Log.ShouldBe(["assigned 0", "revoked 0", "assigned 0"]);
        consumer.Assignment.ShouldBe([Partition0]);
        consumer.GetStoredOffset(Partition0).Offset.ShouldBe(new Offset(7));
    }

    [Fact]
    public void EnsurePartitionsAssigned_ShouldNotInvokeAssignedHandler_WhenLeavingGroupBeforeAssignmentIsRead()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { Assignment = [Partition0] };
        MockedConfluentConsumer consumer = GetConsumer(consumerGroup);
        CallbacksRecorder callbacks = new(consumer);

        consumerGroup.GetAssignmentCallback = () =>
        {
            consumerGroup.GetAssignmentCallback = null;
            consumer.Unsubscribe();
        };

        consumer.Subscribe("topic");
        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeFalse();

        callbacks.Log.ShouldBeEmpty();
        consumer.Assignment.ShouldBeEmpty();
    }

    [Fact]
    public void Unsubscribe_ShouldRevokeAcceptedPartitions_WhenNotAssignedBecauseOfOverlappingRebalance()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { Assignment = [Partition0, Partition1] };
        MockedConfluentConsumer consumer = GetConsumer(consumerGroup);
        CallbacksRecorder callbacks = new(consumer)
        {
            OnFirstAssigned = () =>
            {
                consumer.OnRebalancing();
                consumerGroup.Assignment = [Partition0];
                consumer.OnPartitionsRevoked([Partition1]);
            }
        };

        consumer.Subscribe("topic");
        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeFalse();
        consumer.Unsubscribe();

        callbacks.Log.ShouldBe(["assigned 0,1", "revoked 1", "revoked 0"]);
    }

    [Fact]
    public void Dispose_ShouldNotPreventQueuedRevocation_WhenUnsubscribedWhileAssignedHandlerIsRunning()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { Assignment = [Partition0] };
        MockedConfluentConsumer consumer = GetConsumer(consumerGroup, true);

        CallbacksRecorder callbacks = new(consumer)
        {
            OnFirstAssigned = () =>
            {
                consumer.Unsubscribe();
                consumer.Dispose();
            }
        };

        consumer.Subscribe("topic");
        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeFalse();

        callbacks.Log.ShouldBe(["assigned 0", "revoked 0"]);
        consumer.Assignment.ShouldBeEmpty();
    }

    [Fact]
    public void Dispose_ShouldNotPreventQueuedRevocation_WhenClosedWhileRevokedHandlerIsRunning()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { Assignment = [Partition0, Partition1] };
        MockedConfluentConsumer consumer = GetConsumer(consumerGroup, true);

        CallbacksRecorder callbacks = new(consumer)
        {
            OnRevoked = () =>
            {
                if (consumer.IsDisposed)
                    return;

                consumer.Close();
                consumer.Dispose();
            }
        };

        consumer.Subscribe("topic");
        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeTrue();

        consumer.OnPartitionsRevoked([Partition1]);

        callbacks.Log.ShouldBe(["assigned 0,1", "revoked 1", "revoked 0"]);
        consumer.Assignment.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Assign_ShouldKeepManualAssignment_WhenUnsubscribedWhileHandlerIsRunning(bool assignWhileRevoking)
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { Assignment = [Partition0] };
        MockedConfluentConsumer consumer = GetConsumer(consumerGroup);
        CallbacksRecorder callbacks = new(consumer)
        {
            OnFirstAssigned = () =>
            {
                consumer.Unsubscribe();

                if (!assignWhileRevoking)
                    consumer.Assign(new TopicPartitionOffset(Partition0, 7));
            },
            OnRevoked = () =>
            {
                if (assignWhileRevoking)
                    consumer.Assign(new TopicPartitionOffset(Partition0, 7));
            }
        };

        consumer.Subscribe("topic");
        consumer.EnsurePartitionsAssigned(CancellationToken.None);

        callbacks.Log.ShouldBe(["assigned 0", "revoked 0"]);
        consumer.PartitionsAssigned.ShouldBeTrue();
        consumer.Assignment.ShouldBe([Partition0]);
        consumer.GetStoredOffset(Partition0).Offset.ShouldBe(new Offset(7));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OnPartitionsRevoked_ShouldDiscardOffsets_WhenPartitionIsNotAssignedAgainWhileRevoking(bool assignOtherPartition)
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { Assignment = [Partition0, Partition1] };
        MockedConfluentConsumer consumer = GetConsumer(consumerGroup);

        _ = new CallbacksRecorder(consumer)
        {
            OnRevoked = () =>
            {
                consumer.Assign(Partition1);

                if (assignOtherPartition)
                    consumer.Assign(Partition0);
                else
                    consumer.Unassign();
            }
        };

        consumer.Subscribe("topic");
        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeTrue();

        consumer.StoreOffset(new TopicPartitionOffset(Partition1, 3));
        consumer.OnPartitionsRevoked([Partition0, Partition1]);

        consumer.Assignment.ShouldBe(assignOtherPartition ? [Partition0] : []);
        consumer.GetStoredOffset(Partition1).Offset.ShouldBe(Offset.Unset);
        consumer.Commit().ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OnPartitionsRevoked_ShouldDiscardPendingCommit_WhenPartitionIsAssignedAgainWhileRevoking(bool unassign)
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { Assignment = [Partition0] };
        MockedConfluentConsumer consumer = GetConsumer(consumerGroup);

        _ = new CallbacksRecorder(consumer)
        {
            OnRevoked = () =>
            {
                consumer.Assign(new TopicPartitionOffset(Partition0, 7));

                if (unassign)
                    consumer.Unassign();
            }
        };

        consumer.Subscribe("topic");
        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeTrue();

        consumer.StoreOffset(new TopicPartitionOffset(Partition0, 3));
        consumer.OnPartitionsRevoked([Partition0]);

        consumer.Assignment.ShouldBe(unassign ? [] : [Partition0]);
        consumer.GetStoredOffset(Partition0).Offset.ShouldBe(unassign ? Offset.Unset : new Offset(7));
        consumer.Commit().ShouldBeEmpty();
    }

    [Fact]
    public void Unassign_ShouldNotPreventQueuedRevocation_WhenCalledWhileHandlerIsRunning()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { Assignment = [Partition0] };
        MockedConfluentConsumer consumer = GetConsumer(consumerGroup);

        CallbacksRecorder callbacks = new(consumer)
        {
            OnFirstAssigned = () =>
            {
                consumer.OnRebalancing();
                consumer.OnPartitionsRevoked([Partition0]);
                consumer.Unassign();
            }
        };

        consumer.Subscribe("topic");
        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeFalse();

        callbacks.Log.ShouldBe(["assigned 0", "revoked 0"]);
        consumer.Assignment.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true, 3)]
    [InlineData(false, 7)]
    public void EnsurePartitionsAssigned_ShouldStartFromLatestCommittedOffset_WhenCommittedDuringOverlappingRebalance(
        bool seek,
        int expectedOffset)
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { Assignment = [Partition0] };
        MockedConfluentConsumer consumer = GetConsumer(consumerGroup);
        _ = new CallbacksRecorder(consumer) { OnFirstAssigned = consumer.OnRebalancing };

        consumer.Subscribe("topic");
        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeFalse();
        consumer.Assignment.ShouldBe([Partition0]);

        if (seek)
            consumer.Seek(new TopicPartitionOffset(Partition0, 3));

        consumerGroup.StoredCommittedOffsets[Partition0] = new TopicPartitionOffset(Partition0, 7);
        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeTrue();

        consumer.GetStoredOffset(Partition0).Offset.ShouldBe(new Offset(expectedOffset));
    }

    [Theory]
    [InlineData(-1000, 7)] // Offset.Stored
    [InlineData(-1, 0)] // Offset.End, the topic is empty
    [InlineData(3, 3)]
    public void EnsurePartitionsAssigned_ShouldOnlyReadCommittedOffsetAgain_WhenHandlerReturnsStoredOffset(
        int returnedOffset,
        int expectedOffset)
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { Assignment = [Partition0] };
        MockedConfluentConsumer consumer = GetConsumer(consumerGroup);

        consumer.PartitionsAssignedHandler = (_, partitions) =>
        {
            consumer.OnRebalancing();

            return partitions.Select(partition => new TopicPartitionOffset(partition, returnedOffset));
        };

        consumer.Subscribe("topic");
        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeFalse();

        consumer.PartitionsAssignedHandler = null;
        consumerGroup.StoredCommittedOffsets[Partition0] = new TopicPartitionOffset(Partition0, 7);
        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeTrue();

        consumer.GetStoredOffset(Partition0).Offset.ShouldBe(new Offset(expectedOffset));
    }

    [Fact]
    public void Unsubscribe_ShouldRevokeManualAssignment_WhenSubscribed()
    {
        MockedConfluentConsumer consumer = GetConsumer(new FakeInternalMockedConsumerGroup());
        CallbacksRecorder callbacks = new(consumer);

        consumer.Subscribe("topic");
        consumer.Assign(Partition0);
        consumer.Unsubscribe();

        callbacks.Log.ShouldBe(["revoked 0"]);
        consumer.Assignment.ShouldBeEmpty();
    }

    [Fact]
    public void EnsurePartitionsAssigned_ShouldInvokeAssignedHandlerAgain_WhenOverlappingRebalanceRevokesAndReassignsSamePartition()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { Assignment = [Partition0] };
        MockedConfluentConsumer consumer = GetConsumer(consumerGroup);
        CallbacksRecorder callbacks = new(consumer)
        {
            OnFirstAssigned = () =>
            {
                consumer.OnRebalancing();
                consumer.OnPartitionsRevoked([Partition0]);
            }
        };

        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeFalse();

        callbacks.Log.ShouldBe(["assigned 0", "revoked 0"]);
        consumer.Assignment.ShouldBeEmpty();

        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeTrue();

        callbacks.Log.ShouldBe(["assigned 0", "revoked 0", "assigned 0"]);
        consumer.Assignment.ShouldBe([Partition0]);
        consumerGroup.AssignmentCompleteCount.ShouldBe(1);
    }

    [Fact]
    public void Unsubscribe_ShouldRevokeAssignment()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { Assignment = [Partition0, Partition1] };
        MockedConfluentConsumer consumer = GetConsumer(consumerGroup);
        List<TopicPartition> revokedPartitions = [];

        consumer.PartitionsRevokedHandler = (_, partitions) =>
        {
            revokedPartitions.AddRange(partitions.Select(partition => partition.TopicPartition));
            return partitions;
        };

        consumer.Subscribe("topic");
        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeTrue();

        consumer.Unsubscribe();

        revokedPartitions.ShouldBe([Partition0, Partition1], ignoreOrder: true);
        consumer.Assignment.ShouldBeEmpty();
    }

    [Fact]
    public void Close_ShouldRevokeAssignment_WhenStillSubscribed()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { Assignment = [Partition0, Partition1] };
        MockedConfluentConsumer consumer = GetConsumer(consumerGroup);
        List<TopicPartition> revokedPartitions = [];

        consumer.PartitionsRevokedHandler = (_, partitions) =>
        {
            revokedPartitions.AddRange(partitions.Select(partition => partition.TopicPartition));
            return partitions;
        };

        consumer.Subscribe("topic");
        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeTrue();

        consumer.Close();

        revokedPartitions.ShouldBe([Partition0, Partition1], ignoreOrder: true);
        consumer.Assignment.ShouldBeEmpty();
    }

    [Fact]
    public void Close_ShouldNotRevokeAssignmentAgain_WhenUnsubscribed()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { Assignment = [Partition0] };
        MockedConfluentConsumer consumer = GetConsumer(consumerGroup);
        int revokedCallbacks = 0;

        consumer.PartitionsRevokedHandler = (_, partitions) =>
        {
            revokedCallbacks++;
            return partitions;
        };

        consumer.Subscribe("topic");
        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeTrue();
        consumer.Unsubscribe();

        consumer.Close();

        revokedCallbacks.ShouldBe(1);
    }

    [Fact]
    public void Dispose_ShouldNotRevokeAssignment()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { Assignment = [Partition0] };
        MockedConfluentConsumer consumer = GetConsumer(consumerGroup);
        int revokedCallbacks = 0;

        consumer.PartitionsRevokedHandler = (_, partitions) =>
        {
            revokedCallbacks++;
            return partitions;
        };

        consumer.Subscribe("topic");
        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeTrue();

        consumer.Dispose();

        revokedCallbacks.ShouldBe(0);
        consumer.MemberId.ShouldBeEmpty();
    }

    [Fact]
    public void Close_ShouldNotRevokeManualAssignment()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new();
        MockedConfluentConsumer consumer = GetConsumer(consumerGroup);
        int revokedCallbacks = 0;

        consumer.PartitionsRevokedHandler = (_, partitions) =>
        {
            revokedCallbacks++;
            return partitions;
        };

        consumer.Assign([new TopicPartitionOffset(Partition0, Offset.Unset)]);

        consumer.Close();

        revokedCallbacks.ShouldBe(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Close_ShouldAutoCommitLowerOffsetOfManualAssignment(bool enableAutoCommit)
    {
        FakeInternalMockedConsumerGroup consumerGroup = new();
        using MockedConfluentConsumer consumer = GetConsumer(consumerGroup, enableAutoCommit);
        consumer.Assign([new TopicPartitionOffset(Partition0, Offset.Unset)]);
        consumer.Commit([new TopicPartitionOffset(Partition0, 5)]);
        consumer.StoreOffset(new TopicPartitionOffset(Partition0, 1));
        consumerGroup.Commits.Clear();

        consumer.Close();

        consumerGroup.Commits.ShouldBe(enableAutoCommit ? [new TopicPartitionOffset(Partition0, 1)] : []);
    }

    [Fact]
    public void MemberId_ShouldBeClearedAfterRevocation_WhenUnsubscribing()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { Assignment = [Partition0] };
        MockedConfluentConsumer consumer = GetConsumer(consumerGroup);
        string? memberIdDuringRevocation = null;

        consumer.PartitionsRevokedHandler = (_, partitions) =>
        {
            memberIdDuringRevocation = consumer.MemberId;
            return partitions;
        };

        consumer.Subscribe("topic");
        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeTrue();

        consumer.Unsubscribe();

        memberIdDuringRevocation.ShouldNotBeNullOrEmpty();
        consumer.MemberId.ShouldBeEmpty();
    }

    [Fact]
    public void MemberId_ShouldBeKeptForConsumerLifetime_WhenUsingConsumerGroupProtocol()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { Assignment = [Partition0] };
        MockedConfluentConsumer consumer = GetConsumer(consumerGroup, groupProtocol: GroupProtocol.Consumer);
        string memberId = consumer.MemberId;

        memberId.ShouldNotBeEmpty();

        consumer.Subscribe("topic");
        consumer.Unsubscribe();
        consumer.Close();

        consumer.MemberId.ShouldBe(memberId);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(GroupProtocol.Consumer)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Not an issue")]
    public void MemberId_ShouldChangeOnceAssignmentIsLost_WhenUsingClassicProtocol(GroupProtocol? groupProtocol)
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { Assignment = [Partition0] };
        using MockedConfluentConsumer consumer = GetConsumer(consumerGroup, groupProtocol: groupProtocol);
        consumer.Subscribe("topic");
        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeTrue();
        string memberId = consumer.MemberId;
        string? memberIdDuringLoss = null;
        consumer.PartitionsLostHandler = (_, _) => memberIdDuringLoss = consumer.MemberId;

        consumer.OnAssignmentLost();

        consumer.MemberId.ShouldBe(groupProtocol == null ? "" : memberId);

        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeTrue();

        memberIdDuringLoss.ShouldBe(groupProtocol == null ? "" : memberId);
        consumer.MemberId.ShouldNotBeEmpty();
        (consumer.MemberId == memberId).ShouldBe(groupProtocol != null);
    }

    [Fact]
    public void MemberId_ShouldBeSetAgain_WhenAssignmentIsLostBeforeAnyPartitionIsAssigned()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { Assignment = [Partition0] };
        using MockedConfluentConsumer consumer = GetConsumer(consumerGroup);
        consumer.Subscribe("topic");

        consumer.OnAssignmentLost();
        consumer.MemberId.ShouldBeEmpty();
        consumer.EnsurePartitionsAssigned(CancellationToken.None);

        consumer.MemberId.ShouldNotBeEmpty();
    }

    [Fact]
    public void MemberId_ShouldStayEmpty_WhenAssignmentIsLostWhileUnsubscribing()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { Assignment = [Partition0] };
        using MockedConfluentConsumer consumer = GetConsumer(consumerGroup);
        consumer.Subscribe("topic");
        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeTrue();

        consumer.Unsubscribe();
        consumer.OnAssignmentLost();
        consumer.EnsurePartitionsAssigned(CancellationToken.None);

        consumer.MemberId.ShouldBeEmpty();
    }

    [Fact]
    public void MemberId_ShouldBeSetOnlyWhileSubscribed()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { Assignment = [Partition0] };
        MockedConfluentConsumer consumer = GetConsumer(consumerGroup);

        consumer.MemberId.ShouldBeEmpty();

        consumer.Subscribe("topic");
        string memberId = consumer.MemberId;

        memberId.ShouldNotBeEmpty();

        consumer.Subscribe("topic2");

        consumer.MemberId.ShouldBe(memberId);

        consumer.Unsubscribe();

        consumer.MemberId.ShouldBeEmpty();

        consumer.Subscribe("topic");

        consumer.MemberId.ShouldNotBeEmpty();
        consumer.MemberId.ShouldNotBe(memberId);

        consumer.Close();

        consumer.MemberId.ShouldBeEmpty();
    }

    [Fact]
    public void Unsubscribe_ShouldNotRevokeManualAssignment()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new();
        MockedConfluentConsumer consumer = GetConsumer(consumerGroup);
        int revokedCallbacks = 0;

        consumer.PartitionsRevokedHandler = (_, partitions) =>
        {
            revokedCallbacks++;
            return partitions;
        };

        consumer.Assign([new TopicPartitionOffset(Partition0, Offset.Unset)]);

        consumer.Unsubscribe();

        revokedCallbacks.ShouldBe(0);
        consumer.Assignment.ShouldBe([Partition0]);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Not an issue")]
    public void EnsurePartitionsAssigned_ShouldReleaseWholeAssignmentAndAssignItAgain_WhenAssignedHandlerFails()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { Assignment = [Partition0] };
        using MockedConfluentConsumer consumer = GetConsumer(consumerGroup, true);
        List<IReadOnlyCollection<TopicPartition>> assignedCallbacks = [];

        consumer.PartitionsAssignedHandler = (_, partitions) =>
        {
            assignedCallbacks.Add([.. partitions]);

            return assignedCallbacks.Count == 2
                ? throw new InvalidOperationException("test")
                : partitions.Select(partition => new TopicPartitionOffset(partition, Offset.Unset));
        };

        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeTrue();
        consumer.StoreOffset(new TopicPartitionOffset(Partition0, 5));
        consumer.OnRebalancing();
        consumerGroup.Assignment = [Partition0, Partition1];

        Action act = () => consumer.EnsurePartitionsAssigned(CancellationToken.None);

        act.ShouldThrow<InvalidOperationException>();
        consumer.Assignment.ShouldBeEmpty();
        consumerGroup.Commits.ShouldBe([new TopicPartitionOffset(Partition0, 5)]);

        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeTrue();

        assignedCallbacks[2].ShouldBe([Partition0, Partition1], true);
        consumer.Assignment.ShouldBe([Partition0, Partition1], true);
    }

    [Fact]
    public void OnPartitionsRevoked_ShouldKeepOtherPartitions_WhenRevokedHandlerSucceeds()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { Assignment = [Partition0, Partition1] };
        using MockedConfluentConsumer consumer = GetConsumer(consumerGroup);

        consumer.PartitionsRevokedHandler = (_, partitions) => partitions;

        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeTrue();
        consumer.OnPartitionsRevoked([Partition0]);

        consumer.Assignment.ShouldBe([Partition1]);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Not an issue")]
    public void EnsurePartitionsAssigned_ShouldAssignPartitionsAgain_WhenLostWhileAssignedHandlerIsRunning()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { Assignment = [Partition0] };
        using MockedConfluentConsumer consumer = GetConsumer(consumerGroup);
        List<string> callbacks = [];
        consumer.PartitionsLostHandler = (_, _) => callbacks.Add("lost");
        consumer.PartitionsAssignedHandler = (_, partitions) =>
        {
            if (!callbacks.Contains("assigned"))
                consumer.OnAssignmentLost();

            callbacks.Add("assigned");
            return partitions.Select(partition => new TopicPartitionOffset(partition, Offset.Unset));
        };

        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeFalse();
        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeTrue();

        callbacks.ShouldBe(["assigned", "lost", "assigned"]);
        consumer.Assignment.ShouldBe([Partition0]);
    }

    [Fact]
    public void Consume_ShouldThrow_WhenAssignedHandlerIsCanceled()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { Assignment = [Partition0] };
        using MockedConfluentConsumer consumer = GetConsumer(consumerGroup);
        OperationCanceledException exception = new("test");
        consumer.PartitionsAssignedHandler = (_, _) => throw exception;

        Should.Throw<OperationCanceledException>(() => consumer.Consume(TimeSpan.FromSeconds(5))).ShouldBeSameAs(exception);
    }

    [Fact]
    public void OnPartitionsRevoked_ShouldReleaseWholeAssignment_WhenRevokedHandlerFails()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { Assignment = [Partition0, Partition1] };
        MockedConfluentConsumer consumer = GetConsumer(consumerGroup);

        consumer.PartitionsRevokedHandler = (_, _) => throw new InvalidOperationException("test");

        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeTrue();

        Action act = () => consumer.OnPartitionsRevoked([Partition0]);

        act.ShouldThrow<InvalidOperationException>();
        consumer.Assignment.ShouldBeEmpty();
    }

    [Fact]
    public void Consume_ShouldThrowOnceBeforeAssigningPartitionsAgain_WhenRevokedHandlerFailed()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { Assignment = [Partition0, Partition1] };
        using MockedConfluentConsumer consumer = GetConsumer(consumerGroup);
        InvalidOperationException exception = new("test");
        int assignedCallbacksCount = 0;

        consumer.PartitionsAssignedHandler = (_, partitions) =>
        {
            assignedCallbacksCount++;

            return partitions.Select(partition => new TopicPartitionOffset(partition, Offset.Unset));
        };
        consumer.PartitionsRevokedHandler = (_, _) => throw exception;

        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeTrue();
        consumer.OnRebalancing();

        // The group invokes the handler from its own thread and ignores the failure
        Should.Throw<InvalidOperationException>(() => consumer.OnPartitionsRevoked([Partition0]));

        Should.Throw<InvalidOperationException>(() => consumer.Consume(TimeSpan.FromMilliseconds(50))).ShouldBeSameAs(exception);
        assignedCallbacksCount.ShouldBe(1);

        consumer.Consume(TimeSpan.FromMilliseconds(50)).ShouldBeNull();
        assignedCallbacksCount.ShouldBe(2);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The handler isn't invoked after disposing")]
    public void Consume_ShouldThrowOnce_WhenRevokedHandlerInvokedByPollFails()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { Assignment = [Partition0, Partition1] };
        using MockedConfluentConsumer consumer = GetConsumer(consumerGroup);
        InvalidOperationException exception = new("test");
        bool isRevocationQueued = false;

        // The partitions are revoked while they are being assigned: the poll processes the revocation once the handler returned
        consumer.PartitionsAssignedHandler = (_, partitions) =>
        {
            if (!isRevocationQueued)
            {
                isRevocationQueued = true;
                consumer.OnRebalancing();
                consumer.OnPartitionsRevoked([Partition0]);
            }

            return partitions.Select(partition => new TopicPartitionOffset(partition, Offset.Unset));
        };
        consumer.PartitionsRevokedHandler = (_, _) => throw exception;

        Should.Throw<InvalidOperationException>(() => consumer.Consume(TimeSpan.FromMilliseconds(50))).ShouldBeSameAs(exception);
        consumer.Consume(TimeSpan.FromMilliseconds(50)).ShouldBeNull();
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The handler isn't invoked after disposing")]
    public void Consume_ShouldThrowOnce_WhenAnotherRevocationIsQueuedWhileRevokedHandlerFails()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { Assignment = [Partition0, Partition1] };
        using MockedConfluentConsumer consumer = GetConsumer(consumerGroup);
        InvalidOperationException exception = new("test");
        List<TopicPartition> revokedPartitions = [];
        Exception? exceptionWhileRevoking = null;

        consumer.PartitionsRevokedHandler = (_, partitions) =>
        {
            revokedPartitions.AddRange(partitions.Select(partition => partition.TopicPartition));

            if (revokedPartitions.Count == 1)
            {
                consumer.OnPartitionsRevoked([Partition1]);
                throw exception;
            }

            exceptionWhileRevoking = Record.Exception(() => consumer.Consume(TimeSpan.FromMilliseconds(50)));

            return partitions;
        };

        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeTrue();
        consumer.OnRebalancing();

        Should.Throw<InvalidOperationException>(() => consumer.OnPartitionsRevoked([Partition0]));

        revokedPartitions.ShouldBe([Partition0, Partition1]);
        exceptionWhileRevoking.ShouldBeNull();
        Should.Throw<InvalidOperationException>(() => consumer.Consume(TimeSpan.FromMilliseconds(50))).ShouldBeSameAs(exception);
        consumer.Consume(TimeSpan.FromMilliseconds(50)).ShouldBeNull();
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The polling thread is joined before disposing")]
    public void Consume_ShouldThrowBeforeAssigningPartitionsAgain_WhenRevokedHandlerFailsWhilePolling()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { Assignment = [Partition0, Partition1] };
        using MockedConfluentConsumer consumer = GetConsumer(consumerGroup);
        InvalidOperationException exception = new("test");
        int assignedCallbacksCount = 0;
        int assignedCallbacksCountWhenThrown = 0;
        Exception? pollException = null;

        consumer.PartitionsAssignedHandler = (_, partitions) =>
        {
            assignedCallbacksCount++;

            return partitions.Select(partition => new TopicPartitionOffset(partition, Offset.Unset));
        };
        consumer.PartitionsRevokedHandler = (_, _) => throw exception;

        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeTrue();
        consumer.OnRebalancing();

        Thread pollingThread = new(() =>
        {
            pollException = Record.Exception(() => consumer.Consume(TimeSpan.FromMilliseconds(50)));
            assignedCallbacksCountWhenThrown = assignedCallbacksCount;
        });

        // Invoked while the consumer holds the lock guarding its assignment: the poll that already started waits for it, while the
        // revocation fails
        consumerGroup.IsRebalancing = true;
        consumerGroup.RebalancingCallback = () =>
        {
            consumerGroup.RebalancingCallback = null;
            consumerGroup.IsRebalancing = false;
            pollingThread.Start();
            SpinWait.SpinUntil(
                () => pollingThread.ThreadState == System.Threading.ThreadState.WaitSleepJoin,
                TimeSpan.FromSeconds(10)).ShouldBeTrue();
            Should.Throw<InvalidOperationException>(() => consumer.OnPartitionsRevoked([Partition0]));
        };

        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeFalse();

        pollingThread.Join(TimeSpan.FromSeconds(10)).ShouldBeTrue();
        pollException.ShouldBeSameAs(exception);
        assignedCallbacksCountWhenThrown.ShouldBe(1);
    }

    [Fact]
    public void Unsubscribe_ShouldReleaseAssignment_WhenRevokedHandlerFails()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { Assignment = [Partition0] };
        MockedConfluentConsumer consumer = GetConsumer(consumerGroup);

        consumer.PartitionsRevokedHandler = (_, _) => throw new InvalidOperationException("test");

        consumer.Subscribe("topic");
        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeTrue();

        Action act = consumer.Unsubscribe;

        act.ShouldThrow<InvalidOperationException>();
        consumer.Assignment.ShouldBeEmpty();
        consumer.MemberId.ShouldBeEmpty();
    }

    [Fact]
    public void Subscribe_ShouldThrow_WhenPatternIsNotValid()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new();
        MockedConfluentConsumer consumer = GetConsumer(consumerGroup);

        Action act = () => consumer.Subscribe(["topic", "^topic-[a-z"]);

        KafkaException exception = act.ShouldThrow<KafkaException>();
        exception.Error.Code.ShouldBe(ErrorCode.Local_InvalidArg);
        consumer.Subscription.ShouldBeEmpty();
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Not an issue")]
    public async Task Unsubscribe_ShouldNotRevokeAgain_WhenRebalanceIsRevokingPartitions()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { Assignment = [Partition0, Partition1] };
        MockedConfluentConsumer consumer = GetConsumer(consumerGroup);
        TaskCompletionSource revoking = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ManualResetEventSlim releaseRevocation = new();
        ConcurrentQueue<TopicPartition> revokedPartitions = new();

        consumer.PartitionsRevokedHandler = (_, partitions) =>
        {
            revoking.TrySetResult();
            releaseRevocation.Wait(TimeSpan.FromSeconds(5));
            partitions.ForEach(partition => revokedPartitions.Enqueue(partition.TopicPartition));
            return partitions;
        };

        consumer.Subscribe("topic");
        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeTrue();

        // A rebalance revoking a partition on the group's thread
        Task rebalance = Task.Run(() => consumer.OnPartitionsRevoked([Partition0]));
        await revoking.Task.WaitAsync(TimeSpan.FromSeconds(5));

        consumer.Unsubscribe();
        releaseRevocation.Set();
        await rebalance.WaitAsync(TimeSpan.FromSeconds(5));

        revokedPartitions.ShouldBe([Partition0, Partition1]);
        consumer.Assignment.ShouldBeEmpty();
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Not an issue")]
    public void OnPartitionsRevoked_ShouldAutoCommit_WhenRevokedHandlerFails()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { Assignment = [Partition0] };
        using MockedConfluentConsumer consumer = GetConsumer(consumerGroup, true);

        consumer.PartitionsRevokedHandler = (_, _) => throw new InvalidOperationException("test");

        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeTrue();
        consumer.StoreOffset(new TopicPartitionOffset(Partition0, 5));

        Action act = () => consumer.OnPartitionsRevoked([Partition0]);

        act.ShouldThrow<InvalidOperationException>();
        consumerGroup.Commits.ShouldBe([new TopicPartitionOffset(Partition0, 5)]);
        consumer.Assignment.ShouldBeEmpty();
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToModifiedClosure", Justification = "Not an issue")]
    public void OnPartitionsRevoked_ShouldProcessQueuedRevocation_WhenRevokedHandlerFails()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { Assignment = [Partition0, Partition1] };
        MockedConfluentConsumer consumer = GetConsumer(consumerGroup);
        int revokedCallbacks = 0;

        consumer.PartitionsRevokedHandler = (_, partitions) =>
        {
            if (++revokedCallbacks > 1)
                return partitions;

            // Queued until this callback returns
            consumer.OnPartitionsRevoked([Partition1]);
            throw new InvalidOperationException("test");
        };

        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeTrue();

        Action act = () => consumer.OnPartitionsRevoked([Partition0]);

        act.ShouldThrow<InvalidOperationException>();
        revokedCallbacks.ShouldBe(2);
        consumer.Assignment.ShouldBeEmpty();
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Invoked by Consume, before the disposal")]
    public void Consume_ShouldNotReturnPulledRecord_WhenPartitionIsSoughtMeanwhile()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { Assignment = [Partition0] };
        IInMemoryPartition partition = Substitute.For<IInMemoryPartition>();
        using MockedConfluentConsumer consumer = GetConsumer(consumerGroup, topics: GetTopics(partition));
        bool sought = false;
        partition.TryPull(Arg.Any<Offset>(), out Arg.Any<ConsumeResult<byte[]?, byte[]?>?>()).Returns(callInfo =>
        {
            callInfo[1] = new ConsumeResult<byte[]?, byte[]?>
            {
                Topic = Partition0.Topic,
                Partition = Partition0.Partition,
                Offset = callInfo.ArgAt<Offset>(0),
                Message = new Message<byte[]?, byte[]?>()
            };

            // Seek (e.g. a rollback) while the record is being pulled
            if (!sought)
            {
                sought = true;
                consumer.Seek(new TopicPartitionOffset(Partition0, 42));
            }

            return true;
        });

        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeTrue();
        ConsumeResult<byte[]?, byte[]?>? result = consumer.Consume(TimeSpan.FromSeconds(5));

        result.ShouldNotBeNull();
        result.Offset.Value.ShouldBe(42);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Awaited before the disposal")]
    public async Task AutoCommit_ShouldInvokeOffsetsCommittedHandlerWithoutBlockingStoreOffset()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { Assignment = [Partition0] };
        using MockedConfluentConsumer consumer = GetConsumer(consumerGroup, true, autoCommitIntervalMs: 10);
        TaskCompletionSource<bool> offsetStoredFromOtherThread = new(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.OffsetsCommittedHandler = (_, _) =>
        {
            if (offsetStoredFromOtherThread.Task.IsCompleted)
                return;

            bool stored = Task.Run(() => consumer.StoreOffset(new TopicPartitionOffset(Partition0, 6))).Wait(TimeSpan.FromSeconds(5));
            offsetStoredFromOtherThread.TrySetResult(stored);
        };

        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeTrue();
        consumer.StoreOffset(new TopicPartitionOffset(Partition0, 5));

        (await offsetStoredFromOtherThread.Task.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBeTrue();
    }

    [Theory]
    [InlineData(10, 60_000)]
    [InlineData(null, 10)]
    public async Task AutoCommit_ShouldCommitAtOverriddenOrConfiguredInterval(int? overriddenIntervalMs, int? configuredIntervalMs)
    {
        MockedKafkaOptions options = new()
        {
            OverriddenAutoCommitIntervalMs = overriddenIntervalMs,
            PartitionsAssignmentDelay = TimeSpan.Zero
        };
        using MockedConfluentConsumer consumer = GetConsumer(
            new FakeInternalMockedConsumerGroup(),
            true,
            autoCommitIntervalMs: configuredIntervalMs,
            options: options);
        TaskCompletionSource committed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.OffsetsCommittedHandler = (_, _) => committed.TrySetResult();

        consumer.StoreOffset(new TopicPartitionOffset(Partition0, 1));

        // Less than the default interval of the client
        await Should.NotThrowAsync(committed.Task.WaitAsync(TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public async Task AutoCommit_ShouldNotCommitBeforeFirstIntervalElapses()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new();
        MockedKafkaOptions options = new()
        {
            OverriddenAutoCommitIntervalMs = 3_600_000,
            PartitionsAssignmentDelay = TimeSpan.Zero
        };
        List<MockedConfluentConsumer> consumers = [];

        try
        {
            // Many consumers, since a commit at startup would include the offset only if it ran after the offset is stored
            for (int i = 0; i < 100; i++)
            {
                MockedConfluentConsumer consumer = GetConsumer(consumerGroup, true, options: options);
                consumers.Add(consumer);
                consumer.StoreOffset(new TopicPartitionOffset(Partition0, 1));
            }

            await Task.Delay(100);

            consumerGroup.Commits.ShouldBeEmpty();
        }
        finally
        {
            consumers.ForEach(consumer => consumer.Dispose());
        }
    }

    [Fact]
    public async Task AutoCommit_ShouldRetry_WhenCommitFails()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { NextCommitException = new InvalidOperationException("test") };
        TaskCompletionSource<IReadOnlyCollection<TopicPartitionOffset>> committed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        consumerGroup.CommitCallback = offsets => committed.TrySetResult(offsets);
        MockedKafkaOptions options = new()
        {
            OverriddenAutoCommitIntervalMs = 10,
            PartitionsAssignmentDelay = TimeSpan.Zero
        };
        using MockedConfluentConsumer consumer = GetConsumer(consumerGroup, true, options: options);

        consumer.StoreOffset(new TopicPartitionOffset(Partition0, 5));
        IReadOnlyCollection<TopicPartitionOffset> committedOffsets = await committed.Task.WaitAsync(TimeSpan.FromSeconds(10));

        committedOffsets.ShouldBe([new TopicPartitionOffset(Partition0, 5)]);
        consumerGroup.NextCommitException.ShouldBeNull();
    }

    [Fact]
    public async Task AutoCommit_ShouldInvokeOffsetsCommittedHandler()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new();
        using MockedConfluentConsumer consumer = GetConsumer(consumerGroup, true, autoCommitIntervalMs: 10);
        TaskCompletionSource<CommittedOffsets> notified = new(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.OffsetsCommittedHandler = (_, offsets) => notified.TrySetResult(offsets);

        consumer.StoreOffset(new TopicPartitionOffset(Partition0, 5));
        CommittedOffsets committedOffsets = await notified.Task.WaitAsync(TimeSpan.FromSeconds(10));

        committedOffsets.Error.IsError.ShouldBeFalse();
        TopicPartitionOffsetError committedOffset = committedOffsets.Offsets.ShouldHaveSingleItem();
        committedOffset.TopicPartitionOffset.ShouldBe(new TopicPartitionOffset(Partition0, 5));
        committedOffset.Error.IsError.ShouldBeFalse();
    }

    [Fact]
    public async Task AutoCommit_ShouldBeSupported_WhenNoOffsetsCommittedHandlerIsSet()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new();
        using MockedConfluentConsumer consumer = GetConsumer(consumerGroup, true, autoCommitIntervalMs: 10);
        TaskCompletionSource committed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        consumerGroup.CommitCallback = _ => committed.TrySetResult();
        consumer.StoreOffset(new TopicPartitionOffset(Partition0, 5));
        await committed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(50);

        Should.NotThrow(consumer.Close);
    }

    [Fact]
    public void OnPartitionsRevoked_ShouldAutoCommitLowerOffsetOfRevokedPartitionsOnly()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { Assignment = [Partition0, Partition1] };
        using MockedConfluentConsumer consumer = GetConsumer(consumerGroup, true);
        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeTrue();
        consumer.Commit([new TopicPartitionOffset(Partition0, 5), new TopicPartitionOffset(Partition1, 5)]);
        consumer.StoreOffset(new TopicPartitionOffset(Partition0, 1));
        consumer.StoreOffset(new TopicPartitionOffset(Partition1, 6));
        consumerGroup.Commits.Clear();

        consumer.OnPartitionsRevoked([Partition0]);

        consumerGroup.Commits.ShouldBe([new TopicPartitionOffset(Partition0, 1)]);
    }

    // Like librdkafka, which keeps the last committed offset it knows also while the partition isn't assigned
    [Fact]
    public void Commit_ShouldNotLowerOffset_WhenPartitionIsAssignedAgainAtLowerOffset()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { Assignment = [Partition0] };
        using MockedConfluentConsumer consumer = GetConsumer(consumerGroup);
        consumer.PartitionsAssignedHandler = (_, partitions) => partitions.Select(partition => new TopicPartitionOffset(partition, 0));
        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeTrue();
        consumer.Commit([new TopicPartitionOffset(Partition0, 5)]);

        consumer.OnPartitionsRevoked([Partition0]);
        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeTrue();
        consumer.StoreOffset(new TopicPartitionOffset(Partition0, 1));

        consumer.Commit().ShouldBeEmpty();
    }

    // The group can assign the partitions as soon as the consumer leaves, while its revoked handler is still running
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AutoCommit_ShouldNotReplaceOffsetOfNextOwner_WhenRevokedHandlerIsStillRunningAfterLeaving(bool unsubscribe)
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { Assignment = [Partition0] };
        using MockedConfluentConsumer consumer = GetConsumer(consumerGroup, true);
        consumer.PartitionsRevokedHandler = (_, partitions) =>
        {
            consumerGroup.Commit([new TopicPartitionOffset(Partition0, 2)]);
            return partitions;
        };
        consumer.Subscribe("topic");
        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeTrue();
        consumer.Commit([new TopicPartitionOffset(Partition0, 5)]);
        consumer.StoreOffset(new TopicPartitionOffset(Partition0, 1));
        consumerGroup.Commits.Clear();
        consumerGroup.LeaveCallback = () => consumerGroup.Commits.ShouldBe([new TopicPartitionOffset(Partition0, 1)]);

        if (unsubscribe)
            consumer.Unsubscribe();

        consumer.Close();

        consumerGroup.LeavesCount.ShouldBe(unsubscribe ? 2 : 1);
        consumerGroup.Commits.ShouldBe([new TopicPartitionOffset(Partition0, 1), new TopicPartitionOffset(Partition0, 2)]);
    }

    [Theory]
    [InlineData("close")]
    [InlineData("unsubscribe")]
    [InlineData("rebalance")]
    [InlineData("close with manual assignment")]
    public void AutoCommit_ShouldInvokeOffsetsCommittedHandlerOnce_WhenPartitionIsReleased(string release)
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { Assignment = [Partition0] };
        using MockedConfluentConsumer consumer = GetConsumer(consumerGroup, true);
        List<CommittedOffsets> notifications = [];
        consumer.OffsetsCommittedHandler = (_, offsets) => notifications.Add(offsets);

        if (release == "close with manual assignment")
        {
            consumer.Assign(new TopicPartitionOffset(Partition0, 0));
        }
        else
        {
            consumer.Subscribe("topic");
            consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeTrue();
        }

        consumer.StoreOffset(new TopicPartitionOffset(Partition0, 5));

        if (release == "unsubscribe")
            consumer.Unsubscribe();
        else if (release == "rebalance")
            consumer.OnPartitionsRevoked([Partition0]);

        consumer.Close();

        CommittedOffsets notification = notifications.ShouldHaveSingleItem();
        notification.Error.IsError.ShouldBeFalse();
        notification.Offsets.ShouldHaveSingleItem().TopicPartitionOffset.ShouldBe(new TopicPartitionOffset(Partition0, 5));
    }

    [Fact]
    public void AutoCommit_ShouldNotCommit_WhenLostPartitionIsReleased()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { Assignment = [Partition0] };
        using MockedConfluentConsumer consumer = GetConsumer(consumerGroup, true);
        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeTrue();
        consumer.StoreOffset(new TopicPartitionOffset(Partition0, 5));

        consumer.OnAssignmentLost();
        consumer.EnsurePartitionsAssigned(CancellationToken.None);

        consumerGroup.Commits.ShouldBeEmpty();
    }

    [Fact]
    public async Task Close_ShouldWaitForOffsetsCommittedHandlerOfAutoCommitInProgress()
    {
        FakeInternalMockedConsumerGroup consumerGroup = new() { Assignment = [Partition0] };
        using MockedConfluentConsumer consumer = GetConsumer(consumerGroup, true, autoCommitIntervalMs: 10);
        TaskCompletionSource handlerStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseHandler = new(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.OffsetsCommittedHandler = (_, _) =>
        {
            // Only the first one, or the release would wait for its own handler
            if (handlerStarted.TrySetResult())
                releaseHandler.Task.Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue();
        };
        consumer.EnsurePartitionsAssigned(CancellationToken.None).ShouldBeTrue();
        consumer.StoreOffset(new TopicPartitionOffset(Partition0, 5));
        await handlerStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Task closing = Task.Run(consumer.Close);
        await Task.Delay(100);
        closing.IsCompleted.ShouldBeFalse();

        releaseHandler.SetResult();
        await closing.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static void PushMessages(IInMemoryTopicCollection topics, TopicPartition topicPartition, int count)
    {
        IInMemoryTopic topic = topics.Get(topicPartition.Topic, MockBootstrapServers);

        for (int i = 0; i < count; i++)
        {
            topic.Push(topicPartition.Partition, new Message<byte[]?, byte[]?> { Value = [(byte)i] }, Guid.Empty);
        }
    }

    // Offset 0 committed, offset 1 pending in the returned transaction, offset 2 committed outside the transaction
    private static Guid PushPendingTransaction(IInMemoryTopicCollection topics, TopicPartition topicPartition)
    {
        IInMemoryTopic topic = topics.Get(topicPartition.Topic, MockBootstrapServers);
        Guid transactionalUniqueId = Guid.NewGuid();

        topic.Push(topicPartition.Partition, new Message<byte[]?, byte[]?> { Value = [0] }, Guid.Empty);
        topic.Push(topicPartition.Partition, new Message<byte[]?, byte[]?> { Value = [1] }, transactionalUniqueId);
        topic.Push(topicPartition.Partition, new Message<byte[]?, byte[]?> { Value = [2] }, Guid.Empty);

        return transactionalUniqueId;
    }

    private static IInMemoryTopicCollection GetTopics(IInMemoryPartition partition)
    {
        IInMemoryTopic topic = Substitute.For<IInMemoryTopic>();
        topic.Partitions.Returns([partition]);

        IInMemoryTopicCollection topics = Substitute.For<IInMemoryTopicCollection>();
        topics.Get(Arg.Any<string>(), Arg.Any<ClientConfig>()).Returns(topic);

        return topics;
    }

    private static IEnumerable<TopicPartitionOffset> GetPausedPartitionOffsets(
        IEnumerable<TopicPartition> partitions,
        TaskCompletionSource assignmentCallbackCompleted,
        ManualResetEventSlim resumeAssignmentCompletion)
    {
        assignmentCallbackCompleted.TrySetResult();
        resumeAssignmentCompletion.Wait();

        foreach (TopicPartition partition in partitions)
        {
            yield return new TopicPartitionOffset(partition, Offset.Unset);
        }
    }

    private static MockedConfluentConsumer GetConsumer(
        FakeInternalMockedConsumerGroup consumerGroup,
        bool enableAutoCommit = false,
        GroupProtocol? groupProtocol = null,
        IInMemoryTopicCollection? topics = null,
        int? autoCommitIntervalMs = null,
        MockedKafkaOptions? options = null,
        Action<ConsumerConfig>? configure = null)
    {
        // Without an explicit interval, only the release of the partitions auto-commits, or the outcome would depend on the timing
        options ??= new MockedKafkaOptions
        {
            OverriddenAutoCommitIntervalMs = autoCommitIntervalMs ?? 3_600_000,
            PartitionsAssignmentDelay = TimeSpan.Zero
        };

        ConsumerConfig config = new()
        {
            BootstrapServers = MockBootstrapServers,
            EnableAutoCommit = enableAutoCommit,
            AutoCommitIntervalMs = autoCommitIntervalMs,
            GroupId = "group",
            GroupProtocol = groupProtocol
        };

        configure?.Invoke(config);

        return new MockedConfluentConsumer(
            config,
            topics ?? new InMemoryTopicCollection(options, TimeProvider.System),
            consumerGroup,
            options);
    }

    private sealed class CallbacksRecorder
    {
        public CallbacksRecorder(MockedConfluentConsumer consumer)
        {
            consumer.PartitionsAssignedHandler = (_, partitions) =>
            {
                Log.Add($"assigned {string.Join(',', partitions.Select(partition => partition.Partition.Value))}");

                if (Log.Count == 1)
                    OnFirstAssigned?.Invoke();

                return partitions.Select(partition => new TopicPartitionOffset(partition, Offset.Unset));
            };

            consumer.PartitionsRevokedHandler = (_, partitions) =>
            {
                Log.Add($"revoked {string.Join(',', partitions.Select(partition => partition.Partition.Value))}");
                OnRevoked?.Invoke();

                return partitions;
            };
        }

        public List<string> Log { get; } = [];

        public Action? OnFirstAssigned { get; set; }

        public Action? OnRevoked { get; set; }
    }

    private sealed class FakeInternalMockedConsumerGroup : IInternalMockedConsumerGroup
    {
        private readonly System.Threading.Lock _rebalancingLock = new();

        public string GroupId => "group";

        public string BootstrapServers => "PLAINTEXT://mock";

        public IReadOnlyCollection<TopicPartitionOffset> CommittedOffsets => [];

        public IReadOnlyCollection<TopicPartition> Assignment { get; set; } = [];

        public int AssignmentCompleteCount { get; private set; }

        public List<TopicPartitionOffset> Commits { get; } = [];

        public Dictionary<TopicPartition, TopicPartitionOffset> StoredCommittedOffsets { get; } = [];

        public Exception? NextCommitException { get; set; }

        public Action<IReadOnlyCollection<TopicPartitionOffset>>? CommitCallback { get; set; }

        public Action? AssignCallback { get; set; }

        public Action? LeaveCallback { get; set; }

        public int LeavesCount { get; private set; }

        public Action? GetAssignmentCallback { get; set; }

        public Action? RebalancingCallback { get; set; }

        public TaskCompletionSource RebalancingChecked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool IsRebalancing
        {
            get
            {
                bool isRebalancing;

                lock (_rebalancingLock)
                {
                    isRebalancing = field;
                }

                if (isRebalancing)
                    RebalancingChecked.TrySetResult();

                RebalancingCallback?.Invoke();

                return isRebalancing;
            }

            set
            {
                lock (_rebalancingLock)
                {
                    field = value;
                }
            }
        }

        public bool IsRebalanceScheduled { get; set; }

        public void Rebalance()
        {
        }

        public long GetCommittedOffsetsCount(string topic) => 0;

        public ValueTask WaitUntilAllMessagesAreConsumedAsync(
            IReadOnlyCollection<string> topicNames,
            CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;

        public ValueTask WaitUntilAllMessagesAreCommittedAsync(
            IReadOnlyCollection<string> topicNames,
            CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;

        public void Subscribe(IMockedConfluentConsumer consumer, IEnumerable<string> topics)
        {
        }

        public void Unsubscribe(IMockedConfluentConsumer consumer) => Leave();

        public void Assign(IMockedConfluentConsumer consumer, IEnumerable<TopicPartition> partitions)
        {
            Assignment = [.. partitions];
            AssignCallback?.Invoke();
        }

        public void Unassign(IMockedConfluentConsumer consumer) => Assignment = [];

        public void Remove(IMockedConfluentConsumer consumer) => Leave();

        public void LoseAssignment(TopicPartition topicPartition)
        {
        }

        public void Commit(IEnumerable<TopicPartitionOffset> offsets)
        {
            if (NextCommitException is { } exception)
            {
                NextCommitException = null;
                throw exception;
            }

            List<TopicPartitionOffset> offsetsList = [.. offsets];
            Commits.AddRange(offsetsList);
            CommitCallback?.Invoke(offsetsList);
        }

        public IReadOnlyCollection<TopicPartition> GetAssignment(IMockedConfluentConsumer consumer)
        {
            GetAssignmentCallback?.Invoke();

            return Assignment;
        }

        public TopicPartitionOffset? GetCommittedOffset(TopicPartition topicPartition) =>
            StoredCommittedOffsets.GetValueOrDefault(topicPartition);

        public void NotifyAssignmentComplete(MockedConfluentConsumer consumer) => AssignmentCompleteCount++;

        private void Leave()
        {
            LeavesCount++;

            if (LeavesCount == 1)
                LeaveCallback?.Invoke();
        }
    }
}
