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
using NSubstitute;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Configuration.Kafka;
using Silverback.Messaging.Consuming.ErrorHandling;
using Silverback.Tests.Integration.E2E.TestHost;
using Silverback.Tests.Integration.E2E.TestTypes;
using Silverback.Tests.Integration.E2E.TestTypes.Messages;
using Silverback.Util;
using Xunit;

namespace Silverback.Tests.Integration.E2E.Kafka;

// How the offsets are sent to the broker, in the background and at the end of an assignment
public class OffsetsCommitTests : KafkaTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly ConcurrentQueue<string> _received = new();

    private readonly NativeCommitInterceptor _commitInterceptor = new();

    private readonly IRetryErrorPolicyCallback _retryCallback = Substitute.For<IRetryErrorPolicyCallback>();

    private string? _blockingMessage;

    public OffsetsCommitTests(ITestOutputHelper testOutputHelper)
        : base(testOutputHelper)
    {
    }

    private KafkaConsumer Consumer =>
        Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<KafkaConsumer>().First();

    private long CommittedOffsetsCount => DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName);

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    public async Task Seek_ShouldMakeConsumerContinueFromNewPosition_WhenReconnectingAfterProcessingMessage(
        bool enableAutoCommit,
        bool isAssignmentNew,
        bool isAssignmentStatic)
    {
        await RunAsync(
            HandleAsync,
            configureConsumer: consumer => ConfigureCommit(consumer, enableAutoCommit),
            isAssignmentStatic: isAssignmentStatic);

        await ProduceAsync(0, "0", "1", "2", "3");
        await WaitUntilAsync(() => _received.Count == 4 && CommittedOffsetsCount == 4);

        // Nothing is committed by the new assignment before the seek
        if (isAssignmentNew)
        {
            await Consumer.Client.ReconnectAsync();
            await Helper.WaitUntilConnectedAsync();
        }

        _blockingMessage = "2";
        Consumer.Seek(new TopicPartitionOffset(DefaultTopicName, 0, 1));
        await WaitUntilAsync(() => _received.Count == 6);
        _blockingMessage = null;
        await Consumer.Client.DisconnectAsync();

        CommittedOffsetsCount.ShouldBe(2);

        await Consumer.Client.ConnectAsync();
        await WaitUntilAsync(() => _received.Count == 8);

        _received.ShouldBe(["0", "1", "2", "3", "1", "2", "2", "3"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Seek_ShouldNotChangeCommittedOffset_WhenDisconnectingBeforeProcessingAnything(bool enableAutoCommit)
    {
        await RunAsync(HandleAsync, configureConsumer: consumer => ConfigureCommit(consumer, enableAutoCommit));

        await ProduceAsync(0, "0", "1", "2");
        await WaitUntilAsync(() => _received.Count == 3);

        _blockingMessage = "1";
        Consumer.Seek(new TopicPartitionOffset(DefaultTopicName, 0, 1));
        await WaitUntilAsync(() => _received.Count == 4);
        await Consumer.Client.DisconnectAsync();

        CommittedOffsetsCount.ShouldBe(3);
    }

    // The auto-commit of the client library never lowers an offset, except when the partitions are released
    [Fact]
    public async Task Seek_ShouldChangeCommittedOffsetOnlyOncePartitionIsReleased_WhenAutoCommitIsEnabled()
    {
        await RunAsync(HandleAsync, configureConsumer: consumer => ConfigureCommit(consumer, true));

        await ProduceAsync(0, "0", "1", "2");
        await WaitUntilAsync(() => CommittedOffsetsCount == 3);

        _blockingMessage = "2";
        Consumer.Seek(new TopicPartitionOffset(DefaultTopicName, 0, 1));
        await WaitUntilAsync(() => _received.Count == 5);
        await Task.Delay(200);

        CommittedOffsetsCount.ShouldBe(3);

        await Consumer.Client.DisconnectAsync();

        CommittedOffsetsCount.ShouldBe(2);
    }

    // The offsets of the other partitions might not be valid anymore, e.g. if the topic was recreated
    [Fact]
    public async Task Seek_ShouldNotCommitOtherPartitionsAgain()
    {
        ConcurrentQueue<TopicPartitionOffset> committedOffsets = [];
        IKafkaOffsetCommittedCallback callback = Substitute.For<IKafkaOffsetCommittedCallback>();
        callback.When(substitute => substitute.OnOffsetsCommittedAsync(Arg.Any<KafkaOffsetCommittedCallbackContext>())).Do(call =>
            call.Arg<KafkaOffsetCommittedCallbackContext>().CommittedOffsets.Offsets
                .ForEach(offset => committedOffsets.Enqueue(offset.TopicPartitionOffset)));
        TopicPartitionOffset endOffset0 = new(DefaultTopicName, 0, 2);
        TopicPartitionOffset endOffset1 = new(DefaultTopicName, 1, 1);

        await RunAsync(HandleAsync, callback, partitionsCount: 2);

        await ProduceAsync(1, "a");
        await ProduceAsync(0, "0", "1");
        await WaitUntilAsync(() => committedOffsets.Contains(endOffset0) && committedOffsets.Contains(endOffset1));
        committedOffsets.Clear();

        Consumer.Seek(new TopicPartitionOffset(DefaultTopicName, 0, 0));
        await WaitUntilAsync(() => _received.Count == 5 && committedOffsets.Contains(endOffset0));
        await Consumer.Client.DisconnectAsync();

        committedOffsets.ShouldAllBe(offset => offset.Partition == 0);
        CommittedOffsetsCount.ShouldBe(3);
    }

    [Fact]
    public async Task Commit_ShouldIncludeOffsetsOfFailedOneWithoutRunningPolicies()
    {
        IKafkaOffsetCommittedCallback callback = Substitute.For<IKafkaOffsetCommittedCallback>();
        await RunAsync(HandleAsync, callback, partitionsCount: 2);
        _commitInterceptor.OnCommit = () => throw new KafkaException(ErrorCode.RequestTimedOut);

        await ProduceAsync(0, "0");
        await WaitUntilAsync(() => callback.ReceivedCalls().Any());
        await callback.Received(1).OnOffsetsCommittedAsync(
            Arg.Is<KafkaOffsetCommittedCallbackContext>(context =>
                context.CommittedOffsets.Error.Code == ErrorCode.RequestTimedOut && context.Consumer == Consumer));
        CommittedOffsetsCount.ShouldBe(0);

        _commitInterceptor.OnCommit = null;
        await ProduceAsync(1, "1");
        await WaitUntilAsync(() => CommittedOffsetsCount == 2);

        CommittedOffsetsCount.ShouldBe(2);
        _received.ShouldBe(["0", "1"]);
        ShouldNotHaveRunPolicies();
    }

    [Fact]
    public async Task Commit_ShouldNotRunPolicies_WhenCallbackThrows()
    {
        IKafkaOffsetCommittedCallback callback = Substitute.For<IKafkaOffsetCommittedCallback>();
        callback.When(substitute => substitute.OnOffsetsCommittedAsync(Arg.Any<KafkaOffsetCommittedCallbackContext>()))
            .Do(_ => throw new InvalidOperationException("Test"));
        await RunAsync(HandleAsync, callback);

        foreach (string content in new[] { "0", "1", "2" })
        {
            await ProduceAsync(0, content);
            await WaitUntilAsync(() => !_received.IsEmpty && _received.Last() == content && CommittedOffsetsCount == _received.Count);

            // The result of the next commit could be merged otherwise
            await WaitUntilAsync(() => callback.ReceivedCalls().Count() == _received.Count);
        }

        _received.ShouldBe(["0", "1", "2"]);
        CommittedOffsetsCount.ShouldBe(3);
        callback.ReceivedCalls().Count().ShouldBe(3);
        ShouldNotHaveRunPolicies();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rebalance_ShouldCommitFinishedWorkBeforeNextOwnerStarts_WhenCommitIsInProgress(bool isCooperative)
    {
        TaskCompletionSource commitStarted = CreateSignal();
        TaskCompletionSource releaseCommit = CreateSignal();
        ConcurrentBag<TopicPartition> releasedPartitions = [];
        IKafkaPartitionsRevokedCallback callback = Substitute.For<IKafkaPartitionsRevokedCallback>();
        callback
            .When(substitute => substitute.OnPartitionsRevoked(Arg.Any<KafkaPartitionsRevokedCallbackContext>()))
            .Do(call => call.Arg<KafkaPartitionsRevokedCallbackContext>().Partitions
                .ForEach(offset => releasedPartitions.Add(offset.TopicPartition)));

        await RunAsync(
            HandleAsync,
            callback,
            consumer =>
            {
                if (isCooperative)
                    consumer.WithCooperativeStickyPartitionAssignmentStrategy();
            },
            partitionsCount: 2,
            consumersCount: 2);
        KafkaConsumer[] consumers = [.. Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<KafkaConsumer>()];
        await consumers[1].Client.DisconnectAsync();
        await WaitUntilAsync(() => consumers[0].Client.Assignment.Count == 2 && consumers[0].StatusInfo.Status == ConsumerStatus.Connected);
        releasedPartitions.Clear();

        _commitInterceptor.OnCommit = () =>
        {
            if (commitStarted.TrySetResult())
                releaseCommit.Task.Wait(Timeout).ShouldBeTrue();
        };

        await ProduceAsync(0, "0a");
        await commitStarted.Task.WaitAsync(Timeout);
        await ProduceAsync(0, "0b");
        await ProduceAsync(1, "1a");
        await WaitUntilAsync(() => _received.Count == 3);

        Task connecting = Task.Run(() => consumers[1].Client.ConnectAsync().AsTask());

        // The revocation waits for the commit in progress
        await Task.Delay(200);
        releasedPartitions.ShouldBeEmpty();

        releaseCommit.SetResult();
        await connecting.WaitAsync(Timeout);
        await Helper.WaitUntilConnectedAsync();
        await ProduceAsync(0, "0c");
        await ProduceAsync(1, "1b");
        await WaitUntilAsync(() => CommittedOffsetsCount == 5);

        CommittedOffsetsCount.ShouldBe(5);
        _received.ShouldBe(["0a", "0b", "1a", "0c", "1b"], true);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Batch_ShouldReceiveNextMessage_WhenCallbackWaitsForIt(bool enableAutoCommit, bool processPartitionsIndependently)
    {
        TaskCompletionSource callbackStarted = CreateSignal();
        TaskCompletionSource lastBatchCompleted = CreateSignal();
        IKafkaOffsetCommittedCallback callback = Substitute.For<IKafkaOffsetCommittedCallback>();
        callback.When(substitute => substitute.OnOffsetsCommittedAsync(Arg.Any<KafkaOffsetCommittedCallbackContext>())).Do(_ =>
        {
            callbackStarted.TrySetResult();
            lastBatchCompleted.Task.Wait(Timeout);
        });

        await RunBatchAsync(
            HandleBatchAsync,
            callback,
            consumer =>
            {
                ConfigureCommit(consumer, enableAutoCommit);

                if (!processPartitionsIndependently)
                    consumer.ProcessAllPartitionsTogether();
            });

        async Task HandleBatchAsync(IAsyncEnumerable<TestEventOne> batch)
        {
            await foreach (TestEventOne message in batch)
            {
                _received.Enqueue(message.ContentEventOne!);
            }

            if (_received.Contains("5"))
                lastBatchCompleted.TrySetResult();
        }

        await ProduceAsync(0, "0", "1", "2");
        await callbackStarted.Task.WaitAsync(Timeout);
        await ProduceAsync(0, "3", "4", "5");

        await lastBatchCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        _received.ShouldBe(["0", "1", "2", "3", "4", "5"]);
    }

    // The reading loop itself resolves the ignored message, and only it can complete the open batch
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Batch_ShouldBeCompleted_WhenCallbackOfIgnoredMessageWaitsForIt(bool processPartitionsIndependently)
    {
        TaskCompletionSource callbackStarted = CreateSignal();
        TaskCompletionSource batchCompleted = CreateSignal();
        IKafkaOffsetCommittedCallback callback = Substitute.For<IKafkaOffsetCommittedCallback>();
        callback.When(substitute => substitute.OnOffsetsCommittedAsync(Arg.Any<KafkaOffsetCommittedCallbackContext>())).Do(_ =>
        {
            callbackStarted.TrySetResult();
            batchCompleted.Task.Wait(Timeout);
        });

        await RunBatchAsync(
            HandleBatchAsync,
            callback,
            consumer =>
            {
                if (!processPartitionsIndependently)
                    consumer.ProcessAllPartitionsTogether();
            },
            2);

        async Task HandleBatchAsync(IAsyncEnumerable<TestEventOne> batch)
        {
            await foreach (TestEventOne message in batch)
            {
                _received.Enqueue(message.ContentEventOne!);
            }

            batchCompleted.TrySetResult();
        }

        await ProduceAsync(0, "0");
        await WaitUntilAsync(() => _received.Count == 1);
        await ProduceIgnoredAsync(1);
        await callbackStarted.Task.WaitAsync(Timeout);
        await ProduceAsync(0, "1", "2");

        await batchCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("ReSharper", "SuspiciousTypeConversion.Global", Justification = "The substitute implements both interfaces")]
    public async Task RebalanceAndStop_ShouldNotWaitForCallback(bool enableAutoCommit)
    {
        TaskCompletionSource callbackStarted = CreateSignal();
        TaskCompletionSource releaseCallback = CreateSignal();
        TaskCompletionSource partitionsRevoked = CreateSignal();
        IKafkaOffsetCommittedCallback callback = Substitute.For<IKafkaOffsetCommittedCallback, IKafkaPartitionsRevokedCallback>();
        callback.When(substitute => substitute.OnOffsetsCommittedAsync(Arg.Any<KafkaOffsetCommittedCallbackContext>())).Do(_ =>
        {
            callbackStarted.TrySetResult();
            releaseCallback.Task.Wait(Timeout + Timeout);
        });
        ((IKafkaPartitionsRevokedCallback)callback)
            .When(substitute => substitute.OnPartitionsRevoked(Arg.Any<KafkaPartitionsRevokedCallbackContext>()))
            .Do(_ => partitionsRevoked.TrySetResult());

        await RunAsync(HandleAsync, callback, consumer => ConfigureCommit(consumer, enableAutoCommit), 2);

        try
        {
            await ProduceAsync(0, "0");
            await callbackStarted.Task.WaitAsync(Timeout);
            await ProduceAsync(0, "1");
            await WaitUntilAsync(() => _received.Count == 2);

            await Task.Run(DefaultConsumerGroup.Rebalance).WaitAsync(Timeout);
            await partitionsRevoked.Task.WaitAsync(Timeout);
            await WaitUntilAsync(() => CommittedOffsetsCount == 2);
            await ProduceAsync(0, "2");
            await WaitUntilAsync(() => _received.Count == 3);

            await Consumer.StopAsync().AsTask().WaitAsync(Timeout);
        }
        finally
        {
            releaseCallback.SetResult();
        }

        _received.ShouldBe(["0", "1", "2"]);
    }

    // The reading loop resolves the ignored messages, and it must not wait for the broker
    [Fact]
    public async Task Batch_ShouldReceiveNextMessage_WhenIgnoredOnesAreBeingCommitted()
    {
        TaskCompletionSource commitStarted = CreateSignal();
        TaskCompletionSource releaseCommit = CreateSignal();
        await RunBatchAsync(HandleBatchAsync);
        _commitInterceptor.OnCommit = () =>
        {
            commitStarted.TrySetResult();
            releaseCommit.Task.Wait(Timeout).ShouldBeTrue();
        };

        async Task HandleBatchAsync(IAsyncEnumerable<TestEventOne> batch)
        {
            await foreach (TestEventOne message in batch)
            {
                _received.Enqueue(message.ContentEventOne!);
            }
        }

        try
        {
            // Committed right away, since no message precedes it
            await ProduceIgnoredAsync();
            await commitStarted.Task.WaitAsync(Timeout);
            await ProduceIgnoredAsync();
            await ProduceAsync(0, "0", "1");
            await WaitUntilAsync(() => _received.Count == 2);
        }
        finally
        {
            releaseCommit.SetResult();
        }

        _received.ShouldBe(["0", "1"]);
        await ProduceAsync(0, "2");
        await WaitUntilAsync(() => CommittedOffsetsCount == 5);
        CommittedOffsetsCount.ShouldBe(5);
    }

    private static TaskCompletionSource CreateSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        await AsyncTestingUtil.WaitAsync(condition, Timeout);
        condition.Invoke().ShouldBeTrue();
    }

    private static void ConfigureCommit(KafkaConsumerConfigurationBuilder consumer, bool enableAutoCommit)
    {
        if (enableAutoCommit)
            consumer.EnableAutoCommit();
        else
            consumer.CommitOffsetEach(1);
    }

    private Task HandleAsync(TestEventOne message, CancellationToken cancellationToken)
    {
        // Read first, since a test can change it as soon as the message is received
        string? blockingMessage = _blockingMessage;
        _received.Enqueue(message.ContentEventOne!);

        return message.ContentEventOne == blockingMessage
            ? Task.Delay(System.Threading.Timeout.Infinite, cancellationToken)
            : Task.CompletedTask;
    }

    private void ShouldNotHaveRunPolicies()
    {
        _retryCallback.ReceivedCalls().ShouldBeEmpty();
        Consumer.Client.Status.ShouldBe(ClientStatus.Initialized);
        Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Consuming);
    }

    private Task RunAsync(
        Func<TestEventOne, CancellationToken, Task> subscriber,
        IKafkaConsumerCallback? callback = null,
        Action<KafkaConsumerConfigurationBuilder>? configureConsumer = null,
        int partitionsCount = 1,
        int consumersCount = 1,
        bool isAssignmentStatic = false) =>
        RunHostAsync(
            builder => builder.AddDelegateSubscriber<TestEventOne, CancellationToken>(
                (message, cancellationToken) => subscriber.Invoke(message, cancellationToken)),
            endpoint => endpoint.OnError(policy => policy.Retry(3)),
            callback,
            configureConsumer,
            partitionsCount,
            consumersCount,
            isAssignmentStatic);

    private Task RunBatchAsync(
        Func<IAsyncEnumerable<TestEventOne>, Task> subscriber,
        IKafkaConsumerCallback? callback = null,
        Action<KafkaConsumerConfigurationBuilder>? configureConsumer = null,
        int partitionsCount = 1) =>
        RunHostAsync(
            builder => builder.AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(batch => subscriber.Invoke(batch)),
            endpoint => endpoint.EnableBatchProcessing(3).IgnoreUnhandledMessages(),
            callback,
            configureConsumer,
            partitionsCount);

    private async Task RunHostAsync(
        Action<SilverbackBuilder> configure,
        Action<KafkaConsumerEndpointConfigurationBuilder<object>> configureEndpoint,
        IKafkaConsumerCallback? callback,
        Action<KafkaConsumerConfigurationBuilder>? configureConsumer,
        int partitionsCount,
        int consumersCount = 1,
        bool isAssignmentStatic = false)
    {
        await Host.ConfigureServicesAndRunAsync(services =>
        {
            SilverbackBuilder builder = services
                .AddLogging()
                .AddSilverback()
                .WithConnectionToMessageBroker(options => options
                    .AddMockedKafka(mockOptions => mockOptions
                        .WithDefaultPartitionsCount(partitionsCount)
                        .OverrideAutoCommitIntervalMs(50)))
                .AddKafkaClients(clients =>
                {
                    clients.WithBootstrapServers("PLAINTEXT://e2e");

                    for (int i = 0; i < consumersCount; i++)
                    {
                        clients.AddConsumer(consumer =>
                        {
                            consumer
                                .WithGroupId(DefaultGroupId)
                                .CommitOffsetEach(1)
                                .Consume<object>(endpoint => configureEndpoint.Invoke(
                                    isAssignmentStatic
                                        ? endpoint.ConsumeFrom(new TopicPartition(DefaultTopicName, 0))
                                        : endpoint.ConsumeFrom(DefaultTopicName)));

                            if (callback != null)
                                consumer.AddCallback(callback);

                            configureConsumer?.Invoke(consumer);
                        });
                    }
                })
                .AddSingletonErrorPolicyCallback(_retryCallback);

            configure.Invoke(builder);
            _commitInterceptor.Register(services);
        });

        await Helper.WaitUntilConnectedAsync();
    }

    private async Task ProduceAsync(int partition, params string[] contents)
    {
        IProducer producer = GetProducer(partition);

        foreach (string content in contents)
        {
            await producer.ProduceAsync(new TestEventOne { ContentEventOne = content });
        }
    }

    private async Task ProduceIgnoredAsync(int partition = 0) => await GetProducer(partition).ProduceAsync(new TestEventTwo());

    private IProducer GetProducer(int partition) =>
        Helper.GetProducer(configuration => configuration
            .WithBootstrapServers("PLAINTEXT://e2e")
            .Produce<object>(endpoint => endpoint.ProduceTo(DefaultTopicName, partition)));
}
