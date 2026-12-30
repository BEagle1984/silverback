// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Confluent.Kafka;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using Silverback.Messaging.Consuming.KafkaOffsetStore;
using Silverback.Storage;
using Silverback.Tests.Integration.E2E.TestHost;
using Silverback.Tests.Integration.E2E.TestHost.Database;
using Silverback.Tests.Integration.E2E.TestTypes.Logging;
using Silverback.Tests.Integration.E2E.TestTypes.Messages;
using Xunit;

namespace Silverback.Tests.Integration.E2E.Kafka;

public class OffsetStoreSeekTests : OffsetStoreTestsBase
{
    private bool _mustBlock;

    public OffsetStoreSeekTests(ITestOutputHelper testOutputHelper, PostgresContainerFixture postgresContainerFixture)
        : base(testOutputHelper, postgresContainerFixture)
    {
    }

    [Theory]
    [InlineData(Memory, false)]
    [InlineData(Memory, true)]
    [InlineData(Sqlite, false)]
    [InlineData(Sqlite, true)]
    [InlineData(EntityFramework, false)]
    [InlineData(EntityFramework, true)]
    [InlineData(PostgreSql, false, Traits = ["Dependency", "Docker"])]
    [InlineData(PostgreSql, true, Traits = ["Dependency", "Docker"])]
    public async Task OffsetStore_ShouldStartAfterNewStoredOffset_WhenReconnectingAfterSeekingBack(string store, bool isStoredBySubscriber)
    {
        TaskCompletionSource blocked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await RunConsumerAsync(
            store,
            builder => builder.AddDelegateSubscriber<TestEventOne, KafkaOffsetStoreScope, CancellationToken>(HandleMessageAsync));

        async Task HandleMessageAsync(TestEventOne message, KafkaOffsetStoreScope offsetStoreScope, CancellationToken cancellationToken)
        {
            Received.Add(message.ContentEventOne!);

            // Processed again after reconnecting
            if (_mustBlock && message.ContentEventOne == "2")
            {
                blocked.TrySetResult();
                await Task.Delay(Timeout, cancellationToken);
            }

            if (isStoredBySubscriber)
                await offsetStoreScope.StoreOffsetsAsync();
        }

        await ProduceAsync("0", "1", "2", "3", "4");
        await WaitUntilStoredAsync(4);
        StoredOffsets.ShouldBe([4]);

        _mustBlock = true;
        Consumer.Seek(new TopicPartitionOffset(DefaultTopicName, 0, 1));
        await blocked.Task.WaitAsync(Timeout);
        StoredOffsets.ShouldBe([1]);

        await Consumer.Client.DisconnectAsync();
        StoredOffsets.ShouldBe([1]);

        _mustBlock = false;
        await Consumer.Client.ConnectAsync();
        await WaitUntilStoredAsync(4);

        StoredOffsets.ShouldBe([4]);
        Received.ShouldBe(["0", "1", "2", "3", "4", "1", "2", "2", "3", "4"]);
    }

    // The store is rolled back: the next one still has to replace the greater offset
    [Theory]
    [InlineData(Sqlite)]
    [InlineData(EntityFramework)]
    [InlineData(PostgreSql, Traits = ["Dependency", "Docker"])]
    public async Task OffsetStore_ShouldReplaceStoredOffset_WhenStoreAfterSeekingBackIsRolledBack(string store)
    {
        TaskCompletionSource blocked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts = 0;

        await RunConsumerAsync(
            store,
            builder => builder.AddDelegateSubscriber<TestEventOne, KafkaOffsetStoreScope, CancellationToken>(HandleMessageAsync),
            endpoint => endpoint.OnError(policy => policy.Retry(1)));

        async Task HandleMessageAsync(TestEventOne message, KafkaOffsetStoreScope offsetStoreScope, CancellationToken cancellationToken)
        {
            Received.Add(message.ContentEventOne!);
            bool isSought = Received.Count > 3;

            if (isSought && message.ContentEventOne == "1")
            {
                blocked.TrySetResult();
                await Task.Delay(Timeout, cancellationToken);
            }

            await using DbConnection connection = await OpenConnectionAsync();
            await using DbTransaction transaction = await connection.BeginTransactionAsync(CancellationToken.None);
            await using IStorageTransaction storageTransaction = offsetStoreScope.EnlistTransaction(transaction);
            await offsetStoreScope.StoreOffsetsAsync();

            if (isSought && Interlocked.Increment(ref attempts) == 1)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                throw new InvalidOperationException("Retry!");
            }

            await transaction.CommitAsync(CancellationToken.None);
        }

        await ProduceAsync("0", "1", "2");
        await WaitUntilStoredAsync(2);

        Consumer.Seek(new TopicPartitionOffset(DefaultTopicName, 0, 0));
        await blocked.Task.WaitAsync(Timeout);

        StoredOffsets.ShouldBe([0]);
        Received.ShouldBe(["0", "1", "2", "0", "0", "1"]);
    }

    [Fact]
    public async Task OffsetStore_ShouldStartAfterNewStoredOffset_WhenPartitionIsRevokedWhileProcessingSoughtMessage()
    {
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        LogEventsCollector logEventsCollector = new();

        await RunConsumerAsync(
            Memory,
            builder =>
            {
                builder.Services.AddLogging(logging => logging.AddProvider(logEventsCollector));
                builder.AddDelegateSubscriber<TestEventOne, KafkaOffsetStoreScope>(HandleMessageAsync);
            });

        async Task HandleMessageAsync(TestEventOne message, KafkaOffsetStoreScope offsetStoreScope)
        {
            Received.Add(message.ContentEventOne!);

            if (Received.Count == 4)
            {
                started.TrySetResult();
                await release.Task.WaitAsync(Timeout);
            }

            await offsetStoreScope.StoreOffsetsAsync();
        }

        await ProduceAsync("0", "1", "2");
        await WaitUntilStoredAsync(2);

        Consumer.Seek(new TopicPartitionOffset(DefaultTopicName, 0, 0));
        await started.Task.WaitAsync(Timeout);
        int channelStopsCount = logEventsCollector.CountChannelStoppings();
        DefaultConsumerGroup.Rebalance();
        await AsyncTestingUtil.WaitAsync(() => logEventsCollector.CountChannelStoppings() > channelStopsCount, Timeout);
        release.SetResult();
        await AsyncTestingUtil.WaitAsync(() => Received.Count == 6 && StoredOffsets.Single() == 2, Timeout);

        // The message being processed isn't consumed again, unlike the ones after it
        Received.ShouldBe(["0", "1", "2", "0", "1", "2"]);
        StoredOffsets.ShouldBe([2]);
    }

    [Fact]
    public async Task OffsetStore_ShouldRefuseStoreOfSubscriber_WhenItsProcessingHasEnded()
    {
        TaskCompletionSource<KafkaOffsetStoreScope> firstScope = new(TaskCreationOptions.RunContinuationsAsynchronously);

        await RunConsumerAsync(
            Memory,
            builder => builder.AddDelegateSubscriber<TestEventOne, KafkaOffsetStoreScope>(HandleMessage));

        void HandleMessage(TestEventOne message, KafkaOffsetStoreScope offsetStoreScope)
        {
            Received.Add(message.ContentEventOne!);
            firstScope.TrySetResult(offsetStoreScope);
        }

        await ProduceAsync("0", "1", "2");
        await WaitUntilStoredAsync(2);

        await Consumer.Client.ReconnectAsync();
        await Helper.WaitUntilConnectedAsync();
        KafkaOffsetStoreScope endedScope = await firstScope.Task.WaitAsync(Timeout);

        await Should.ThrowAsync<InvalidOperationException>(endedScope.StoreOffsetsAsync);
        StoredOffsets.ShouldBe([2]);
    }
}
