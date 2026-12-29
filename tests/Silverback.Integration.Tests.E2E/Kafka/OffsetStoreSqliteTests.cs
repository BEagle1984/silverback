// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Confluent.Kafka;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Consuming.KafkaOffsetStore;
using Silverback.Messaging.Messages;
using Silverback.Storage;
using Silverback.Tests.Integration.E2E.TestHost;
using Silverback.Tests.Integration.E2E.TestHost.Database;
using Silverback.Tests.Integration.E2E.TestTypes;
using Silverback.Tests.Integration.E2E.TestTypes.Messages;
using Silverback.Util;
using Xunit;

namespace Silverback.Tests.Integration.E2E.Kafka;

[SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Test code")]
public class OffsetStoreSqliteTests : KafkaTests
{
    public OffsetStoreSqliteTests(ITestOutputHelper testOutputHelper)
        : base(testOutputHelper)
    {
    }

    [Fact]
    public async Task OffsetStore_ShouldStoreSubscribedTopicsOffsets()
    {
        using SqliteDatabase database = await SqliteDatabase.StartAsync();

        int received = 0;

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .InitDatabase(storageInitializer => storageInitializer.CreateSqliteKafkaOffsetStoreAsync(database.ConnectionString))
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(3))
                .AddSqliteKafkaOffsetStore())
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .DisableOffsetsCommit()
                    .StoreOffsetsClientSide(offsetStore => offsetStore.UseSqlite(database.ConnectionString))
                    .Consume(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddDelegateSubscriber<TestEventOne>(_ => Interlocked.Increment(ref received))
            .AddIntegrationSpy());

        KafkaConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<KafkaConsumer>().First();
        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);

        for (int i = 0; i < 5; i++)
        {
            await producer.ProduceAsync(new TestEventOne());
        }

        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        received.ShouldBe(5);
        Helper.ConsumerGroups.Count.ShouldBe(1);
        Helper.ConsumerGroups.First().CommittedOffsets.ShouldBeEmpty();

        await consumer.Client.DisconnectAsync();

        // If offsets are properly stored, those will be used to reposition while reconnecting
        await consumer.Client.ConnectAsync();

        for (int i = 0; i < 3; i++)
        {
            await producer.ProduceAsync(new TestEventOne());
        }

        await Helper.WaitUntilAllMessagesAreConsumedAsync();
        received.ShouldBe(8);
    }

    [Fact]
    public async Task OffsetStore_ShouldStoreManuallyAssignedPartitionsOffsets()
    {
        using SqliteDatabase database = await SqliteDatabase.StartAsync();

        int received = 0;

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .InitDatabase(storageInitializer => storageInitializer.CreateSqliteKafkaOffsetStoreAsync(database.ConnectionString))
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(3))
                .AddSqliteKafkaOffsetStore())
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .DisableOffsetsCommit()
                    .StoreOffsetsClientSide(offsetStore => offsetStore.UseSqlite(database.ConnectionString))
                    .Consume(endpoint => endpoint.ConsumeFrom(new TopicPartition("topic1", 1)))))
            .AddDelegateSubscriber<TestEventOne>(_ => Interlocked.Increment(ref received))
            .AddIntegrationSpy());

        KafkaConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<KafkaConsumer>().First();
        IProducer producer = Helper.GetProducerForEndpoint("topic1[1]");

        for (int i = 0; i < 5; i++)
        {
            await producer.ProduceAsync(new TestEventOne());
        }

        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        received.ShouldBe(5);
        Helper.ConsumerGroups.Count.ShouldBe(1);
        Helper.ConsumerGroups.First().CommittedOffsets.ShouldBeEmpty();

        await consumer.Client.DisconnectAsync();

        // If offsets are properly stored, those will be used to reposition while reconnecting
        await consumer.Client.ConnectAsync();

        for (int i = 0; i < 3; i++)
        {
            await producer.ProduceAsync(new TestEventOne());
        }

        await Helper.WaitUntilAllMessagesAreConsumedAsync();
        received.ShouldBe(8);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToModifiedClosure", Justification = "Reviewed")]
    [SuppressMessage("ReSharper", "RedundantAssignment", Justification = "False positive")]
    public async Task OffsetStore_ShouldUseTransaction()
    {
        using SqliteDatabase database = await SqliteDatabase.StartAsync();

        int received = 0;
        bool mustCommit = false;

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .InitDatabase(storageInitializer => storageInitializer.CreateSqliteKafkaOffsetStoreAsync(database.ConnectionString))
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka()
                .AddSqliteKafkaOffsetStore())
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .DisableOffsetsCommit()
                    .StoreOffsetsClientSide(offsetStore => offsetStore.UseSqlite(database.ConnectionString))
                    .Consume(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddDelegateSubscriber<TestEventOne, KafkaOffsetStoreScope>(HandleAsync)
            .AddIntegrationSpy());

        async Task HandleAsync(TestEventOne message, KafkaOffsetStoreScope offsetStoreScope)
        {
            await using SqliteConnection connection = new(database.ConnectionString);
            await connection.OpenAsync();

            await using (DbTransaction transaction = await connection.BeginTransactionAsync())
            {
                offsetStoreScope.EnlistTransaction(transaction);
                Interlocked.Increment(ref received);

                await offsetStoreScope.StoreOffsetsAsync();

                if (mustCommit)
                    await transaction.CommitAsync();
                else
                    await transaction.RollbackAsync();
            }

            await connection.CloseAsync();
        }

        KafkaConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<KafkaConsumer>().First();
        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);

        for (int i = 0; i < 5; i++)
        {
            await producer.ProduceAsync(new TestEventOne());
        }

        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        received.ShouldBe(5);
        Helper.ConsumerGroups.Count.ShouldBe(1);
        Helper.ConsumerGroups.First().CommittedOffsets.ShouldBeEmpty();

        await consumer.Client.DisconnectAsync();

        // The client should reconsume the same messages
        mustCommit = true;
        await consumer.Client.ConnectAsync();

        await AsyncTestingUtil.WaitAsync(() => received >= 10);
        received.ShouldBe(10);

        await consumer.Client.DisconnectAsync();

        // If offsets are properly stored, those will be used to reposition while reconnecting
        await consumer.Client.ConnectAsync();

        for (int i = 0; i < 3; i++)
        {
            await producer.ProduceAsync(new TestEventOne());
        }

        await AsyncTestingUtil.WaitAsync(() => received >= 13);
        received.ShouldBe(13);
    }

    // The offset can be stored only from then on, but the transaction of the subscriber is completed
    [Fact]
    public async Task OffsetStore_ShouldLeaveOffsetToNextMessage_WhenPreviousSequenceIsCommittedAfterSubscriberTransaction()
    {
        using SqliteDatabase database = await SqliteDatabase.StartAsync();
        using CancellationTokenSource endSequence = new();
        TaskCompletionSource sequenceCommitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TestingCollection<long[]> storedOffsets = [];
        TestingCollection<string?> received = [];

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .InitDatabase(storageInitializer => storageInitializer.CreateSqliteKafkaOffsetStoreAsync(database.ConnectionString))
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(1))
                .AddSqliteKafkaOffsetStore())
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .DisableOffsetsCommit()
                    .StoreOffsetsClientSide(offsetStore => offsetStore.UseSqlite(database.ConnectionString))
                    .Consume(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddTransientSequenceReader<TestEventOneSequenceReader>()
            .AddSingletonBrokerBehavior(
                new DelegateConsumerBehavior(
                    BrokerBehaviorsSortIndexes.Consumer.Sequencer - 1,
                    (context, next, cancellationToken) =>
                    {
                        if (context.Envelope is IInboundEnvelope<TestEventOne>)
                            context.TransactionManager.Committed.AddHandler(SignalCommitted);

                        return next(context, cancellationToken);
                    }))
            .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleSequenceAsync)
            .AddDelegateSubscriber<TestEventTwo, KafkaOffsetStoreScope>(HandleMessageAsync));

        ValueTask SignalCommitted(ConsumerPipelineContext context)
        {
            sequenceCommitted.TrySetResult();

            return ValueTask.CompletedTask;
        }

        async Task HandleSequenceAsync(IAsyncEnumerable<TestEventOne> messages)
        {
            try
            {
                await messages.ToListAsync(endSequence.Token);
            }
            catch (OperationCanceledException) when (endSequence.IsCancellationRequested)
            {
                // Doesn't wait for the rest of the sequence
            }
        }

        async Task HandleMessageAsync(TestEventTwo message, KafkaOffsetStoreScope offsetStoreScope)
        {
            await using SqliteConnection connection = new(database.ConnectionString);
            await connection.OpenAsync();
            await using DbTransaction transaction = await connection.BeginTransactionAsync();
            offsetStoreScope.EnlistTransaction(transaction);
            await offsetStoreScope.StoreOffsetsAsync();
            await transaction.CommitAsync();
            storedOffsets.Add(GetStoredOffsets());

            await endSequence.CancelAsync();
            await sequenceCommitted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            received.Add(message.ContentEventTwo);
        }

        long[] GetStoredOffsets()
        {
            KafkaConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<KafkaConsumer>().Single();

            return
            [
                .. Host.ServiceProvider.GetRequiredService<IKafkaOffsetStoreFactory>()
                    .GetStore(consumer.Configuration.ClientSideOffsetStore!, Host.ServiceProvider)
                    .GetStoredOffsets(DefaultGroupId)
                    .Select(offset => offset.Offset.Value)
            ];
        }

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);
        await producer.RawProduceAsync("{}"u8.ToArray(), HeadersHelper.GetHeaders("one", typeof(TestEventOne)));

        // Unlike the other messages, a chunked one doesn't break the sequence
        await producer.RawProduceAsync("{\"ContentEvent"u8.ToArray(), HeadersHelper.GetChunkHeaders("1", 0, 2, typeof(TestEventTwo)));
        await producer.RawProduceAsync("Two\":\"1\"}"u8.ToArray(), HeadersHelper.GetChunkHeaders("1", 1, 2, typeof(TestEventTwo)));
        await AsyncTestingUtil.WaitAsync(() => received.Count == 1);
        await producer.RawProduceAsync("{\"ContentEventTwo\":\"2\"}"u8.ToArray(), HeadersHelper.GetHeaders("2", typeof(TestEventTwo)));
        await AsyncTestingUtil.WaitAsync(() => received.Count == 2);

        received.ShouldBe(["1", "2"]);
        storedOffsets.ShouldBe([[], [3]]);
    }

    [Fact]
    public async Task OffsetStore_ShouldStoreOffsetWithoutTransaction_WhenMessageIsSkipped()
    {
        using SqliteDatabase database = await SqliteDatabase.StartAsync();

        int received = 0;

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .InitDatabase(storageInitializer => storageInitializer.CreateSqliteKafkaOffsetStoreAsync(database.ConnectionString))
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(1))
                .AddSqliteKafkaOffsetStore())
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .DisableOffsetsCommit()
                    .StoreOffsetsClientSide(offsetStore => offsetStore.UseSqlite(database.ConnectionString))
                    .Consume(endpoint => endpoint
                        .ConsumeFrom(DefaultTopicName)
                        .OnError(policy => policy.Skip()))))
            .AddDelegateSubscriber<TestEventOne, KafkaOffsetStoreScope>(HandleAsync)
            .AddIntegrationSpy());

        // The offset is stored in the transaction, which is rolled back by the failure
        async Task HandleAsync(TestEventOne message, KafkaOffsetStoreScope offsetStoreScope)
        {
            await using SqliteConnection connection = new(database.ConnectionString);
            await connection.OpenAsync();
            await using DbTransaction transaction = await connection.BeginTransactionAsync();

            offsetStoreScope.EnlistTransaction(transaction);
            Interlocked.Increment(ref received);

            await offsetStoreScope.StoreOffsetsAsync();

            throw new InvalidOperationException("Skip!");
        }

        KafkaConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<KafkaConsumer>().First();
        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);
        await producer.ProduceAsync(new TestEventOne());
        await producer.ProduceAsync(new TestEventOne());

        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        received.ShouldBe(2);

        await consumer.Client.DisconnectAsync();

        // The offsets of the skipped messages are stored outside the failed transaction
        await consumer.Client.ConnectAsync();
        await Helper.WaitUntilConnectedAsync();

        await producer.ProduceAsync(new TestEventOne());
        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        received.ShouldBe(3);
    }

    [Fact]
    public async Task OffsetStore_ShouldStoreBatchOffsets()
    {
        using SqliteDatabase database = await SqliteDatabase.StartAsync();

        int received = 0;

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .InitDatabase(storageInitializer => storageInitializer.CreateSqliteKafkaOffsetStoreAsync(database.ConnectionString))
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(1))
                .AddSqliteKafkaOffsetStore())
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .DisableOffsetsCommit()
                    .StoreOffsetsClientSide(offsetStore => offsetStore.UseSqlite(database.ConnectionString))
                    .Consume(endpoint => endpoint.ConsumeFrom(DefaultTopicName).EnableBatchProcessing(5))))
            .AddDelegateSubscriber<IEnumerable<TestEventOne>>(batch =>
                batch.ForEach(_ => Interlocked.Increment(ref received)))
            .AddIntegrationSpy());

        KafkaConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<KafkaConsumer>().First();
        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);

        for (int i = 0; i < 5; i++)
        {
            await producer.ProduceAsync(new TestEventOne());
        }

        await AsyncTestingUtil.WaitAsync(() => received >= 5);

        received.ShouldBe(5);
        Helper.ConsumerGroups.Count.ShouldBe(1);
        Helper.ConsumerGroups.First().CommittedOffsets.ShouldBeEmpty();

        await consumer.Client.DisconnectAsync();

        // If offsets are properly stored, those will be used to reposition while reconnecting
        await consumer.Client.ConnectAsync();

        for (int i = 0; i < 3; i++)
        {
            await producer.ProduceAsync(new TestEventOne());
        }

        await AsyncTestingUtil.WaitAsync(() => received >= 8);
        received.ShouldBe(8);
    }

    [Fact]
    public async Task OffsetStore_ShouldOverrideAndStoreSubscribedTopicsOffsets()
    {
        using SqliteDatabase database = await SqliteDatabase.StartAsync();

        int received = 0;

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .InitDatabase(storageInitializer => storageInitializer.CreateSqliteKafkaOffsetStoreAsync(database.ConnectionString))
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(3))
                .AddPostgreSqlKafkaOffsetStore()
                .UseSqliteKafkaOffsetStore(database.ConnectionString))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .DisableOffsetsCommit()
                    .StoreOffsetsClientSide(offsetStore => offsetStore.UsePostgreSql("irrelevant"))
                    .Consume(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddDelegateSubscriber<TestEventOne>(_ => Interlocked.Increment(ref received))
            .AddIntegrationSpy());

        KafkaConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<KafkaConsumer>().First();
        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);

        for (int i = 0; i < 5; i++)
        {
            await producer.ProduceAsync(new TestEventOne());
        }

        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        received.ShouldBe(5);
        Helper.ConsumerGroups.Count.ShouldBe(1);
        Helper.ConsumerGroups.First().CommittedOffsets.ShouldBeEmpty();

        await consumer.Client.DisconnectAsync();

        // If offsets are properly stored, those will be used to reposition while reconnecting
        await consumer.Client.ConnectAsync();

        for (int i = 0; i < 3; i++)
        {
            await producer.ProduceAsync(new TestEventOne());
        }

        await Helper.WaitUntilAllMessagesAreConsumedAsync();
        received.ShouldBe(8);
    }
}
