// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using Silverback.Configuration;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Messages;
using Silverback.Tests.Integration.E2E.TestTypes;
using Silverback.Tests.Integration.E2E.TestTypes.Logging;
using Silverback.Util;
using Xunit;

namespace Silverback.Tests.Integration.E2E.Mqtt;

public partial class ChunkingTests
{
    // The chunks are rejected when the batch size is greater than 1
    public static TheoryData<string, bool, EndingSequenceState, bool> EndingScenarios
    {
        get
        {
            (bool IsBatch, EndingSequenceState State)[] sequences =
            [
                (true, EndingSequenceState.LastMessageBeingProcessed),
                (true, EndingSequenceState.CompleteBySize),
                (true, EndingSequenceState.CompletingByMaxWaitTime),
                (false, EndingSequenceState.Pending),
                (false, EndingSequenceState.LastMessageBeingProcessed),
                (false, EndingSequenceState.CompleteBySize)
            ];

            TheoryData<string, bool, EndingSequenceState, bool> data = [];

            foreach ((bool isBatch, EndingSequenceState state) in sequences)
            {
                foreach (string trigger in (string[])["stop", "disconnect"])
                {
                    data.Add(trigger, isBatch, state, false);
                    data.Add(trigger, isBatch, state, true);
                }
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(EndingScenarios))]
    public async Task Chunking_ShouldNotWaitForMissingChunksNorAcknowledge_WhenEndingWhileSequenceIsProcessed(
        string trigger,
        bool isBatch,
        EndingSequenceState state,
        bool isExceptionSwallowed)
    {
        TimeSpan timeout = TimeSpan.FromSeconds(10);
        LogEventsCollector logEventsCollector = new();
        int size = isBatch ? 1 : 3;
        int messagesCount = state == EndingSequenceState.Pending ? size - 1 : size;
        string[] messages = [.. Enumerable.Range(1, messagesCount).Select(i => $"Message {i}")];
        BlockingSequenceSubscriber subscriber = new(state, messages.Length, isExceptionSwallowed);
        int handledMessagesCount = 0;

        await Host.ConfigureServicesAndRunAsync(services =>
        {
            SilverbackBuilder builder = services
                .AddLogging(logging => logging.AddProvider(logEventsCollector).SetMinimumLevel(LogLevel.Trace))
                .AddSilverback()
                .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
                .AddMqttClients(clients => clients
                    .ConnectViaTcp("e2e-mqtt-broker")
                    .AddClient(client => client
                        .WithClientId(DefaultClientId)
                        .RequestPersistentSession()
                        .Consume<BinaryMessage>(endpoint =>
                        {
                            endpoint.ConsumeFrom(DefaultTopicName).WithAtLeastOnceQoS();

                            if (isBatch)
                            {
                                endpoint.EnableBatchProcessing(
                                    size,
                                    state == EndingSequenceState.CompletingByMaxWaitTime ? TimeSpan.FromMilliseconds(300) : null);
                            }
                        })))
                .AddDelegateSubscriber<IAsyncEnumerable<BinaryMessage>, CancellationToken>(subscriber.HandleAsync)
                .AddSingletonBrokerBehavior(CreateHandledBehavior(() => Interlocked.Increment(ref handledMessagesCount)));

            if (!isBatch)
                builder.AddTransientSequenceReader<TripletSequenceReader>();
        });

        IConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();

        // The reader is held back while the last message of the sequence is processed, so the chunk is received before
        await ProduceLongMessageChunkAsync(0);
        await AsyncTestingUtil.WaitAsync(() => handledMessagesCount == 1);
        handledMessagesCount.ShouldBe(1);

        await ProduceMessagesAsync(messages);
        await subscriber.Blocked.WaitAsync(timeout);

        if (state == EndingSequenceState.CompletingByMaxWaitTime)
        {
            await AsyncTestingUtil.WaitAsync(() => logEventsCollector.ContainsSequenceCompleting("BatchSequence"));
            logEventsCollector.ContainsSequenceCompleting("BatchSequence").ShouldBeTrue();
        }

        // The chunk timeout is much longer
        Task ending = trigger == "stop" ? consumer.StopAsync().AsTask() : consumer.Client.DisconnectAsync().AsTask();
        await ending.WaitAsync(timeout);

        Exception? exception = await subscriber.FirstSequenceHandled.WaitAsync(timeout);
        exception.ShouldBeAssignableTo<OperationCanceledException>();

        // Nothing is acknowledged before the first chunk, and the error policies aren't applied (they would disconnect)
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(messages.Length + 1);
        logEventsCollector.ContainsProcessingFatalError().ShouldBeFalse();
        logEventsCollector.Count(IntegrationLogEvents.SequenceProcessingError.EventId).ShouldBe(0);

        if (trigger == "stop")
            await consumer.StartAsync();
        else
            await consumer.Client.ConnectAsync();

        await Helper.WaitUntilConnectedAsync();

        for (int i = 1; i < 3; i++)
        {
            await ProduceLongMessageChunkAsync(i);
        }

        // A completing or complete sequence is committed if the subscriber swallows the cancellation. Its acknowledgments are held back by
        // the first chunk: they survive a stop, but not a disconnection.
        bool isCommitted =
            isExceptionSwallowed && state is EndingSequenceState.CompleteBySize or EndingSequenceState.CompletingByMaxWaitTime;

        // Fill the last sequence
        string[] replayedMessages = isCommitted && trigger == "stop" ? [] : messages;
        int fillersCount = (size - ((replayedMessages.Length + 1) % size)) % size;
        string[] fillers = [.. Enumerable.Range(1, fillersCount).Select(i => $"Filler {i}")];
        await ProduceMessagesAsync(fillers);

        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        subscriber.ProcessedMessages.ShouldBe([.. replayedMessages, "Long message", .. fillers], ignoreOrder: true);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);

        ValueTask ProduceLongMessageChunkAsync(int index) =>
            ProduceRawAsync(Encoding.UTF8.GetBytes("Long message").Chunk(5).ElementAt(index), GetRawChunkHeaders("long", index, 3));

        async Task ProduceMessagesAsync(IEnumerable<string> contents)
        {
            foreach (string content in contents)
            {
                await ProduceRawAsync(Encoding.UTF8.GetBytes(content), []);
            }
        }
    }

    [Theory]
    [InlineData("stop", false, false)]
    [InlineData("stop", false, true)]
    [InlineData("stop", true, false)]
    [InlineData("stop", true, true)]
    [InlineData("disconnect", false, false)]
    [InlineData("disconnect", false, true)]
    [InlineData("disconnect", true, false)]
    [InlineData("disconnect", true, true)]
    public async Task Chunking_ShouldNotWaitForMissingChunksNorAcknowledge_WhenEndingWhileStreamIsOpen(
        string trigger,
        bool isMessageBeingProcessed,
        bool isExceptionSwallowed)
    {
        TimeSpan timeout = TimeSpan.FromSeconds(10);
        LogEventsCollector logEventsCollector = new();
        TestingCollection<string> processedMessages = [];
        TaskCompletionSource messageReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<Exception?> firstStreamHandled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int handledMessagesCount = 0;

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging(logging => logging.AddProvider(logEventsCollector).SetMinimumLevel(LogLevel.Trace))
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
            .AddMqttClients(clients => clients
                .ConnectViaTcp("e2e-mqtt-broker")
                .AddClient(client => client
                    .WithClientId(DefaultClientId)
                    .RequestPersistentSession()
                    .Consume<BinaryMessage>(endpoint => endpoint
                        .ConsumeFrom(DefaultTopicName)
                        .WithAtLeastOnceQoS()
                        .AllowStreaming())))
            .AddDelegateSubscriber<IAsyncEnumerable<BinaryMessage>, CancellationToken>(HandleStreamAsync)
            .AddSingletonBrokerBehavior(CreateHandledBehavior(() => Interlocked.Increment(ref handledMessagesCount))));

        async Task HandleStreamAsync(IAsyncEnumerable<BinaryMessage> stream, CancellationToken cancellationToken)
        {
            try
            {
                await foreach (BinaryMessage message in stream)
                {
                    if (messageReceived.TrySetResult() && isMessageBeingProcessed)
                        await Task.Delay(Timeout.Infinite, cancellationToken);

                    processedMessages.Add(Encoding.UTF8.GetString((await message.Content.ReadAllAsync())!));
                }
            }
            catch (Exception exception)
            {
                firstStreamHandled.TrySetResult(exception);

                if (!isExceptionSwallowed)
                    throw;
            }
        }

        IConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();

        await ProduceLongMessageChunkAsync(0);
        await WaitUntilHandledAsync(1);
        await ProduceRawAsync(Encoding.UTF8.GetBytes("Message"), []);
        await messageReceived.Task.WaitAsync(timeout);

        if (!isMessageBeingProcessed)
            await WaitUntilHandledAsync(2);

        // The chunk timeout is much longer
        Task ending = trigger == "stop" ? consumer.StopAsync().AsTask() : consumer.Client.DisconnectAsync().AsTask();
        await ending.WaitAsync(timeout);

        Exception? exception = await firstStreamHandled.Task.WaitAsync(timeout);
        exception.ShouldBeAssignableTo<OperationCanceledException>();
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(2);
        logEventsCollector.ContainsProcessingFatalError().ShouldBeFalse();

        if (trigger == "stop")
            await consumer.StartAsync();
        else
            await consumer.Client.ConnectAsync();

        await Helper.WaitUntilConnectedAsync();

        for (int i = 1; i < 3; i++)
        {
            await ProduceLongMessageChunkAsync(i);
        }

        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        // The acknowledgment of the processed message is held back by the first chunk: it survives a stop, but not a disconnection
        string[] reprocessedMessages = trigger == "disconnect" && !isMessageBeingProcessed ? ["Message"] : [];
        processedMessages.ShouldBe([.. reprocessedMessages, "Message", "Long message"], ignoreOrder: true);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);

        ValueTask ProduceLongMessageChunkAsync(int index) =>
            ProduceRawAsync(Encoding.UTF8.GetBytes("Long message").Chunk(5).ElementAt(index), GetRawChunkHeaders("long", index, 3));

        async Task WaitUntilHandledAsync(int count)
        {
            await AsyncTestingUtil.WaitAsync(() => handledMessagesCount == count);
            handledMessagesCount.ShouldBe(count);
        }
    }
}
