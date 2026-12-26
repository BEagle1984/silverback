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
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Configuration.Kafka;
using Silverback.Tests.Integration.E2E.TestHost;
using Silverback.Tests.Integration.E2E.TestTypes.Messages;
using Xunit;

namespace Silverback.Tests.Integration.E2E.Kafka;

public partial class SeekAndPauseTests : KafkaTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly ConcurrentQueue<string> _received = new();

    private readonly TaskCompletionSource _processingStarted = NewSignal();

    private readonly TaskCompletionSource _releaseProcessing = NewSignal();

    public SeekAndPauseTests(ITestOutputHelper testOutputHelper)
        : base(testOutputHelper)
    {
    }

    private KafkaConsumer Consumer =>
        Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<KafkaConsumer>().Single();

    private long CommittedOffsetsCount => DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName);

    [Theory]
    [InlineData(1, "complete")]
    [InlineData(1, "cancel")]
    [InlineData(1, "fail")]
    [InlineData(5, "complete")]
    [InlineData(5, "cancel")]
    [InlineData(5, "fail")]
    public async Task Seek_ShouldDeliverSoughtMessageNext_WhenCalledWhileProcessing(int soughtOffset, string outcome)
    {
        await RunAsync<TestEventOne>(
            HandleAsync,
            configureEndpoint: endpoint => endpoint.OnError(policy => policy.Retry(5)));

        async Task HandleAsync(TestEventOne message, CancellationToken cancellationToken)
        {
            _received.Enqueue(message.ContentEventOne!);

            if (message.ContentEventOne != "3" || !_processingStarted.TrySetResult())
                return;

            await _releaseProcessing.Task.WaitAsync(Timeout, outcome == "cancel" ? cancellationToken : CancellationToken.None);

            if (outcome == "fail")
                throw new InvalidOperationException("Test");
        }

        await ProduceAsync("0", "1", "2", "3", "4", "5");
        await _processingStarted.Task.WaitAsync(Timeout);

        Consumer.Seek(new TopicPartitionOffset(DefaultTopicName, 0, soughtOffset));

        if (outcome != "cancel")
            _releaseProcessing.SetResult();

        await WaitForMessagesAsync(["0", "1", "2", "3", .. GetContents(soughtOffset, 5)]);
        await WaitUntilAsync(() => CommittedOffsetsCount == 6);
        Consumer.Client.Status.ShouldBe(ClientStatus.Initialized);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Seek_ShouldApplyErrorPolicies_WhenSubscriberWrapsCancellation(bool isSkipped)
    {
        await RunAsync<TestEventOne>(
            HandleAsync,
            configureEndpoint: endpoint =>
            {
                if (isSkipped)
                    endpoint.OnError(policy => policy.Skip());
            });

        async Task HandleAsync(TestEventOne message, CancellationToken cancellationToken)
        {
            _received.Enqueue(message.ContentEventOne!);

            if (message.ContentEventOne != "1" || !_processingStarted.TrySetResult())
                return;

            try
            {
                await _releaseProcessing.Task.WaitAsync(Timeout, cancellationToken);
            }
            catch (OperationCanceledException ex)
            {
                throw new InvalidOperationException("Test", ex);
            }
        }

        await ProduceAsync("0", "1", "2");
        await _processingStarted.Task.WaitAsync(Timeout);

        Consumer.Seek(new TopicPartitionOffset(DefaultTopicName, 0, 0));

        if (isSkipped)
        {
            await WaitForMessagesAsync("0", "1", "0", "1", "2");
            await WaitUntilAsync(() => CommittedOffsetsCount == 3);
        }
        else
        {
            // The default policy
            await WaitUntilAsync(() => Consumer.Client.Status == ClientStatus.Disconnected);
            _received.ShouldBe(["0", "1"]);
            CommittedOffsetsCount.ShouldBe(1);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Seek_ShouldCancelProcessingWithoutWaitingForIt_WhenCalledBySubscriber(bool isBatch)
    {
        bool isSought = false;
        bool isCanceledBySeek = false;

        if (isBatch)
            await RunAsync<IAsyncEnumerable<TestEventOne>>(HandleBatchAsync, configureEndpoint: endpoint => endpoint.EnableBatchProcessing(3));
        else
            await RunAsync<TestEventOne>(HandleAsync);

        async Task HandleBatchAsync(IAsyncEnumerable<TestEventOne> batch, CancellationToken cancellationToken)
        {
            await foreach (TestEventOne message in batch)
            {
                await HandleAsync(message, cancellationToken);
            }
        }

        async Task HandleAsync(TestEventOne message, CancellationToken cancellationToken)
        {
            _received.Enqueue(message.ContentEventOne!);

            if (message.ContentEventOne == "1" && !isSought)
            {
                isSought = true;

                // For the test to fail, instead of hanging, if the seek waits for this subscriber
                await Task.Run(() => Consumer.Seek(new TopicPartitionOffset(DefaultTopicName, 0, 0)), CancellationToken.None)
                    .WaitAsync(Timeout, CancellationToken.None);

                isCanceledBySeek = cancellationToken.IsCancellationRequested;
            }
        }

        await ProduceAsync("0", "1", "2");

        await WaitForMessagesAsync(["0", "1", "0", "1", "2"]);
        isCanceledBySeek.ShouldBeTrue();
        await WaitUntilAsync(() => CommittedOffsetsCount == 3);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(4, false)]
    [InlineData(1, true)]
    [InlineData(4, true)]
    public async Task Seek_ShouldDeliverSoughtMessageNext_WhenRetryDelayIsPending(int soughtOffset, bool isRestarted)
    {
        await RunAsync<TestEventOne>(
            HandleAsync,
            configureEndpoint: endpoint => endpoint.OnError(policy => policy.Retry(5, retry => retry.WithInterval(TimeSpan.FromMinutes(5)))));

        Task HandleAsync(TestEventOne message, CancellationToken cancellationToken)
        {
            _received.Enqueue(message.ContentEventOne!);

            return message.ContentEventOne == "3" && _processingStarted.TrySetResult()
                ? throw new InvalidOperationException("Test")
                : Task.CompletedTask;
        }

        await ProduceAsync("0", "1", "2", "3", "4", "5");
        await _processingStarted.Task.WaitAsync(Timeout);

        // Usually enough for the policy to begin waiting. Otherwise the seek precedes it, which has the same effect.
        await Task.Delay(100);

        Consumer.Seek(new TopicPartitionOffset(DefaultTopicName, 0, soughtOffset));

        if (isRestarted)
        {
            await Consumer.StopAsync().AsTask().WaitAsync(Timeout);
            await Consumer.StartAsync().AsTask().WaitAsync(Timeout);
        }

        await WaitForMessagesAsync(["0", "1", "2", "3", .. GetContents(soughtOffset, 5)]);
        await WaitUntilAsync(() => CommittedOffsetsCount == 6);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The stop awaits the callbacks before the event is disposed")]
    public async Task Seek_ShouldNotAffectOtherPartitions_WhenProcessedIndependently()
    {
        ConcurrentQueue<(string Content, CancellationToken Token)> attempts = new();
        using CountdownEvent runningCallbacks = new(2);
        int completedCallbacks = 0;
        await RunAsync<TestEventOne>(HandleAsync, partitionsCount: 2);

        async Task HandleAsync(TestEventOne message, CancellationToken cancellationToken)
        {
            // Each callback waits for the cancellation of the other partition, except for the one invoked by the seek
            if (attempts.Any(attempt => attempt.Content == message.ContentEventOne) || message.ContentEventOne == "partition1")
            {
                cancellationToken.Register(() =>
                {
                    runningCallbacks.Signal();

                    if (runningCallbacks.Wait(Timeout))
                        Interlocked.Increment(ref completedCallbacks);
                });
            }

            attempts.Enqueue((message.ContentEventOne!, cancellationToken));
            await Task.Delay(System.Threading.Timeout.Infinite, cancellationToken);
        }

        await ProduceToPartitionAsync(0, "partition0");
        await ProduceToPartitionAsync(1, "partition1");
        await WaitUntilAsync(() => attempts.Count == 2);

        Consumer.Seek(new TopicPartitionOffset(DefaultTopicName, 0, 0));
        await WaitUntilAsync(() => attempts.Count == 3);

        attempts.Last().Content.ShouldBe("partition0");
        attempts.Count(attempt => attempt.Content == "partition0" && attempt.Token.IsCancellationRequested).ShouldBe(1);
        attempts.Single(attempt => attempt.Content == "partition1").Token.IsCancellationRequested.ShouldBeFalse();

        // The stop cancels every partition before waiting for the callbacks
        await Consumer.StopAsync().AsTask().WaitAsync(Timeout * 2);
        completedCallbacks.ShouldBe(2);
        attempts.ShouldAllBe(attempt => attempt.Token.IsCancellationRequested);
    }

    [Fact]
    public async Task Seek_ShouldRestartOtherPartitionsFromFirstUncommittedMessage_WhenProcessedTogether()
    {
        await RunAsync<TestEventOne>(HandleAsync, consumer => consumer.ProcessAllPartitionsTogether(), partitionsCount: 2);

        async Task HandleAsync(TestEventOne message, CancellationToken cancellationToken)
        {
            _received.Enqueue(message.ContentEventOne!);

            if (message.ContentEventOne == "other-1" && _processingStarted.TrySetResult())
                await Task.Delay(System.Threading.Timeout.Infinite, cancellationToken);
        }

        await ProduceToPartitionAsync(0, "sought-0", "sought-1");
        await WaitUntilAsync(() => CommittedOffsetsCount == 2);
        await ProduceToPartitionAsync(1, "other-0", "other-1", "other-2");
        await _processingStarted.Task.WaitAsync(Timeout);

        Consumer.Seek(new TopicPartitionOffset(DefaultTopicName, 0, 1));

        await WaitUntilAsync(() => _received.Count == 7);
        _received.Take(4).ShouldBe(["sought-0", "sought-1", "other-0", "other-1"]);
        _received.Skip(4).Where(content => content != "sought-1").ShouldBe(["other-1", "other-2"]);
        await WaitUntilAsync(() => CommittedOffsetsCount == 5);
        _received.Count.ShouldBe(7);
    }

    [Fact]
    public async Task Seek_ShouldNotSkipMessages_WhenRetriedAndReconnectedAfterSeekingBack()
    {
        await RunAsync<TestEventOne>(
            HandleAsync,
            configureEndpoint: endpoint => endpoint.OnError(policy => policy.Retry(5)));

        async Task HandleAsync(TestEventOne message, CancellationToken cancellationToken)
        {
            _received.Enqueue(message.ContentEventOne!);

            if (message.ContentEventOne != "1")
                return;

            switch (_received.Count(content => content == "1"))
            {
                case 2:
                    throw new InvalidOperationException("Test");
                case 3:
                    _processingStarted.SetResult();
                    await Task.Delay(System.Threading.Timeout.Infinite, cancellationToken);
                    break;
            }
        }

        await ProduceAsync("0", "1", "2");
        await WaitUntilAsync(() => CommittedOffsetsCount == 3);

        Consumer.Seek(new TopicPartitionOffset(DefaultTopicName, 0, 0));
        await _processingStarted.Task.WaitAsync(Timeout);
        await Consumer.TriggerReconnectAsync().AsTask().WaitAsync(Timeout);

        await WaitForMessagesAsync(["0", "1", "2", "0", "1", "1", "1", "2"]);
        await WaitUntilAsync(() => CommittedOffsetsCount == 3);
    }

    [Fact]
    public async Task Seek_ShouldDeliverLastMessagesAgain_WhenOffsetIsRelativeToEnd()
    {
        await RunAsync<TestEventOne>((message, _) =>
        {
            _received.Enqueue(message.ContentEventOne!);
            return Task.CompletedTask;
        });

        await ProduceAsync("0", "1", "2", "3");
        await WaitUntilAsync(() => CommittedOffsetsCount == 4);

        Consumer.Seek(new TopicPartitionOffset(DefaultTopicName, 0, -2002));

        await WaitForMessagesAsync(["0", "1", "2", "3", "2", "3"]);
    }

    [Theory]
    [InlineData("idle")]
    [InlineData("processing")]
    [InlineData("restarting")]
    public async Task Seek_ShouldDeliverMessagesProducedAfterwards_WhenSeekingToEnd(string state)
    {
        await RunAsync<TestEventOne>(HandleAsync);

        async Task HandleAsync(TestEventOne message, CancellationToken cancellationToken)
        {
            _received.Enqueue(message.ContentEventOne!);

            if (state == "idle" || message.ContentEventOne != "0")
                return;

            _processingStarted.SetResult();
            await WaitForReleaseAsync();
        }

        if (state == "idle")
        {
            await ProduceAsync("0");
            await WaitUntilAsync(() => CommittedOffsetsCount == 1);
        }
        else
        {
            await ProduceAsync("0", "skipped");
            await _processingStarted.Task.WaitAsync(Timeout);
        }

        if (state == "restarting")
            await Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);

        Consumer.Seek(new TopicPartitionOffset(DefaultTopicName, 0, Offset.End));

        if (state == "restarting")
            await Consumer.StartAsync().AsTask().WaitAsync(Timeout);

        // Polled while the ended channel can't be replaced yet
        await ProduceAsync("1", "2");
        await Task.Delay(200);
        _releaseProcessing.SetResult();

        await WaitForMessagesAsync(["0", "1", "2"]);
    }

    [Theory]
    [InlineData("idle")]
    [InlineData("processing")]
    [InlineData("restarting")]
    public async Task Seek_ShouldDeliverAllMessagesAgain_WhenSeekingToBeginning(string state)
    {
        await RunAsync<TestEventOne>(HandleAsync);

        async Task HandleAsync(TestEventOne message, CancellationToken cancellationToken)
        {
            _received.Enqueue(message.ContentEventOne!);

            if (state == "idle" || message.ContentEventOne != "1" || !_processingStarted.TrySetResult())
                return;

            await WaitForReleaseAsync();
        }

        await ProduceAsync("0", "1");

        if (state == "idle")
            await WaitUntilAsync(() => CommittedOffsetsCount == 2);
        else
            await _processingStarted.Task.WaitAsync(Timeout);

        if (state == "restarting")
            await Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);

        Consumer.Seek(new TopicPartitionOffset(DefaultTopicName, 0, Offset.Beginning));

        if (state == "restarting")
            await Consumer.StartAsync().AsTask().WaitAsync(Timeout);

        await ProduceAsync("2");
        _releaseProcessing.SetResult();

        await WaitForMessagesAsync(["0", "1", "0", "1", "2"]);
    }

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    [InlineData(true, true, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, true)]
    public async Task Seek_ShouldDeliverSoughtMessageNext_WhenConsumerIsRestartedWhileProcessing(
        bool isIndependent,
        bool isStartedFirst,
        bool isBatch)
    {
        if (isBatch)
            await RunAsync<IAsyncEnumerable<TestEventOne>>(HandleBatchAsync, Configure, endpoint => endpoint.EnableBatchProcessing(2));
        else
            await RunAsync<TestEventOne>((message, _) => HandleAsync(message), Configure);

        KafkaConsumerConfigurationBuilder Configure(KafkaConsumerConfigurationBuilder consumer) =>
            isIndependent ? consumer : consumer.ProcessAllPartitionsTogether();

        async Task HandleBatchAsync(IAsyncEnumerable<TestEventOne> batch, CancellationToken cancellationToken)
        {
            await foreach (TestEventOne message in batch)
            {
                await HandleAsync(message);
            }
        }

        async Task HandleAsync(TestEventOne message)
        {
            _received.Enqueue(message.ContentEventOne!);

            if (message.ContentEventOne == "3" && _processingStarted.TrySetResult())
                await WaitForReleaseAsync();
        }

        await ProduceAsync("0", "1", "2", "3", "4", "5");
        await _processingStarted.Task.WaitAsync(Timeout);
        await Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);

        if (isStartedFirst)
            await Consumer.StartAsync().AsTask().WaitAsync(Timeout);

        Consumer.Seek(new TopicPartitionOffset(DefaultTopicName, 0, 2));

        if (!isStartedFirst)
            await Consumer.StartAsync().AsTask().WaitAsync(Timeout);

        // The sought message would be polled in the meantime
        await Task.Delay(200);
        _releaseProcessing.SetResult();

        await WaitForMessagesAsync(["0", "1", "2", "3", "2", "3", "4", "5"]);
        await WaitUntilAsync(() => CommittedOffsetsCount == 6);
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static IEnumerable<string> GetContents(int firstOffset, int lastOffset) =>
        Enumerable.Range(firstOffset, lastOffset - firstOffset + 1).Select(offset => $"{offset}");

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        await AsyncTestingUtil.WaitAsync(condition, Timeout);
        condition().ShouldBeTrue();
    }

    // Not canceled with the processing
    private Task WaitForReleaseAsync() => _releaseProcessing.Task.WaitAsync(Timeout);

    private async Task WaitForMessagesAsync(params string[] expected)
    {
        await AsyncTestingUtil.WaitAsync(() => _received.Count >= expected.Length, Timeout);
        _received.ShouldBe(expected);
    }

    private async Task RunAsync<TArgument>(
        Func<TArgument, CancellationToken, Task> subscriber,
        Func<KafkaConsumerConfigurationBuilder, KafkaConsumerConfigurationBuilder>? configureConsumer = null,
        Action<KafkaConsumerEndpointConfigurationBuilder<TestEventOne>>? configureEndpoint = null,
        int partitionsCount = 1)
    {
        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(partitionsCount)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => (configureConsumer?.Invoke(consumer) ?? consumer)
                    .WithGroupId(DefaultGroupId)
                    .AutoResetOffsetToEarliest()
                    .DisableAutoCommit()
                    .CommitOffsetEach(1)
                    .Consume<TestEventOne>(endpoint =>
                    {
                        endpoint.ConsumeFrom(DefaultTopicName);
                        configureEndpoint?.Invoke(endpoint);
                    })))
            .AddDelegateSubscriber<TArgument, CancellationToken>((message, cancellationToken) => subscriber(message, cancellationToken)));

        await Helper.WaitUntilConnectedAsync();
    }

    private Task ProduceAsync(params string[] contents) => ProduceToPartitionAsync(0, contents);

    private async Task ProduceToPartitionAsync(int partition, params string[] contents)
    {
        IProducer producer = Helper.GetProducer(configuration => configuration
            .WithBootstrapServers("PLAINTEXT://e2e")
            .Produce<TestEventOne>(endpoint => endpoint.ProduceTo(DefaultTopicName, partition)));

        foreach (string content in contents)
        {
            await producer.ProduceAsync(new TestEventOne { ContentEventOne = content });
        }
    }
}
