// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Confluent.Kafka;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Messages;
using Silverback.Tests.Integration.E2E.TestTypes;
using Silverback.Tests.Integration.E2E.TestTypes.Messages;
using Xunit;

namespace Silverback.Tests.Integration.E2E.Kafka;

public partial class SeekAndPauseTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task Seek_ShouldNotCommitOpenBatch(bool isIndependent, bool isSwallowingCancellation)
    {
        ConcurrentQueue<string> batches = new();
        await RunAsync<IAsyncEnumerable<TestEventOne>>(
            HandleBatchAsync,
            consumer => isIndependent ? consumer : consumer.ProcessAllPartitionsTogether(),
            endpoint => endpoint.EnableBatchProcessing(4));

        async Task HandleBatchAsync(IAsyncEnumerable<TestEventOne> batch, CancellationToken cancellationToken)
        {
            List<string> contents = [];

            try
            {
                await foreach (TestEventOne message in batch.WithCancellation(cancellationToken))
                {
                    contents.Add(message.ContentEventOne!);

                    if (contents.Count == 3)
                        _processingStarted.TrySetResult();
                }

                batches.Enqueue(string.Join(",", contents));
            }
            catch (OperationCanceledException)
            {
                batches.Enqueue("canceled");

                if (!isSwallowingCancellation)
                    throw;
            }
        }

        await ProduceAsync("0", "1", "2");
        await _processingStarted.Task.WaitAsync(Timeout);

        Consumer.Seek(new TopicPartitionOffset(DefaultTopicName, 0, 1));

        await WaitUntilAsync(() => !batches.IsEmpty);
        await Task.Delay(200);
        CommittedOffsetsCount.ShouldBe(0);

        await ProduceAsync("3", "4");
        await WaitUntilAsync(() => CommittedOffsetsCount == 5);
        batches.ShouldBe(["canceled", "1,2,3,4"]);
    }

    [Theory]
    [InlineData("subscriber")]
    [InlineData("seek")]
    [InlineData("stop,seek,start")]
    [InlineData("stop,start,seek")]
    public async Task Seek_ShouldNotCommitBatch_WhenLastMessageIsBeingProcessed(string steps)
    {
        TopicPartition partition = new(DefaultTopicName, 0);
        ConcurrentQueue<string> batches = new();
        await RunAsync<IAsyncEnumerable<TestEventOne>>(HandleBatchAsync, configureEndpoint: endpoint => endpoint.EnableBatchProcessing(2));

        // Doesn't use the token: only the batch tells that it must not be completed
        async Task HandleBatchAsync(IAsyncEnumerable<TestEventOne> batch, CancellationToken cancellationToken)
        {
            List<string> contents = [];

            try
            {
                await foreach (TestEventOne message in batch)
                {
                    contents.Add(message.ContentEventOne!);

                    if (contents.Count != 2 || _processingStarted.Task.IsCompleted)
                        continue;

                    if (steps == "subscriber")
                        PauseAndSeek();

                    _processingStarted.SetResult();
                    await WaitForReleaseAsync();
                }

                batches.Enqueue(string.Join(",", contents));
            }
            catch (OperationCanceledException)
            {
                batches.Enqueue("canceled");
            }
        }

        // Paused, for the sought messages not to be committed right after
        void PauseAndSeek()
        {
            Consumer.Pause([partition]);
            Consumer.Seek(new TopicPartitionOffset(partition, 0));
        }

        await ProduceAsync("0", "1");
        await _processingStarted.Task.WaitAsync(Timeout);

        foreach (string step in steps.Split(','))
        {
            if (step == "seek")
                PauseAndSeek();
            else if (step == "stop")
                await Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);
            else if (step == "start")
                await Consumer.StartAsync().AsTask().WaitAsync(Timeout);
        }

        _releaseProcessing.SetResult();
        await WaitUntilAsync(() => !batches.IsEmpty);
        await Task.Delay(200);
        CommittedOffsetsCount.ShouldBe(0);

        Consumer.Resume([partition]);
        await WaitUntilAsync(() => CommittedOffsetsCount == 2);
        batches.ShouldBe(["canceled", "0,1"]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public async Task Seek_ShouldDeliverSoughtMessageNext_WhenConsumerIsStoppedWithOpenBatch(int soughtOffset)
    {
        await RunAsync<IAsyncEnumerable<TestEventOne>>(HandleBatchAsync, configureEndpoint: endpoint => endpoint.EnableBatchProcessing(2));

        async Task HandleBatchAsync(IAsyncEnumerable<TestEventOne> batch, CancellationToken cancellationToken)
        {
            await foreach (TestEventOne message in batch)
            {
                _received.Enqueue(message.ContentEventOne!);
            }
        }

        await ProduceAsync("0", "1", "2");
        await WaitUntilAsync(() => _received.Count == 3 && CommittedOffsetsCount == 2);
        await Consumer.StopAsync().AsTask().WaitAsync(Timeout);
        await ProduceAsync("3", "4");

        Consumer.Seek(new TopicPartitionOffset(DefaultTopicName, 0, soughtOffset));
        await Consumer.StartAsync().AsTask().WaitAsync(Timeout);

        await WaitForMessagesAsync(["0", "1", "2", .. GetContents(soughtOffset, 4)]);
        await WaitUntilAsync(() => CommittedOffsetsCount == (soughtOffset == 0 ? 4 : 5));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Seek_ShouldNotCommitBatch_WhenMaxWaitTimeElapsedWhileProcessing(bool isEnumerating)
    {
        TopicPartition partition = new(DefaultTopicName, 0);
        ConcurrentQueue<string> batches = new();
        await RunAsync<IAsyncEnumerable<TestEventOne>>(
            HandleBatchAsync,
            configureEndpoint: endpoint => endpoint.EnableBatchProcessing(10, TimeSpan.FromMilliseconds(300)));

        async Task HandleBatchAsync(IAsyncEnumerable<TestEventOne> batch, CancellationToken cancellationToken)
        {
            List<string> contents = [];

            try
            {
                // Either the only message isn't pulled yet, or it's being processed
                if (!isEnumerating)
                    await HoldAsync();

                await foreach (TestEventOne message in batch)
                {
                    contents.Add(message.ContentEventOne!);

                    if (isEnumerating)
                        await HoldAsync();
                }

                batches.Enqueue(string.Join(",", contents));
            }
            catch (OperationCanceledException)
            {
                batches.Enqueue("canceled");
            }
        }

        async Task HoldAsync()
        {
            if (_processingStarted.TrySetResult())
                await WaitForReleaseAsync();
        }

        await ProduceAsync("0");
        await _processingStarted.Task.WaitAsync(Timeout);
        await Task.Delay(600);

        Consumer.Pause([partition]);
        Consumer.Seek(new TopicPartitionOffset(partition, 0));
        _releaseProcessing.SetResult();
        await WaitUntilAsync(() => !batches.IsEmpty);
        await Task.Delay(200);
        long committedOffsetsCount = CommittedOffsetsCount;

        Consumer.Resume([partition]);
        await WaitUntilAsync(() => batches.Count == 2);
        await WaitUntilAsync(() => CommittedOffsetsCount == 1);
        batches.Last().ShouldBe("0");

        // Committed only if the subscriber enumerated the whole batch before the seek
        committedOffsetsCount.ShouldBe(0);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(4, false)]
    [InlineData(4, true)]
    public async Task Seek_ShouldRestartStreamFromSoughtMessage(int soughtOffset, bool isPassingToken)
    {
        int streamsCount = 0;
        await RunAsync<IAsyncEnumerable<TestEventOne>>(HandleStreamAsync, configureEndpoint: endpoint => endpoint.AllowStreaming());

        async Task HandleStreamAsync(IAsyncEnumerable<TestEventOne> stream, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref streamsCount);

            await foreach (TestEventOne message in stream.WithCancellation(isPassingToken ? cancellationToken : CancellationToken.None))
            {
                _received.Enqueue(message.ContentEventOne!);

                if (message.ContentEventOne == "2" && _processingStarted.TrySetResult())
                    await WaitForReleaseAsync();
            }
        }

        await ProduceAsync("0", "1", "2", "3", "4", "5");
        await _processingStarted.Task.WaitAsync(Timeout);

        Consumer.Seek(new TopicPartitionOffset(DefaultTopicName, 0, soughtOffset));
        _releaseProcessing.SetResult();

        await WaitForMessagesAsync(["0", "1", "2", .. GetContents(soughtOffset, 5)]);
        streamsCount.ShouldBe(2);
        Consumer.Client.Status.ShouldBe(ClientStatus.Initialized);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Seek_ShouldNotCommitChunkedMessage_WhenPartlyReceived(bool isBinary)
    {
        byte[] content = isBinary
            ? BytesUtil.GetRandomBytes(30)
            : Encoding.UTF8.GetBytes("""{ "ContentEventOne": "chunked" }""");
        string expected = isBinary ? Convert.ToHexString(content) : "chunked";
        int chunkSize = (content.Length + 2) / 3;
        int processedChunks = 0;

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(1)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .AutoResetOffsetToEarliest()
                    .DisableAutoCommit()
                    .CommitOffsetEach(1)
                    .Consume(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddDelegateSubscriber<TestEventOne>(message => _received.Enqueue(message.ContentEventOne!))
            .AddDelegateSubscriber<BinaryMessage, CancellationToken>(HandleBinaryMessageAsync));

        async Task HandleBinaryMessageAsync(BinaryMessage message, CancellationToken cancellationToken)
        {
            byte[] buffer = new byte[chunkSize];
            List<byte> received = [];

            int length;

            while ((length = await message.Content!.ReadAsync(buffer, cancellationToken)) > 0)
            {
                received.AddRange(buffer.Take(length));
                Interlocked.Increment(ref processedChunks);
            }

            _received.Enqueue(Convert.ToHexString([.. received]));
        }

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);

        await ProduceChunkAsync(0);
        await ProduceChunkAsync(1);
        await WaitUntilAsync(() => processedChunks == (isBinary ? 2 : 0));

        // Enough for the buffered chunks to be read as well
        await Task.Delay(200);

        Consumer.Seek(new TopicPartitionOffset(DefaultTopicName, 0, 0));
        await Task.Delay(300);
        CommittedOffsetsCount.ShouldBe(0);

        // The chunks after the committed offset wouldn't be enough to consume the message
        await Consumer.TriggerReconnectAsync().AsTask().WaitAsync(Timeout);
        await ProduceChunkAsync(2);
        await WaitUntilAsync(() => CommittedOffsetsCount == 3);
        _received.ShouldBe([expected]);

        ValueTask<IBrokerMessageIdentifier?> ProduceChunkAsync(int index) =>
            producer.RawProduceAsync(
                [.. content.Skip(index * chunkSize).Take(chunkSize)],
                HeadersHelper.GetChunkHeaders("1", index, 3, isBinary ? typeof(BinaryMessage) : typeof(TestEventOne)));
    }

    [Theory]
    [InlineData("seek")]
    [InlineData("stop")]
    public async Task ChunkedMessage_ShouldBeCommittedUnlessSought_WhenLastChunkIsBeingProcessed(string ending)
    {
        TopicPartition partition = new(DefaultTopicName, 0);
        TaskCompletionSource canceled = NewSignal();

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(1)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .AutoResetOffsetToEarliest()
                    .DisableAutoCommit()
                    .CommitOffsetEach(1)
                    .Consume<BinaryMessage>(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddDelegateSubscriber<BinaryMessage, CancellationToken>(HandleBinaryMessageAsync));

        // Doesn't use the token to read: only the stream tells that the message must not be completed
        async Task HandleBinaryMessageAsync(BinaryMessage message, CancellationToken cancellationToken)
        {
            byte[] buffer = new byte[10];
            int totalLength = 0;
            cancellationToken.Register(() => canceled.TrySetResult());

            try
            {
                int length;

                while ((length = await message.Content!.ReadAsync(buffer, CancellationToken.None)) > 0)
                {
                    totalLength += length;

                    if (totalLength == 30 && _processingStarted.TrySetResult())
                        await WaitForReleaseAsync();
                }

                _received.Enqueue("completed");
            }
            catch (OperationCanceledException)
            {
                _received.Enqueue("canceled");
                throw;
            }
        }

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);
        byte[] content = BytesUtil.GetRandomBytes(30);

        for (int i = 0; i < 3; i++)
        {
            await producer.RawProduceAsync([.. content.Skip(i * 10).Take(10)], HeadersHelper.GetChunkHeaders("1", i, 3, typeof(BinaryMessage)));
        }

        await _processingStarted.Task.WaitAsync(Timeout);
        Task stopping = Task.CompletedTask;

        if (ending == "seek")
        {
            Consumer.Pause([partition]);
            Consumer.Seek(new TopicPartitionOffset(partition, 0));
        }
        else
        {
            stopping = Consumer.StopAsync().AsTask();
        }

        await canceled.Task.WaitAsync(Timeout);
        _releaseProcessing.SetResult();
        await stopping.WaitAsync(Timeout);
        await WaitUntilAsync(() => !_received.IsEmpty);

        if (ending == "stop")
        {
            _received.ShouldBe(["completed"]);
            await AsyncTestingUtil.WaitAsync(() => CommittedOffsetsCount == 3);
            CommittedOffsetsCount.ShouldBe(3);

            return;
        }

        await Task.Delay(200);
        CommittedOffsetsCount.ShouldBe(0);
        Consumer.Resume([partition]);
        await WaitUntilAsync(() => CommittedOffsetsCount == 3);
        _received.ShouldBe(["canceled", "completed"]);
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("reconnect")]
    public async Task Batch_ShouldBeCommitted_WhenLastMessageIsBeingProcessedWhileStopping(string trigger)
    {
        TaskCompletionSource canceled = NewSignal();
        await RunAsync<IAsyncEnumerable<TestEventOne>>(HandleBatchAsync, configureEndpoint: endpoint => endpoint.EnableBatchProcessing(2));

        async Task HandleBatchAsync(IAsyncEnumerable<TestEventOne> batch, CancellationToken cancellationToken)
        {
            cancellationToken.Register(() => canceled.TrySetResult());

            await foreach (TestEventOne message in batch)
            {
                _received.Enqueue(message.ContentEventOne!);

                if (message.ContentEventOne == "1" && _processingStarted.TrySetResult())
                    await WaitForReleaseAsync();
            }

            _received.Enqueue("completed");
        }

        await ProduceAsync("0", "1");
        await _processingStarted.Task.WaitAsync(Timeout);

        Task stopping = trigger == "stop" ? Consumer.StopAsync().AsTask() : Consumer.TriggerReconnectAsync().AsTask();
        await canceled.Task.WaitAsync(Timeout);
        _releaseProcessing.SetResult();
        await stopping.WaitAsync(Timeout);

        await WaitForMessagesAsync("0", "1", "completed");
        await WaitUntilAsync(() => CommittedOffsetsCount == 2);
    }
}
