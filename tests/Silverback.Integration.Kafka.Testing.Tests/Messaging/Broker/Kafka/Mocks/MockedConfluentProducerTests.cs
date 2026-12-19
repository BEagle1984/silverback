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

public class MockedConfluentProducerTests
{
    private const string BootstrapServers = "PLAINTEXT://mock";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static readonly Dictionary<string, Action<MockedConfluentProducer>> UnsupportedMemberCalls = new()
    {
        ["Handle"] = producer => _ = producer.Handle,
        ["AddBrokers"] = producer => producer.AddBrokers("broker"),
        ["Produce(string)"] = producer => producer.Produce("topic", new Message<byte[]?, byte[]?>()),
        ["Poll"] = producer => producer.Poll(TimeSpan.Zero),
        ["SetSaslCredentials"] = producer => producer.SetSaslCredentials("user", "password")
    };

    private readonly InMemoryTopicCollection _topics = new(new MockedKafkaOptions { DefaultPartitionsCount = 3 }, TimeProvider.System);

    private readonly InMemoryTransactionManager _transactionManager;

    public MockedConfluentProducerTests()
    {
        _transactionManager = new InMemoryTransactionManager(_topics);
    }

    public static TheoryData<string> UnsupportedMembers => [.. UnsupportedMemberCalls.Keys];

    [Theory]
    [InlineData("my-client", "my-client.")]
    [InlineData(null, "mocked.")]
    public void Name_ShouldBeUniqueAndPrefixedWithClientId(string? clientId, string expectedPrefix)
    {
        using MockedConfluentProducer producer1 = CreateProducer(clientId: clientId);
        using MockedConfluentProducer producer2 = CreateProducer(clientId: clientId);

        producer1.Name.ShouldStartWith(expectedPrefix);
        producer1.Name.Length.ShouldBe(expectedPrefix.Length + 32);
        producer2.Name.ShouldStartWith(expectedPrefix);
        producer2.Name.ShouldNotBe(producer1.Name);
    }

    [Theory]
    [MemberData(nameof(UnsupportedMembers))]
    public void UnsupportedMember_ShouldThrow(string member)
    {
        using MockedConfluentProducer producer = CreateProducer();

        Should.Throw<NotSupportedException>(() => UnsupportedMemberCalls[member].Invoke(producer));
    }

    [Fact]
    public async Task ProduceAsync_ShouldReturnDeliveryResultAndStoreMessage()
    {
        using MockedConfluentProducer producer = CreateProducer();
        Message<byte[]?, byte[]?> message = new() { Value = [42] };

        DeliveryResult<byte[]?, byte[]?> result = await producer.ProduceAsync("topic", message);

        result.Message.ShouldBeSameAs(message);
        result.Topic.ShouldBe("topic");
        result.Partition.Value.ShouldBe(0);
        result.Offset.Value.ShouldBe(0);
        result.Status.ShouldBe(PersistenceStatus.Persisted);
        result.Timestamp.ShouldNotBe(Timestamp.Default);
        result.Timestamp.ShouldBe(message.Timestamp);
        _topics.Get("topic", BootstrapServers).GetAllMessages().ShouldHaveSingleItem().Value.ShouldBe([42]);
    }

    [Fact]
    public async Task ProduceAsync_ShouldRoundRobinPartitionsPerTopic_WhenKeyIsNull()
    {
        using MockedConfluentProducer producer = CreateProducer();
        List<TopicPartitionOffset> results = [];

        for (int i = 0; i < 4; i++)
        {
            results.Add((await producer.ProduceAsync("topic1", new Message<byte[]?, byte[]?> { Value = [1] })).TopicPartitionOffset);
        }

        results.Add((await producer.ProduceAsync("topic2", new Message<byte[]?, byte[]?> { Value = [1] })).TopicPartitionOffset);

        results.ShouldBe(
        [
            new TopicPartitionOffset("topic1", 0, 0),
            new TopicPartitionOffset("topic1", 1, 0),
            new TopicPartitionOffset("topic1", 2, 0),
            new TopicPartitionOffset("topic1", 0, 1),
            new TopicPartitionOffset("topic2", 0, 0)
        ]);
    }

    [Fact]
    public async Task ProduceAsync_ShouldRoundRobinPartitions_WhenKeyIsEmpty()
    {
        using MockedConfluentProducer producer = CreateProducer();
        List<TopicPartitionOffset> results = [];

        for (int i = 0; i < 2; i++)
        {
            results.Add((await producer.ProduceAsync("topic", new Message<byte[]?, byte[]?> { Key = [], Value = [1] })).TopicPartitionOffset);
        }

        results.ShouldBe([new TopicPartitionOffset("topic", 0, 0), new TopicPartitionOffset("topic", 1, 0)]);
    }

    [Theory]
    [InlineData(new byte[] { 4 }, 1)]
    [InlineData(new byte[] { 1, 5 }, 2)]
    [InlineData(new byte[] { 5, 3 }, 0)]
    public async Task ProduceAsync_ShouldSelectPartitionFromKey(byte[] key, int expectedPartition)
    {
        using MockedConfluentProducer producer = CreateProducer();

        DeliveryResult<byte[]?, byte[]?> result1 = await producer.ProduceAsync("topic", new Message<byte[]?, byte[]?> { Key = key });
        DeliveryResult<byte[]?, byte[]?> result2 = await producer.ProduceAsync("topic", new Message<byte[]?, byte[]?> { Key = key });

        result1.Partition.Value.ShouldBe(expectedPartition);
        result2.Partition.Value.ShouldBe(expectedPartition);
        result2.Offset.Value.ShouldBe(1);
    }

    [Fact]
    public async Task ProduceAsync_ShouldProduceToSpecifiedPartition()
    {
        using MockedConfluentProducer producer = CreateProducer();

        DeliveryResult<byte[]?, byte[]?> result = await producer.ProduceAsync(
            new TopicPartition("topic", 2),
            new Message<byte[]?, byte[]?> { Key = [0] });

        result.Partition.Value.ShouldBe(2);
        _topics.Get("topic", BootstrapServers).Partitions[2].TotalMessagesCount.ShouldBe(1);
    }

    [Fact]
    public async Task ProduceAsync_ShouldThrow_WhenDisposed()
    {
        MockedConfluentProducer producer = CreateProducer();
        producer.Dispose();

        await Should.ThrowAsync<ObjectDisposedException>(() => producer.ProduceAsync("topic", new Message<byte[]?, byte[]?>()));
        _topics.Count.ShouldBe(0);
    }

    [Fact]
    public async Task Produce_ShouldInvokeDeliveryHandlerAndStoreMessage()
    {
        using MockedConfluentProducer producer = CreateProducer();
        Message<byte[]?, byte[]?> message = new() { Value = [42] };
        TaskCompletionSource<DeliveryReport<byte[]?, byte[]?>> reportReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);

        producer.Produce(new TopicPartition("topic", 1), message, report => reportReceived.SetResult(report));

        DeliveryReport<byte[]?, byte[]?> deliveryReport = await reportReceived.Task.WaitAsync(Timeout);
        deliveryReport.Message.ShouldBeSameAs(message);
        deliveryReport.Error.Code.ShouldBe(ErrorCode.NoError);
        deliveryReport.Topic.ShouldBe("topic");
        deliveryReport.Partition.Value.ShouldBe(1);
        deliveryReport.Offset.Value.ShouldBe(0);
        deliveryReport.Timestamp.ShouldBe(message.Timestamp);
        deliveryReport.Status.ShouldBe(PersistenceStatus.Persisted);
        _topics.Get("topic", BootstrapServers).Partitions[1].GetAllMessages().ShouldHaveSingleItem().Value.ShouldBe([42]);
    }

    [Fact]
    public void Produce_ShouldStoreMessage_WhenDeliveryHandlerIsNull()
    {
        using MockedConfluentProducer producer = CreateProducer();

        producer.Produce(new TopicPartition("topic", Partition.Any), new Message<byte[]?, byte[]?> { Value = [42] });

        _topics.Get("topic", BootstrapServers).GetAllMessages().ShouldHaveSingleItem().Value.ShouldBe([42]);
    }

    [Fact]
    public async Task Produce_ShouldNotFlowExecutionContextToDeliveryHandler()
    {
        using MockedConfluentProducer producer = CreateProducer();
        AsyncLocal<string?> asyncLocal = new() { Value = "caller" };
        TaskCompletionSource<string?> handlerValue = new(TaskCreationOptions.RunContinuationsAsynchronously);

        producer.Produce(new TopicPartition("topic", 0), new Message<byte[]?, byte[]?>(), _ => handlerValue.SetResult(asyncLocal.Value));

        (await handlerValue.Task.WaitAsync(Timeout)).ShouldBeNull();
        asyncLocal.Value.ShouldBe("caller");
    }

    [Fact]
    public void Produce_ShouldInvokeDeliveryHandlerWithError_WhenMessageCannotBeStored()
    {
        using MockedConfluentProducer producer = CreateProducer();
        Message<byte[]?, byte[]?> message = new() { Value = [42] };
        List<DeliveryReport<byte[]?, byte[]?>> reports = [];

        // The topic has 3 partitions only
        producer.Produce(new TopicPartition("topic", 5), message, reports.Add);

        DeliveryReport<byte[]?, byte[]?> deliveryReport = reports.ShouldHaveSingleItem();
        deliveryReport.Message.ShouldBeSameAs(message);
        deliveryReport.Error.Code.ShouldBe(ErrorCode.Unknown);
        deliveryReport.Error.IsFatal.ShouldBeFalse();
        deliveryReport.Error.Reason.ShouldContain(nameof(ArgumentOutOfRangeException));
        deliveryReport.Topic.ShouldBe("topic");
        deliveryReport.Status.ShouldBe(PersistenceStatus.NotPersisted);
        _topics.Get("topic", BootstrapServers).MessagesCount.ShouldBe(0);
    }

    [Fact]
    public void Produce_ShouldNotThrow_WhenMessageCannotBeStoredAndDeliveryHandlerIsNull()
    {
        using MockedConfluentProducer producer = CreateProducer();

        Should.NotThrow(() => producer.Produce(new TopicPartition("topic", 5), new Message<byte[]?, byte[]?>()));
        _topics.Get("topic", BootstrapServers).MessagesCount.ShouldBe(0);
    }

    [Fact]
    public void Produce_ShouldThrow_WhenDisposed()
    {
        MockedConfluentProducer producer = CreateProducer();
        List<DeliveryReport<byte[]?, byte[]?>> reports = [];
        producer.Dispose();

        Should.Throw<ObjectDisposedException>(() => producer.Produce(new TopicPartition("topic", 0), new Message<byte[]?, byte[]?>(), reports.Add));
        reports.ShouldBeEmpty();
        _topics.Count.ShouldBe(0);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The action is invoked before the producer is disposed")]
    public void Produce_ShouldThrow_WhenDeliveryHandlerIsSpecifiedAndDeliveryReportsAreDisabled()
    {
        InMemoryTopicCollection topics = new(new MockedKafkaOptions(), TimeProvider.System);
        using MockedConfluentProducer producer = new(
            new ProducerConfig
            {
                BootstrapServers = "PLAINTEXT://mock",
                EnableDeliveryReports = false
            },
            topics,
            new InMemoryTransactionManager(topics));

        Action act = () => producer.Produce(new TopicPartition("topic", Partition.Any), new Message<byte[]?, byte[]?>(), _ => { });

        act.ShouldThrow<InvalidOperationException>();
        topics.Get("topic", "PLAINTEXT://mock").GetAllMessages().ShouldBeEmpty();
    }

    [Fact]
    public void Produce_ShouldProduce_WhenNoDeliveryHandlerIsSpecifiedAndDeliveryReportsAreDisabled()
    {
        InMemoryTopicCollection topics = new(new MockedKafkaOptions(), TimeProvider.System);
        using MockedConfluentProducer producer = new(
            new ProducerConfig
            {
                BootstrapServers = "PLAINTEXT://mock",
                EnableDeliveryReports = false
            },
            topics,
            new InMemoryTransactionManager(topics));

        producer.Produce(new TopicPartition("topic", Partition.Any), new Message<byte[]?, byte[]?>());

        topics.Get("topic", "PLAINTEXT://mock").GetAllMessages().ShouldHaveSingleItem();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Flush_ShouldWaitForDeliveryReports(bool withTimeout)
    {
        using MockedConfluentProducer producer = CreateProducer();
        ConcurrentQueue<DeliveryReport<byte[]?, byte[]?>> reports = [];
        using CancellationTokenSource cancellationTokenSource = new(Timeout);

        for (int i = 0; i < 3; i++)
        {
            producer.Produce(new TopicPartition("topic", 0), new Message<byte[]?, byte[]?> { Value = [(byte)i] }, reports.Enqueue);
        }

        if (withTimeout)
            producer.Flush(Timeout).ShouldBe(0);
        else
            producer.Flush(cancellationTokenSource.Token);

        reports.Select(report => report.Offset.Value).ShouldBe([0, 1, 2], ignoreOrder: true);
    }

    [Fact]
    public void Flush_ShouldThrow_WhenTimeoutExceedsInt32MaxValueMilliseconds()
    {
        using MockedConfluentProducer producer = CreateProducer();

        Should.Throw<OverflowException>(() => producer.Flush(TimeSpan.FromMilliseconds(int.MaxValue + 1L)));
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The handler is flushed before the disposal")]
    public void Flush_ShouldReturnPendingDeliveriesCount_WhenTimeoutElapses()
    {
        using MockedConfluentProducer producer = CreateProducer();
        using ManualResetEventSlim releaseHandler = new();
        producer.Produce(new TopicPartition("topic", 0), new Message<byte[]?, byte[]?>(), _ => releaseHandler.Wait(Timeout));

        int pendingDeliveries = producer.Flush(TimeSpan.FromMilliseconds(50));
        releaseHandler.Set();

        pendingDeliveries.ShouldBe(1);
        producer.Flush(Timeout).ShouldBe(0);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The handler is flushed before the disposal")]
    public void Flush_ShouldThrow_WhenCanceled()
    {
        using MockedConfluentProducer producer = CreateProducer();
        using ManualResetEventSlim releaseHandler = new();
        producer.Produce(new TopicPartition("topic", 0), new Message<byte[]?, byte[]?>(), _ => releaseHandler.Wait(Timeout));
        using CancellationTokenSource cancellationTokenSource = new(TimeSpan.FromMilliseconds(50));

        try
        {
            Should.Throw<OperationCanceledException>(() => producer.Flush(cancellationTokenSource.Token));
        }
        finally
        {
            releaseHandler.Set();
            producer.Flush(Timeout);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void InitTransactions_ShouldThrow_WhenTransactionalIdIsNotSet(string? transactionalId)
    {
        using MockedConfluentProducer producer = CreateProducer(transactionalId);

        Should.Throw<InvalidOperationException>(() => producer.InitTransactions(Timeout))
            .Message.ShouldBe("Cannot initialize transactions without a transactional id.");
    }

    [Fact]
    public void InitTransactions_ShouldThrow_WhenAlreadyInitialized()
    {
        using MockedConfluentProducer producer = CreateProducer("transactional-id");
        producer.InitTransactions(Timeout);

        Should.Throw<InvalidOperationException>(() => producer.InitTransactions(Timeout))
            .Message.ShouldBe("Transactions have been already initialized.");
    }

    [Fact]
    public void BeginTransaction_ShouldThrow_WhenTransactionsNotInitialized()
    {
        using MockedConfluentProducer producer = CreateProducer("transactional-id");

        Should.Throw<InvalidOperationException>(producer.BeginTransaction)
            .Message.ShouldBe("Transactions have not been initialized.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CommitTransaction_ShouldMakeMessagesVisible(bool withTimeout)
    {
        using MockedConfluentProducer producer = CreateProducer("transactional-id");
        producer.InitTransactions(Timeout);
        producer.BeginTransaction();
        await producer.ProduceAsync("topic", new Message<byte[]?, byte[]?> { Value = [1] });
        producer.Produce(new TopicPartition("topic", 0), new Message<byte[]?, byte[]?> { Value = [2] });
        IInMemoryTopic topic = _topics.Get("topic", BootstrapServers);

        topic.MessagesCount.ShouldBe(0);

        if (withTimeout)
            producer.CommitTransaction(Timeout);
        else
            producer.CommitTransaction();

        topic.GetAllMessages().Select(message => message.Value?[0]).ShouldBe([(byte)1, (byte)2], ignoreOrder: true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AbortTransaction_ShouldDiscardMessages(bool withTimeout)
    {
        using MockedConfluentProducer producer = CreateProducer("transactional-id");
        producer.InitTransactions(Timeout);
        producer.BeginTransaction();
        await producer.ProduceAsync("topic", new Message<byte[]?, byte[]?> { Value = [1] });

        if (withTimeout)
            producer.AbortTransaction(Timeout);
        else
            producer.AbortTransaction();

        producer.BeginTransaction();
        await producer.ProduceAsync("topic", new Message<byte[]?, byte[]?> { Value = [2] });
        producer.CommitTransaction();

        _topics.Get("topic", BootstrapServers).GetAllMessages().ShouldHaveSingleItem().Value.ShouldBe([2]);
    }

    [Theory]
    [InlineData("not initialized")]
    [InlineData("not begun")]
    [InlineData("committed")]
    [InlineData("aborted")]
    public async Task ProduceAsync_ShouldThrow_WhenTransactionalProducerIsNotInTransaction(string transactionState)
    {
        using MockedConfluentProducer producer = CreateProducer("transactional-id");
        SetTransactionState(producer, transactionState);

        ProduceException<byte[]?, byte[]?> exception = await Should.ThrowAsync<ProduceException<byte[]?, byte[]?>>(() =>
            producer.ProduceAsync("topic", new Message<byte[]?, byte[]?> { Value = [1] }));

        exception.Error.Code.ShouldBe(ErrorCode.Local_State);
        exception.DeliveryResult.Status.ShouldBe(PersistenceStatus.NotPersisted);
        _topics.Count.ShouldBe(0);
    }

    [Theory]
    [InlineData("not initialized")]
    [InlineData("not begun")]
    [InlineData("committed")]
    [InlineData("aborted")]
    public void Produce_ShouldThrow_WhenTransactionalProducerIsNotInTransaction(string transactionState)
    {
        using MockedConfluentProducer producer = CreateProducer("transactional-id");
        List<DeliveryReport<byte[]?, byte[]?>> reports = [];
        SetTransactionState(producer, transactionState);

        ProduceException<byte[]?, byte[]?> exception = Should.Throw<ProduceException<byte[]?, byte[]?>>(() =>
            producer.Produce(new TopicPartition("topic", 0), new Message<byte[]?, byte[]?> { Value = [1] }, reports.Add));

        exception.Error.Code.ShouldBe(ErrorCode.Local_State);
        reports.ShouldBeEmpty();
        _topics.Count.ShouldBe(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CommitTransaction_ShouldWaitForDeliveryReports(bool withTimeout)
    {
        using MockedConfluentProducer producer = CreateProducer("transactional-id");
        ConcurrentQueue<DeliveryReport<byte[]?, byte[]?>> reports = [];
        producer.InitTransactions(Timeout);
        producer.BeginTransaction();

        for (int i = 0; i < 3; i++)
        {
            producer.Produce(new TopicPartition("topic", 0), new Message<byte[]?, byte[]?> { Value = [(byte)i] }, reports.Enqueue);
        }

        if (withTimeout)
            producer.CommitTransaction(Timeout);
        else
            producer.CommitTransaction();

        reports.Select(report => report.Offset.Value).ShouldBe([0, 1, 2], ignoreOrder: true);
        _topics.Get("topic", BootstrapServers).MessagesCount.ShouldBe(3);
    }

    [Fact]
    public void CommitTransaction_ShouldThrowWithoutCommitting_WhenTimeoutExceedsInt32MaxValueMilliseconds()
    {
        using MockedConfluentProducer producer = CreateProducer("transactional-id");
        producer.InitTransactions(Timeout);
        producer.BeginTransaction();
        producer.Produce(new TopicPartition("topic", 0), new Message<byte[]?, byte[]?>());

        Should.Throw<OverflowException>(() => producer.CommitTransaction(TimeSpan.MaxValue));

        _topics.Get("topic", BootstrapServers).MessagesCount.ShouldBe(0);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The handler is flushed before the disposal")]
    public void CommitTransaction_ShouldThrowWithoutCommitting_WhenDeliveryReportsArePendingAfterTimeout()
    {
        using MockedConfluentProducer producer = CreateProducer("transactional-id");
        using ManualResetEventSlim releaseHandler = new();
        producer.InitTransactions(Timeout);
        producer.BeginTransaction();
        producer.Produce(new TopicPartition("topic", 0), new Message<byte[]?, byte[]?>(), _ => releaseHandler.Wait(Timeout));

        KafkaRetriableException exception = Should.Throw<KafkaRetriableException>(() => producer.CommitTransaction(TimeSpan.FromMilliseconds(50)));
        int messagesCountAfterTimeout = _topics.Get("topic", BootstrapServers).MessagesCount;
        releaseHandler.Set();
        producer.CommitTransaction(Timeout);

        exception.Error.Code.ShouldBe(ErrorCode.Local_TimedOut);
        messagesCountAfterTimeout.ShouldBe(0);
        _topics.Get("topic", BootstrapServers).MessagesCount.ShouldBe(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AbortTransaction_ShouldWaitForPurgedDeliveryReports(bool withTimeout)
    {
        using MockedConfluentProducer producer = CreateProducer("transactional-id", waitDeliveryDelay: HoldDelivery);
        ConcurrentQueue<DeliveryReport<byte[]?, byte[]?>> reports = [];
        producer.InitTransactions(Timeout);
        producer.BeginTransaction();

        for (int i = 0; i < 3; i++)
        {
            producer.Produce(new TopicPartition("topic", 0), new Message<byte[]?, byte[]?> { Value = [(byte)i] }, reports.Enqueue);
        }

        if (withTimeout)
            producer.AbortTransaction(Timeout);
        else
            producer.AbortTransaction();

        reports.Count.ShouldBe(3);
        reports.ShouldAllBe(report => report.Error.Code == ErrorCode.Local_PurgeInflight);
        reports.ShouldAllBe(report => report.Status == PersistenceStatus.PossiblyPersisted);
        _topics.Get("topic", BootstrapServers).MessagesCount.ShouldBe(0);
    }

    [Fact]
    public void AbortTransaction_ShouldThrowWithoutAborting_WhenTimeoutExceedsInt32MaxValueMilliseconds()
    {
        using MockedConfluentProducer producer = CreateProducer("transactional-id");
        ConcurrentQueue<DeliveryReport<byte[]?, byte[]?>> reports = [];
        producer.InitTransactions(Timeout);
        producer.BeginTransaction();
        producer.Produce(new TopicPartition("topic", 0), new Message<byte[]?, byte[]?>(), reports.Enqueue);

        Should.Throw<OverflowException>(() => producer.AbortTransaction(TimeSpan.MaxValue));
        producer.CommitTransaction(Timeout);

        reports.ShouldHaveSingleItem().Error.Code.ShouldBe(ErrorCode.NoError);
        _topics.Get("topic", BootstrapServers).MessagesCount.ShouldBe(1);
    }

    [Fact]
    public void AbortTransaction_ShouldNotPurgeDeliveriesOfNextTransaction()
    {
        using MockedConfluentProducer producer = CreateProducer("transactional-id");
        ConcurrentQueue<DeliveryReport<byte[]?, byte[]?>> reports = [];
        producer.InitTransactions(Timeout);
        producer.BeginTransaction();
        producer.AbortTransaction(Timeout);
        producer.BeginTransaction();

        producer.Produce(new TopicPartition("topic", 0), new Message<byte[]?, byte[]?> { Value = [1] }, reports.Enqueue);
        producer.CommitTransaction(Timeout);

        reports.ShouldHaveSingleItem().Error.Code.ShouldBe(ErrorCode.NoError);
        _topics.Get("topic", BootstrapServers).MessagesCount.ShouldBe(1);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The handler is flushed before the disposal")]
    public void AbortTransaction_ShouldThrowWithoutAborting_WhenDeliveryReportsArePendingAfterTimeout()
    {
        using MockedConfluentProducer producer = CreateProducer("transactional-id");
        using ManualResetEventSlim releaseHandler = new();
        producer.InitTransactions(Timeout);
        producer.BeginTransaction();
        producer.Produce(new TopicPartition("topic", 0), new Message<byte[]?, byte[]?>(), _ => releaseHandler.Wait(Timeout));

        KafkaRetriableException exception = Should.Throw<KafkaRetriableException>(() => producer.AbortTransaction(TimeSpan.FromMilliseconds(50)));
        releaseHandler.Set();

        exception.Error.Code.ShouldBe(ErrorCode.Local_TimedOut);
        Should.NotThrow(() => producer.AbortTransaction(Timeout));
        _topics.Get("topic", BootstrapServers).MessagesCount.ShouldBe(0);
    }

    [Fact]
    public void SendOffsetsToTransaction_ShouldCommitOffsetsWithTransaction()
    {
        using MockedConsumerGroup consumerGroup = new("group", BootstrapServers, _topics);
        using MockedConfluentProducer producer = CreateProducer("transactional-id");
        TopicPartitionOffset offset = new("topic", 1, 42);
        producer.InitTransactions(Timeout);
        producer.BeginTransaction();

        producer.SendOffsetsToTransaction([offset], new MockedConsumerGroupMetadata(consumerGroup), Timeout);

        consumerGroup.CommittedOffsets.ShouldBeEmpty();

        producer.CommitTransaction();

        consumerGroup.CommittedOffsets.ShouldBe([offset]);
    }

    private static void SetTransactionState(MockedConfluentProducer producer, string transactionState)
    {
        if (transactionState == "not initialized")
            return;

        producer.InitTransactions(Timeout);

        if (transactionState == "not begun")
            return;

        producer.BeginTransaction();

        if (transactionState == "committed")
            producer.CommitTransaction();
        else
            producer.AbortTransaction();
    }

    // Only the purge of an aborted transaction completes the delivery
    private static Task HoldDelivery() => Task.Delay(System.Threading.Timeout.Infinite);

    private MockedConfluentProducer CreateProducer(
        string? transactionalId = null,
        string? clientId = null,
        Func<Task>? waitDeliveryDelay = null) =>
        new(
            new ProducerConfig
            {
                BootstrapServers = BootstrapServers,
                ClientId = clientId,
                TransactionalId = transactionalId
            },
            _topics,
            _transactionManager,
            waitDeliveryDelay ?? (() => Task.Delay(10)));
}
