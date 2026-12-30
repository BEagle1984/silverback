// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using MQTTnet;
using MQTTnet.Protocol;
using NSubstitute;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Broker.Mqtt;
using Silverback.Messaging.Broker.Mqtt.Mocks;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Configuration.Mqtt;
using Silverback.Messaging.Consuming.ErrorHandling;
using Silverback.Messaging.Consuming.Transaction;
using Silverback.Messaging.Messages;
using Silverback.Tests.Integration.E2E.TestTypes;
using Silverback.Tests.Integration.E2E.TestTypes.Logging;
using Silverback.Tests.Integration.E2E.TestTypes.Messages;
using Silverback.Util;
using Xunit;

namespace Silverback.Tests.Integration.E2E.Mqtt;

public partial class ChunkingTests
{
    private const string OtherTopicName = "e2e/other";

    // Between the transaction handler and the sequencer that assembles the chunks
    private const int BeforeRawSequencerSortIndex = BrokerBehaviorsSortIndexes.Consumer.RawSequencer - 50;

    private static readonly byte[] AesEncryptionKey = BytesUtil.GetRandomBytes(32);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Chunking_ShouldConsumeInterleavedMessages_WhenPublishersShareTopic(bool isProcessingSerialized)
    {
        using SemaphoreSlim semaphore = new(1, 1);
        TestingCollection<string?> receivedMessages = [];

        await RunConsumerAsync(
            _ =>
            {
            },
            builder =>
            {
                builder.AddDelegateSubscriber<TestEventOne>(message => receivedMessages.Add(message.ContentEventOne));

                if (isProcessingSerialized)
                    builder.AddSingletonBrokerBehavior(new DelegateConsumerBehavior(BeforeRawSequencerSortIndex, SerializeAsync));
            });

        async ValueTask SerializeAsync(ConsumerPipelineContext context, ConsumerBehaviorHandler next, CancellationToken cancellationToken)
        {
            await semaphore.WaitAsync(cancellationToken);

            try
            {
                await next(context, cancellationToken);
            }
            finally
            {
                semaphore.Release();
            }
        }

        await ProduceChunkAsync("first message", 0, 3);
        await ProduceChunkAsync("second message", 0, 2);
        await ProduceChunkAsync("first message", 1, 3);
        await ProduceChunkAsync("plain", 0, 1);
        await ProduceChunkAsync("second message", 1, 2);
        await ProduceChunkAsync("first message", 2, 3);
        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        receivedMessages.ShouldBe(["plain", "second message", "first message"]);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);
    }

    [Fact]
    public async Task Chunking_ShouldConsumeBothMessages_WhenSameKeyIsUsedOnTwoTopics()
    {
        TestingCollection<string?> receivedMessages = [];

        await RunConsumerAsync(
            _ =>
            {
            },
            builder => builder.AddDelegateSubscriber<IInboundEnvelope<TestEventOne>>(envelope =>
                receivedMessages.Add($"{((MqttConsumerEndpoint)envelope.Endpoint).Topic}: {envelope.Message!.ContentEventOne}")));

        await ProduceChunkAsync("message one", 0, 2, key: "same");
        await ProduceChunkAsync("message two", 0, 2, OtherTopicName, "same");
        await ProduceChunkAsync("message one", 1, 2, key: "same");
        await ProduceChunkAsync("message two", 1, 2, OtherTopicName, "same");
        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        receivedMessages.ShouldBe([$"{DefaultTopicName}: message one", $"{OtherTopicName}: message two"]);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(4, false)]
    [InlineData(4, true)]
    public async Task Chunking_ShouldMatchChunksByMessageKeyHeader_WhenChunkMessageIdIsMissing(
        int maxDegreeOfParallelism,
        bool areHeadersRenamed)
    {
        TestingCollection<string?> receivedMessages = [];

        await RunConsumerAsync(
            _ =>
            {
            },
            builder =>
            {
                builder.AddDelegateSubscriber<TestEventOne>(message => receivedMessages.Add(message.ContentEventOne));

                if (areHeadersRenamed)
                {
                    builder
                        .WithCustomHeaderName(DefaultMessageHeaders.ChunkIndex, "custom-index")
                        .WithCustomHeaderName(KafkaMessageHeaders.MessageKey, "custom-key");
                }
            },
            client => client.EnableParallelProcessing(maxDegreeOfParallelism));

        // Published by another client, since Silverback doesn't produce its internal headers
        using IMqttClient publisher = Host.ServiceProvider.GetRequiredService<IMqttNetClientFactory>().CreateClient();
        await publisher.ConnectAsync(
            new MqttClientOptionsBuilder().WithClientId("publisher").WithTcpServer("e2e-mqtt-broker").Build(),
            CancellationToken.None);

        for (int i = 0; i < 3; i++)
        {
            foreach (string content in new[] { "first message", "second message" })
            {
                MqttApplicationMessage chunk = new MqttApplicationMessageBuilder()
                    .WithTopic(DefaultTopicName)
                    .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
                    .WithPayload(ChunksHelper.SerializeAndSplitIntoChunks(content, 3)[i])
                    .WithUserProperty(areHeadersRenamed ? "custom-index" : "x-chunk-index", Encoding.UTF8.GetBytes($"{i}"))
                    .WithUserProperty("x-chunk-count", Encoding.UTF8.GetBytes("3"))
                    .WithUserProperty(areHeadersRenamed ? "custom-key" : "xx-message-key", Encoding.UTF8.GetBytes(content))
                    .Build();
                await publisher.PublishAsync(chunk, CancellationToken.None);
            }
        }

        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        receivedMessages.ShouldBe(["first message", "second message"], ignoreOrder: true);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);
    }

    [Theory]
    [InlineData("gap")]
    [InlineData("new first chunk")]
    [InlineData("new message made of single chunk")]
    public async Task Chunking_ShouldSkipIncompleteMessageWithoutApplyingErrorPolicies(string scenario)
    {
        TestingCollection<string?> receivedMessages = [];
        ISkipMessageErrorPolicyCallback callback = CreateSkipCallback();

        await RunConsumerAsync(
            endpoint => endpoint.OnError(policy => policy.Skip()),
            builder => builder
                .AddDelegateSubscriber<TestEventOne>(message => receivedMessages.Add(message.ContentEventOne))
                .AddSingletonErrorPolicyCallback(callback));

        await ProduceChunkAsync("incomplete", 0, 5, key: "same");
        await ProduceChunkAsync("incomplete", 1, 5, key: "same");
        await AsyncTestingUtil.WaitAsync(() => DefaultClientSession.GetPendingMessagesCount() == 2);

        switch (scenario)
        {
            case "gap":
                await ProduceChunkAsync("incomplete", 3, 5, key: "same");
                await AsyncTestingUtil.WaitAsync(() => DefaultClientSession.GetPendingMessagesCount() == 0);
                DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);
                await ProduceChunkAsync("incomplete", 4, 5, key: "same");
                break;
            case "new first chunk":
                await ProduceChunkAsync("complete", 0, 2, key: "same");
                await AsyncTestingUtil.WaitAsync(() => DefaultClientSession.GetPendingMessagesCount() == 1);
                DefaultClientSession.GetPendingMessagesCount().ShouldBe(1);
                await ProduceChunkAsync("complete", 1, 2, key: "same");
                break;
            default:
                await ProduceRawAsync(ChunksHelper.SerializeAndSplitIntoChunks("complete", 1)[0], GetRawChunkHeaders("same", 0, 1));
                break;
        }

        await ProduceChunkAsync("last", 0, 1);
        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        receivedMessages.ShouldBe(scenario == "gap" ? ["last"] : ["complete", "last"]);
        callback.ReceivedCalls().ShouldBeEmpty();
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);
    }

    [Fact]
    public async Task Chunking_ShouldSkipOnlyStrayChunks()
    {
        TestingCollection<string?> receivedMessages = [];
        ISkipMessageErrorPolicyCallback callback = CreateSkipCallback();

        await RunConsumerAsync(
            endpoint => endpoint.OnError(policy => policy.Skip()),
            builder => builder
                .AddDelegateSubscriber<TestEventOne>(message => receivedMessages.Add(message.ContentEventOne))
                .AddSingletonErrorPolicyCallback(callback));

        // Orphan chunk
        await ProduceChunkAsync("orphan", 2, 4);

        await ProduceChunkAsync("message", 0, 4);
        await ProduceChunkAsync("message", 1, 4);
        await ProduceChunkAsync("message", 2, 4);

        // Earlier chunk, negative index, without a key
        await ProduceChunkAsync("message", 1, 4);
        await ProduceRawAsync([1], GetRawChunkHeaders("message", -1, 4));
        await ProduceRawAsync([1], [.. GetRawChunkHeaders("", 0, 4).Skip(1)]);

        // The orphan chunk is acknowledged right away, the other stray chunks only after the incomplete message received before them
        await AsyncTestingUtil.WaitAsync(() => GetDefaultTopicMessages().Count == 7 && DefaultClientSession.GetPendingMessagesCount() == 6);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(6);

        // A repeated chunk is resolved with its message
        await ProduceChunkAsync("message", 2, 4);
        await ProduceChunkAsync("plain", 0, 1);
        await AsyncTestingUtil.WaitAsync(() => receivedMessages.Count == 1 && DefaultClientSession.GetPendingMessagesCount() == 8);
        receivedMessages.ShouldBe(["plain"]);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(8);

        // The last chunk is received twice
        await ProduceChunkAsync("message", 3, 4);
        await ProduceChunkAsync("message", 3, 4);
        await ProduceChunkAsync("last", 0, 1);
        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        receivedMessages.ShouldBe(["plain", "message", "last"]);
        callback.ReceivedCalls().ShouldBeEmpty();
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);
    }

    [Theory]
    [InlineData("other message failing")]
    [InlineData("chunk failing before being recognized")]
    public async Task Chunking_ShouldReplayIncompleteMessagesFromFirstChunk_WhenOtherDeliveryIsRetried(string scenario)
    {
        int failuresCount = 0;
        TestingCollection<string?> receivedMessages = [];

        await RunConsumerAsync(
            endpoint => endpoint.OnError(policy => policy.Retry(2)),
            builder => builder
                .AddDelegateSubscriber<TestEventOne>(Handle)
                .AddSingletonBrokerBehavior(new DelegateConsumerBehavior(BeforeRawSequencerSortIndex, HandleChunkAsync)));

        void Handle(TestEventOne message)
        {
            if (scenario == "other message failing" && message.ContentEventOne == "failing")
                FailTwice();

            receivedMessages.Add(message.ContentEventOne);
        }

        ValueTask HandleChunkAsync(ConsumerPipelineContext context, ConsumerBehaviorHandler next, CancellationToken cancellationToken)
        {
            if (scenario == "chunk failing before being recognized" &&
                context.Envelope.Headers.GetValue(MqttMessageHeaders.ChunkMessageId) == "failing" &&
                context.Envelope.Headers.GetValue<int>(DefaultMessageHeaders.ChunkIndex) == 1)
            {
                FailTwice();
            }

            return next(context, cancellationToken);
        }

        void FailTwice()
        {
            if (Interlocked.Increment(ref failuresCount) <= 2)
                throw new InvalidOperationException("Retry!");
        }

        await ProduceChunkAsync("first message", 0, 3);
        await ProduceChunkAsync("second message", 0, 3);
        await ProduceChunkAsync("first message", 1, 3);
        await ProduceChunkAsync("failing", 0, 2, OtherTopicName);
        await ProduceChunkAsync("failing", 1, 2, OtherTopicName);
        await AsyncTestingUtil.WaitAsync(() => receivedMessages.Count == 1 && DefaultClientSession.GetPendingMessagesCount() == 5);

        failuresCount.ShouldBeGreaterThanOrEqualTo(3);
        receivedMessages.ShouldBe(["failing"]);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(5);

        await ProduceChunkAsync("second message", 1, 3);
        await ProduceChunkAsync("second message", 2, 3);
        await ProduceChunkAsync("first message", 2, 3);
        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        receivedMessages.ShouldBe(["failing", "second message", "first message"]);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);
    }

    [Fact]
    public async Task Chunking_ShouldSkipOnlyFailingChunk_WhenChunkFailsBeforeBeingRecognized()
    {
        TestingCollection<string?> receivedMessages = [];
        ISkipMessageErrorPolicyCallback callback = CreateSkipCallback();

        await RunConsumerAsync(
            endpoint => endpoint.OnError(policy => policy.Skip()),
            builder => builder
                .AddDelegateSubscriber<TestEventOne>(message => receivedMessages.Add(message.ContentEventOne))
                .AddSingletonErrorPolicyCallback(callback)
                .AddSingletonBrokerBehavior(
                    new DelegateConsumerBehavior(
                        BeforeRawSequencerSortIndex,
                        (context, next, cancellationToken) =>
                            context.Envelope.Headers.GetValue(MqttMessageHeaders.ChunkMessageId) == "failing"
                                ? throw new InvalidOperationException("Skip!")
                                : next(context, cancellationToken))));

        await ProduceChunkAsync("message", 0, 2);
        await ProduceChunkAsync("failing", 1, 2);
        await AsyncTestingUtil.WaitAsync(() =>
            callback.ReceivedCalls().Any() && DefaultClientSession.GetPendingMessagesCount() == 2);
        await callback.Received(1).OnSkippingMessageAsync(Arg.Any<IInboundEnvelope>(), Arg.Any<Exception>());
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(2);

        await ProduceChunkAsync("message", 1, 2);
        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        receivedMessages.ShouldBe(["message"]);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);
    }

    [Fact]
    public async Task Chunking_ShouldReplayIncompleteMessage_WhenConsumerIsStoppedAndStarted()
    {
        TestingCollection<string?> receivedMessages = [];
        TransactionEventsTracker transactionEventsTracker = new();
        int handledChunksCount = 0;

        await RunConsumerAsync(
            _ =>
            {
            },
            builder => builder
                .AddDelegateSubscriber<TestEventOne>(message => receivedMessages.Add(message.ContentEventOne))
                .AddSingletonBrokerBehavior(transactionEventsTracker)
                .AddSingletonBrokerBehavior(CreateHandledBehavior(() => Interlocked.Increment(ref handledChunksCount))));

        IConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();

        await ProduceChunkAsync("message", 0, 3);
        await ProduceChunkAsync("message", 1, 3);
        await AsyncTestingUtil.WaitAsync(() => handledChunksCount == 2);

        await consumer.StopAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        transactionEventsTracker.Events.ShouldBe(["Aborting", "Aborted"]);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(2);

        await consumer.StartAsync();
        await ProduceChunkAsync("message", 2, 3);
        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        receivedMessages.ShouldBe(["message"]);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);
    }

    [Fact]
    public async Task Chunking_ShouldDropIncompleteMessageWithoutAcknowledging_WhenClientDisconnects()
    {
        TestingCollection<string?> receivedMessages = [];
        int handledChunksCount = 0;

        await RunConsumerAsync(
            _ =>
            {
            },
            builder => builder
                .AddDelegateSubscriber<TestEventOne>(message => receivedMessages.Add(message.ContentEventOne))
                .AddSingletonBrokerBehavior(CreateHandledBehavior(() => Interlocked.Increment(ref handledChunksCount))),
            client => client.RequestPersistentSession());

        IConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();

        await ProduceChunkAsync("message", 0, 3);
        await ProduceChunkAsync("message", 1, 3);
        await AsyncTestingUtil.WaitAsync(() => handledChunksCount == 2);
        await consumer.Client.DisconnectAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        DefaultClientSession.GetPendingMessagesCount().ShouldBe(2);

        await consumer.Client.ConnectAsync();
        await Helper.WaitUntilConnectedAsync();
        await ProduceChunkAsync("message", 2, 3);
        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        receivedMessages.ShouldBe(["message"]);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);
    }

    [Fact]
    public async Task Chunking_ShouldReplayIncompleteMessage_WhenConnectionIsLost()
    {
        MockedMqttClient? mockedClient = null;
        TestingCollection<string?> receivedMessages = [];
        int handledChunksCount = 0;

        await RunConsumerAsync(
            _ =>
            {
            },
            builder => builder
                .AddDelegateSubscriber<TestEventOne>(message => receivedMessages.Add(message.ContentEventOne))
                .AddSingletonBrokerBehavior(CreateHandledBehavior(() => Interlocked.Increment(ref handledChunksCount)))
                .Services.AddSingleton(CreateClientFactory),
            client => client.RequestPersistentSession());

        // Keeps the client created for the consumer, which is the first one
        IMqttNetClientFactory CreateClientFactory(IServiceProvider serviceProvider)
        {
            IMqttNetClientFactory factory = Substitute.For<IMqttNetClientFactory>();

            factory.CreateClient().Returns(_ =>
            {
                MockedMqttClient client = new(
                    serviceProvider.GetRequiredService<IInMemoryMqttBroker>(),
                    serviceProvider.GetRequiredService<IMockedMqttOptions>());
                mockedClient ??= client;

                return client;
            });

            return factory;
        }

        await ProduceChunkAsync("message", 0, 3);
        await ProduceChunkAsync("message", 1, 3);
        await AsyncTestingUtil.WaitAsync(() => handledChunksCount == 2);

        mockedClient.ShouldNotBeNull();
        mockedClient.Options!.ClientId.ShouldBe(DefaultClientId);
        Host.ServiceProvider.GetRequiredService<IInMemoryMqttBroker>().Disconnect(mockedClient);

        // Delivered with the first chunks once the client has reconnected
        await ProduceChunkAsync("message", 2, 3);
        await ProduceChunkAsync("last", 0, 1);
        await AsyncTestingUtil.WaitAsync(() => receivedMessages.Count == 2 && DefaultClientSession.GetPendingMessagesCount() == 0);

        receivedMessages.ShouldBe(["message", "last"]);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);
    }

    [Fact]
    public async Task Chunking_ShouldReplayMessage_WhenStopCancelsProcessing()
    {
        int tryCount = 0;
        TaskCompletionSource processingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ISkipMessageErrorPolicyCallback callback = Substitute.For<ISkipMessageErrorPolicyCallback>();

        await RunConsumerAsync(
            endpoint => endpoint.OnError(policy => policy.Skip()),
            builder => builder
                .AddDelegateSubscriber<TestEventOne, CancellationToken>(HandleAsync)
                .AddSingletonErrorPolicyCallback(callback));

        async Task HandleAsync(TestEventOne message, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref tryCount) > 1)
                return;

            processingStarted.TrySetResult();

            // The first attempt is canceled by the stop
            await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
        }

        IConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();

        for (int i = 0; i < 3; i++)
        {
            await ProduceChunkAsync("message", i, 3);
        }

        await processingStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await consumer.StopAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        callback.ReceivedCalls().ShouldBeEmpty();
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(3);

        await consumer.StartAsync();
        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        tryCount.ShouldBe(2);
        callback.ReceivedCalls().ShouldBeEmpty();
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task Chunking_ShouldReplayMessage_WhenProcessingFailsWhileStopping(int chunksCount)
    {
        TestingCollection<string?> receivedMessages = [];
        TaskCompletionSource processingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        await RunConsumerAsync(
            endpoint => endpoint.OnError(policy => policy.Skip()),
            builder => builder.AddDelegateSubscriber<TestEventOne, CancellationToken>(HandleAsync));

        async Task HandleAsync(TestEventOne message, CancellationToken cancellationToken)
        {
            receivedMessages.Add(message.ContentEventOne);

            if (receivedMessages.Count > 1)
                return;

            processingStarted.SetResult();
            await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

            throw new InvalidOperationException("Failed while stopping!");
        }

        IConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();

        for (int i = 0; i < chunksCount; i++)
        {
            await ProduceChunkAsync("message", i, chunksCount);
        }

        await processingStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await consumer.StopAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        DefaultClientSession.GetPendingMessagesCount().ShouldBe(chunksCount);

        await consumer.StartAsync();
        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        receivedMessages.ShouldBe(["message", "message"]);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Chunking_ShouldReplayMessageWithItsCustomSequence_WhenConsumerIsStoppedAndStarted(bool isStartingSequence)
    {
        TestingCollection<string?> streamedMessages = [];
        TestingCollection<string> receivedSequences = [];

        await RunConsumerAsync(
            _ =>
            {
            },
            builder => builder
                .AddTransientSequenceReader<TripletSequenceReader>()
                .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleSequenceAsync));

        async Task HandleSequenceAsync(IAsyncEnumerable<TestEventOne> sequence)
        {
            List<string?> messages = [];

            await foreach (TestEventOne message in sequence)
            {
                messages.Add(message.ContentEventOne);
                streamedMessages.Add(message.ContentEventOne);
            }

            receivedSequences.Add(string.Join(",", messages));
        }

        IConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();

        if (!isStartingSequence)
            await ProduceChunkAsync("other", 0, 1);

        await ProduceChunkAsync("chunked", 0, 3);
        await ProduceChunkAsync("chunked", 1, 3);
        await ProduceChunkAsync("chunked", 2, 3);

        if (isStartingSequence)
            await ProduceChunkAsync("other", 0, 1);

        string[] expectedMessages = isStartingSequence ? ["chunked", "other"] : ["other", "chunked"];
        await AsyncTestingUtil.WaitAsync(() => streamedMessages.Count == 2);
        streamedMessages.ShouldBe(expectedMessages);

        await consumer.StopAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        receivedSequences.ShouldBeEmpty();
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(4);

        await consumer.StartAsync();
        await ProduceChunkAsync("last", 0, 1);
        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        receivedSequences.ShouldBe([$"{expectedMessages[0]},{expectedMessages[1]},last"]);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);
    }

    // The incomplete sequence is acknowledged once its rollback is completed, which happens after the consumer is started again
    [Fact]
    public async Task Chunking_ShouldNotReplayMessage_WhenConsumerIsRestartedWhileAbortingItsTimedOutCustomSequence()
    {
        TimeSpan timeout = TimeSpan.FromSeconds(10);
        FakeTimeProvider timeProvider = new();
        TaskCompletionSource aborting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TestingCollection<string?> streamedMessages = [];
        LogEventsCollector logEventsCollector = new();

        await RunConsumerAsync(
            _ =>
            {
            },
            builder => builder
                .AddTransientSequenceReader<TripletSequenceReader>()
                .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>, ISilverbackContext>(HandleSequenceAsync)
                .Services
                .AddSingleton<TimeProvider>(timeProvider)
                .AddLogging(logging => logging.AddProvider(logEventsCollector).SetMinimumLevel(LogLevel.Trace)));

        async Task HandleSequenceAsync(IAsyncEnumerable<TestEventOne> sequence, ISilverbackContext context)
        {
            context.GetConsumerPipelineContext().TransactionManager.Aborting.AddHandler(async _ =>
            {
                aborting.TrySetResult();
                await released.Task.WaitAsync(TimeSpan.FromSeconds(30));
            });

            await foreach (TestEventOne message in sequence)
            {
                streamedMessages.Add(message.ContentEventOne);
            }
        }

        IConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();
        await ProduceChunkAsync("chunked", 0, 2);
        await ProduceChunkAsync("chunked", 1, 2);
        await AsyncTestingUtil.WaitAsync(() => streamedMessages.Count == 1, timeout);

        // The reader must be waiting for the message after the two chunks: it would otherwise wait for the sequence to be aborted, and the
        // restart would wait for it anyway
        await AsyncTestingUtil.WaitAsync(() => logEventsCollector.CountChannelReadings() == 3, timeout);
        logEventsCollector.CountChannelReadings().ShouldBe(3);

        // Advanced until elapsed, since the timeout might not be started yet
        await AsyncTestingUtil.WaitAsync(
            () =>
            {
                timeProvider.Advance(TimeSpan.FromHours(1));
                return aborting.Task.IsCompleted;
            },
            timeout);
        aborting.Task.IsCompleted.ShouldBeTrue();

        await consumer.StopAsync(false).AsTask().WaitAsync(timeout);
        await consumer.StartAsync().AsTask().WaitAsync(timeout);

        // Leave the time to consume the message again
        await AsyncTestingUtil.WaitAsync(() => streamedMessages.Count > 1, TimeSpan.FromMilliseconds(300));
        streamedMessages.ShouldBe(["chunked"]);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(2);

        released.SetResult();
        await Helper.WaitUntilAllMessagesAreConsumedAsync(timeout);

        streamedMessages.ShouldBe(["chunked"]);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Chunking_ShouldProcessBinaryMessageAsWhole(bool isStoppingBeforeReading)
    {
        TestingCollection<byte[]?> receivedContents = [];
        TaskCompletionSource processingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int tryCount = 0;

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
            .AddMqttClients(clients => clients
                .ConnectViaTcp("e2e-mqtt-broker")
                .AddClient(client => client
                    .WithClientId(DefaultClientId)
                    .Consume<BinaryMessage>(endpoint => endpoint
                        .ConsumeFrom(DefaultTopicName)
                        .WithAtLeastOnceQoS()
                        .OnError(policy => policy.Retry(1)))))
            .AddDelegateSubscriber<BinaryMessage, CancellationToken>(HandleAsync));

        async Task HandleAsync(BinaryMessage message, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref tryCount);
            processingStarted.TrySetResult();

            if (isStoppingBeforeReading)
            {
                await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                return;
            }

            byte[]? content = await message.Content.ReadAllAsync();

            if (tryCount == 1)
                throw new InvalidOperationException("Retry!");

            receivedContents.Add(content);
        }

        IConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();

        for (int i = 0; i < 3; i++)
        {
            await ProduceRawAsync([(byte)i, 42], GetRawChunkHeaders("message", i, 3));
        }

        await processingStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        if (isStoppingBeforeReading)
        {
            await consumer.StopAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);
            await consumer.StartAsync();
        }

        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        // Acknowledged even if it wasn't read, like a message that isn't chunked
        tryCount.ShouldBe(isStoppingBeforeReading ? 1 : 2);
        receivedContents.ShouldBe(isStoppingBeforeReading ? [] : [[0, 42, 1, 42, 2, 42]]);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);
    }

    [Fact]
    public async Task Chunking_ShouldAddMessageToStream_WhenStreamingIsAllowed()
    {
        TestingCollection<string?> receivedMessages = [];

        await RunConsumerAsync(
            endpoint => endpoint.AllowStreaming(),
            builder => builder.AddDelegateSubscriber<IMessageStreamEnumerable<TestEventOne>>(HandleAsync));

        async Task HandleAsync(IMessageStreamEnumerable<TestEventOne> stream)
        {
            await foreach (TestEventOne message in stream)
            {
                receivedMessages.Add(message.ContentEventOne);
            }
        }

        IConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();

        await ProduceChunkAsync("first", 0, 1);
        await ProduceChunkAsync("chunked", 0, 3);
        await ProduceChunkAsync("second", 0, 1);
        await ProduceChunkAsync("chunked", 1, 3);
        await ProduceChunkAsync("chunked", 2, 3);
        await ProduceChunkAsync("last", 0, 1);
        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        receivedMessages.ShouldBe(["first", "second", "chunked", "last"]);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Consuming);
    }

    [Fact]
    public async Task Chunking_ShouldAcknowledgeAllChunks_WhenMessageIsFiltered()
    {
        TestingCollection<string?> receivedMessages = [];

        await RunConsumerAsync(
            endpoint => endpoint.Filter(message => message?.ContentEventOne != "filtered"),
            builder => builder.AddDelegateSubscriber<TestEventOne>(message => receivedMessages.Add(message.ContentEventOne)));

        for (int i = 0; i < 3; i++)
        {
            await ProduceChunkAsync("filtered", i, 3);
        }

        await ProduceChunkAsync("last", 0, 1);
        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        receivedMessages.ShouldBe(["last"]);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task Chunking_ShouldProcessMessageOnce_WhenBehaviorCallsNextAgainAfterFailure(int chunksCount)
    {
        TestingCollection<string?> receivedMessages = [];
        ISkipMessageErrorPolicyCallback callback = CreateSkipCallback();

        await RunConsumerAsync(
            endpoint => endpoint.OnError(policy => policy.Skip()),
            builder => builder
                .AddDelegateSubscriber<TestEventOne>(Handle)
                .AddSingletonErrorPolicyCallback(callback)
                .AddSingletonBrokerBehavior(new DelegateConsumerBehavior(BeforeRawSequencerSortIndex, CallNextAgainAsync)));

        void Handle(TestEventOne message)
        {
            receivedMessages.Add(message.ContentEventOne);
            throw new InvalidOperationException("Failed!");
        }

        static async ValueTask CallNextAgainAsync(
            ConsumerPipelineContext context,
            ConsumerBehaviorHandler next,
            CancellationToken cancellationToken)
        {
            try
            {
                await next(context, cancellationToken);
            }
            catch (InvalidOperationException)
            {
                await next(context, cancellationToken);
            }
        }

        for (int i = 0; i < chunksCount; i++)
        {
            await ProduceChunkAsync("message", i, chunksCount);
        }

        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        // The last chunk isn't processed as if it was the message
        receivedMessages.ShouldBe(["message"]);
        callback.ReceivedCalls().ShouldBeEmpty();
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);
    }

    [Theory]
    [InlineData("deserialization", typeof(JsonException))]
    [InlineData("decryption", typeof(CryptographicException))]
    [InlineData("empty decrypted content", typeof(JsonException))]
    [InlineData("subscriber", typeof(InvalidOperationException))]
    public async Task Chunking_ShouldApplyErrorPoliciesOnceForAllChunks_WhenAssembledMessageFails(string failure, Type expectedExceptionType)
    {
        ISkipMessageErrorPolicyCallback callback = CreateSkipCallback();

        await RunConsumerAsync(
            endpoint =>
            {
                endpoint.OnError(policy => policy.Skip());

                if (failure is "decryption" or "empty decrypted content")
                    endpoint.DecryptUsingAes(AesEncryptionKey);
            },
            builder => builder
                .AddDelegateSubscriber<TestEventOne>(Handle)
                .AddSingletonErrorPolicyCallback(callback));

        static void Handle(TestEventOne message) => throw new InvalidOperationException("Failed!");

        // With encryption, the initialization vector is followed by an incomplete block, or by nothing
        byte[][] chunks = failure switch
        {
            "subscriber" => ChunksHelper.SerializeAndSplitIntoChunks("message", 3),
            "decryption" => [new byte[16], new byte[4], new byte[1]],
            "empty decrypted content" => [new byte[8], new byte[4], new byte[4]],
            _ => [[1, 2, 3], [4, 5, 6], [7]]
        };

        for (int i = 0; i < chunks.Length; i++)
        {
            await ProduceRawAsync(chunks[i], GetRawChunkHeaders("message", i, chunks.Length));
        }

        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        await callback.Received(1).OnSkippingMessageAsync(Arg.Any<IInboundEnvelope>(), Arg.Any<Exception>());
        callback.ReceivedCalls().Single().GetArguments()[1].ShouldBeOfType(expectedExceptionType);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);
    }

    [Theory]
    [InlineData("subscriber", 3, false)]
    [InlineData("subscriber", 1, false)]
    [InlineData("subscriber", 3, true)]
    [InlineData("deserialization", 3, false)]
    [InlineData("deserialization", 3, true)]
    public async Task MovePolicy_ShouldMoveChunkedMessageAsOne(string failure, int chunksCount, bool isEncrypted)
    {
        const string movedTopicName = "e2e/moved";
        TestingCollection<string?> movedMessages = [];

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
            .AddMqttClients(clients => clients
                .ConnectViaTcp("e2e-mqtt-broker")
                .AddClient(client => client
                    .WithClientId(DefaultClientId)
                    .Produce<TestEventThree>(endpoint => endpoint.ProduceTo(movedTopicName).WithAtLeastOnceQoS().EnableChunking(7))
                    .Consume<TestEventOne>(endpoint =>
                    {
                        endpoint
                            .ConsumeFrom(DefaultTopicName)
                            .WithAtLeastOnceQoS()
                            .OnError(policy => policy.MoveTo(movedTopicName));

                        if (isEncrypted)
                            endpoint.DecryptUsingAes(AesEncryptionKey);
                    }))
                .AddClient(client => client
                    .WithClientId("moved-client")
                    .Consume<TestEventOne>(endpoint => endpoint
                        .ConsumeFrom(movedTopicName)
                        .WithAtLeastOnceQoS())))
            .AddDelegateSubscriber<IInboundEnvelope<TestEventOne>>(Handle)
            .AddSingletonBrokerBehavior(
                new DelegateConsumerBehavior(
                    BrokerBehaviorsSortIndexes.Consumer.Deserializer - 1,
                    async (context, next, cancellationToken) =>
                    {
                        // Fails before the deserialization and after a part of the payload was read
                        if (failure == "deserialization" && context.Envelope.Endpoint.RawName == DefaultTopicName)
                        {
                            await context.Envelope.RawMessage!.ReadExactlyAsync(new byte[5], cancellationToken);
                            throw new InvalidOperationException("Move!");
                        }

                        await next(context, cancellationToken);
                    })));

        void Handle(IInboundEnvelope<TestEventOne> envelope)
        {
            if (envelope.Endpoint.RawName == DefaultTopicName)
                throw new InvalidOperationException("Move!");

            movedMessages.Add(envelope.Message!.ContentEventOne);
        }

        IProducer producer = Helper.GetProducer(client => client
            .ConnectViaTcp("e2e-mqtt-broker")
            .Produce<TestEventOne>(endpoint =>
            {
                endpoint
                    .ProduceTo(DefaultTopicName)
                    .WithAtLeastOnceQoS()
                    .EnableChunking(chunksCount == 1 ? 1000 : 16);

                if (isEncrypted)
                    endpoint.EncryptUsingAes(AesEncryptionKey);
            }));
        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "message to be moved" });
        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        if (chunksCount == 1)
            GetDefaultTopicMessages().Count.ShouldBe(1);
        else
            GetDefaultTopicMessages().Count.ShouldBeGreaterThan(2);

        movedMessages.ShouldBe(["message to be moved"]);
        IReadOnlyList<MqttApplicationMessage> movedChunks = Helper.GetMessages(movedTopicName);
        movedChunks.Count.ShouldBeGreaterThan(5);
        movedChunks.Select(chunk => GetUserProperty(chunk, DefaultMessageHeaders.ChunkIndex))
            .ShouldBe(Enumerable.Range(0, movedChunks.Count).Select(index => $"{index}"));
        movedChunks.Select(chunk => GetUserProperty(chunk, DefaultMessageHeaders.IsLastChunk))
            .ShouldBe([.. Enumerable.Repeat<string?>(null, movedChunks.Count - 1), "True"], StringComparer.OrdinalIgnoreCase);
        movedChunks.ShouldAllBe(chunk => chunk.UserProperties.Count(property => property.Name == DefaultMessageHeaders.ChunkIndex) == 1);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);
        Helper.GetClientSession("moved-client").GetPendingMessagesCount().ShouldBe(0);
    }

    [Fact]
    public async Task MovePolicy_ShouldStopConsumerWithoutAcknowledgingAnyChunk_WhenMoveFails()
    {
        int moveAttempts = 0;

        await RunConsumerAsync(
            endpoint => endpoint.OnError(policy => policy.MoveTo(
                "e2e/moved",
                movePolicy => movePolicy.Transform(_ =>
                {
                    Interlocked.Increment(ref moveAttempts);
                    throw new InvalidOperationException("Move failed.");
                }))),
            builder => builder.AddDelegateSubscriber<TestEventOne>(Handle),
            client => client
                .RequestPersistentSession()
                .Produce<TestEventThree>(endpoint => endpoint.ProduceTo("e2e/moved")));

        static void Handle(TestEventOne message) => throw new InvalidOperationException("Move!");

        IConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();

        await ProduceChunkAsync("message", 0, 2);
        await ProduceChunkAsync("message", 1, 2);
        await AsyncTestingUtil.WaitAsync(() => consumer.Client.Status == ClientStatus.Disconnected);

        consumer.Client.Status.ShouldBe(ClientStatus.Disconnected);
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);
        moveAttempts.ShouldBe(1);
        Helper.GetMessages("e2e/moved").ShouldBeEmpty();
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(2);
    }

    [Fact]
    public async Task Chunking_ShouldSkipIncompleteMessage_WhenTimeoutElapsesWhileWaitingForMessages()
    {
        FakeTimeProvider timeProvider = new();
        TaskCompletionSource releaseTaskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TestingCollection<string?> receivedMessages = [];
        ISkipMessageErrorPolicyCallback callback = CreateSkipCallback();

        await RunConsumerAsync(
            endpoint => endpoint
                .WithChunkTimeout(TimeSpan.FromMinutes(1))
                .OnError(policy => policy.Skip()),
            builder => builder
                .AddDelegateSubscriber<TestEventOne, CancellationToken>(HandleAsync)
                .AddSingletonErrorPolicyCallback(callback)
                .Services.AddSingleton<TimeProvider>(timeProvider));

        async Task HandleAsync(TestEventOne message, CancellationToken cancellationToken)
        {
            receivedMessages.Add(message.ContentEventOne);

            if (message.ContentEventOne == "slow")
                await releaseTaskCompletionSource.Task.WaitAsync(cancellationToken);
        }

        await ProduceChunkAsync("message", 0, 2);
        await ProduceChunkAsync("slow", 0, 1);
        await AsyncTestingUtil.WaitAsync(() => receivedMessages.Count == 1);

        // The time spent processing the other messages doesn't count, nor does it while the next chunk is already waiting
        timeProvider.Advance(TimeSpan.FromMinutes(5));
        await ProduceChunkAsync("message", 1, 2);
        releaseTaskCompletionSource.SetResult();
        await Helper.WaitUntilAllMessagesAreConsumedAsync();
        receivedMessages.ShouldBe(["slow", "message"]);

        await ProduceChunkAsync("incomplete", 0, 3);
        await ProduceChunkAsync("incomplete", 1, 3);
        await AsyncTestingUtil.WaitAsync(() => DefaultClientSession.GetPendingMessagesCount() == 2);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(2);

        // Advanced until elapsed, since the consumer might not be waiting yet
        await AsyncTestingUtil.WaitAsync(() =>
        {
            timeProvider.Advance(TimeSpan.FromSeconds(30));
            return DefaultClientSession.GetPendingMessagesCount() == 0;
        });

        DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);
        await ProduceChunkAsync("incomplete", 2, 3);
        await ProduceChunkAsync("last", 0, 1);
        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        receivedMessages.ShouldBe(["slow", "message", "last"]);
        callback.ReceivedCalls().ShouldBeEmpty();
    }

    [Fact]
    public async Task Chunking_ShouldProcessMessageInExecutionContextOfFirstChunk()
    {
        const string traceId = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";
        Guid unitOfWorkId = Guid.NewGuid();
        TestingCollection<string> firstChunkSpans = [];
        TestingCollection<string> processingActivities = [];
        TestingCollection<string> savedMessages = [];

        await RunConsumerAsync(
            _ =>
            {
            },
            builder => builder
                .AddDelegateSubscriber<TestEventOne, ISilverbackContext>(Handle)
                .AddSingletonBrokerBehavior(new DelegateConsumerBehavior(BeforeRawSequencerSortIndex, EnlistUnitOfWorkAsync)));

        // Enlisted by the first chunk only, whose context is the one of the message
        ValueTask EnlistUnitOfWorkAsync(ConsumerPipelineContext context, ConsumerBehaviorHandler next, CancellationToken cancellationToken)
        {
            if (context.Envelope.Headers.GetValue(DefaultMessageHeaders.ChunkIndex) == "0")
            {
                List<string> unitOfWork = [];
                context.SilverbackContext.SetObject(unitOfWorkId, unitOfWork);
                context.TransactionManager.Committing.AddHandler(_ =>
                {
                    unitOfWork.ForEach(savedMessages.Add);
                    return ValueTask.CompletedTask;
                });
                firstChunkSpans.Add(Activity.Current!.SpanId.ToString());
            }

            return next(context, cancellationToken);
        }

        void Handle(TestEventOne message, ISilverbackContext silverbackContext)
        {
            silverbackContext.GetObject<List<string>>(unitOfWorkId).Add(message.ContentEventOne!);
            Activity activity = Activity.Current!;
            processingActivities.Add($"{activity.TraceId} {activity.ParentSpanId} {activity.GetBaggageItem("tenant")}");
        }

        byte[][] chunks = ChunksHelper.SerializeAndSplitIntoChunks("message", 3);

        for (int i = 0; i < chunks.Length; i++)
        {
            await ProduceRawAsync(
                chunks[i],
                [
                    .. GetRawChunkHeaders("message", i, chunks.Length),
                    new MessageHeader(DefaultMessageHeaders.TraceId, traceId),
                    new MessageHeader(DefaultMessageHeaders.TraceBaggage, "tenant=acme")
                ]);
        }

        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        savedMessages.ShouldBe(["message"]);
        processingActivities.ShouldBe([$"0af7651916cd43dd8448eb211c80319c {firstChunkSpans.Single()} acme"]);
    }

    [Fact]
    public async Task Chunking_ShouldReadPayloadWhileProcessingChunk()
    {
        TestingCollection<string?> receivedMessages = [];

        await RunConsumerAsync(
            _ =>
            {
            },
            builder => builder
                .AddDelegateSubscriber<TestEventOne>(message => receivedMessages.Add(message.ContentEventOne))
                .AddSingletonBrokerBehavior(new DelegateConsumerBehavior(BeforeRawSequencerSortIndex, DecompressAsync)));

        static async ValueTask DecompressAsync(
            ConsumerPipelineContext context,
            ConsumerBehaviorHandler next,
            CancellationToken cancellationToken)
        {
            // Disposed as soon as the chunk is handled
            await using GZipStream payload = new(context.Envelope.RawMessage!, CompressionMode.Decompress);
            context.Envelope = context.Envelope.CloneReplacingRawMessage(payload);
            await next(context, cancellationToken);
        }

        byte[][] chunks = ChunksHelper.SerializeAndSplitIntoChunks("message", 3);

        for (int i = 0; i < chunks.Length; i++)
        {
            using MemoryStream compressedChunk = new();

            await using (GZipStream gzipStream = new(compressedChunk, CompressionMode.Compress, true))
                await gzipStream.WriteAsync(chunks[i]);

            await ProduceRawAsync(compressedChunk.ToArray(), GetRawChunkHeaders("message", i, chunks.Length));
        }

        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        receivedMessages.ShouldBe(["message"]);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);
    }

    [Fact]
    public async Task Chunking_ShouldStopConsumerWithoutAcknowledging_WhenSkippingIncompleteMessageFails()
    {
        TestingCollection<string?> receivedMessages = [];
        ISkipMessageErrorPolicyCallback callback = CreateSkipCallback();

        await RunConsumerAsync(
            endpoint => endpoint.OnError(policy => policy.Skip()),
            builder => builder
                .AddDelegateSubscriber<TestEventOne>(message => receivedMessages.Add(message.ContentEventOne))
                .AddSingletonErrorPolicyCallback(callback)
                .AddSingletonBrokerBehavior(
                    new DelegateConsumerBehavior(
                        BeforeRawSequencerSortIndex,
                        (context, next, cancellationToken) =>
                        {
                            context.TransactionManager.Skipping.AddHandler(_ => throw new InvalidOperationException("Not skippable!"));
                            return next(context, cancellationToken);
                        })),
            client => client.RequestPersistentSession());

        IConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();

        await ProduceChunkAsync("message", 0, 4);
        await ProduceChunkAsync("message", 1, 4);
        await ProduceChunkAsync("message", 3, 4);
        await AsyncTestingUtil.WaitAsync(() => consumer.Client.Status == ClientStatus.Disconnected);

        consumer.Client.Status.ShouldBe(ClientStatus.Disconnected);
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);
        receivedMessages.ShouldBeEmpty();
        callback.ReceivedCalls().ShouldBeEmpty();
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(3);
    }

    // Notifies that the message left the pipeline, e.g. because the chunk was collected
    private static DelegateConsumerBehavior CreateHandledBehavior(Action onHandled) =>
        new(
            BrokerBehaviorsSortIndexes.Consumer.FatalExceptionLogger - 1,
            async (context, next, cancellationToken) =>
            {
                await next(context, cancellationToken);
                onHandled.Invoke();
            });

    private static ISkipMessageErrorPolicyCallback CreateSkipCallback()
    {
        ISkipMessageErrorPolicyCallback callback = Substitute.For<ISkipMessageErrorPolicyCallback>();
        callback.OnSkippingMessageAsync(Arg.Any<IInboundEnvelope>(), Arg.Any<Exception>()).Returns(Task.CompletedTask);
        return callback;
    }

    private async Task RunConsumerAsync(
        Action<MqttConsumerEndpointConfigurationBuilder<TestEventOne>> configureEndpoint,
        Action<SilverbackBuilder> configure,
        Action<MqttClientConfigurationBuilder>? configureClient = null) =>
        await Host.ConfigureServicesAndRunAsync(services =>
        {
            SilverbackBuilder builder = services
                .AddLogging()
                .AddSilverback()
                .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
                .AddMqttClients(clients => clients
                    .ConnectViaTcp("e2e-mqtt-broker")
                    .AddClient(client =>
                    {
                        client
                            .WithClientId(DefaultClientId)
                            .Consume<TestEventOne>(endpoint =>
                            {
                                endpoint.ConsumeFrom(DefaultTopicName, OtherTopicName).WithAtLeastOnceQoS();
                                configureEndpoint.Invoke(endpoint);
                            });

                        configureClient?.Invoke(client);
                    }));

            configure.Invoke(builder);
        });

    private ValueTask ProduceChunkAsync(
        string content,
        int chunkIndex,
        int chunksCount,
        string topicName = DefaultTopicName,
        string? key = null) =>
        ProduceRawAsync(
            ChunksHelper.SerializeAndSplitIntoChunks(content, chunksCount)[chunkIndex],
            chunksCount == 1 ? [] : GetRawChunkHeaders(key ?? content, chunkIndex, chunksCount),
            topicName);

    private async ValueTask ProduceRawAsync(byte[] payload, IReadOnlyCollection<MessageHeader> headers, string topicName = DefaultTopicName)
    {
        IProducer producer = Helper.GetProducer(client => client
            .ConnectViaTcp("e2e-mqtt-broker")
            .Produce<object>(endpoint => endpoint.ProduceTo(topicName).WithAtLeastOnceQoS()));

        await producer.RawProduceAsync(payload, headers);
    }
}
