// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Publishing;
using Silverback.Messaging.Sequences;
using Silverback.Tests.Integration.E2E.TestHost;
using Silverback.Tests.Integration.E2E.TestTypes;
using Silverback.Tests.Integration.E2E.TestTypes.Messages;
using Xunit;

namespace Silverback.Tests.Integration.E2E.Kafka;

public class CustomSequenceTests : KafkaTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly TestingCollection<string> _events = [];

    public CustomSequenceTests(ITestOutputHelper testOutputHelper)
        : base(testOutputHelper)
    {
    }

    // The timeout completes the sequence when the message was already assigned to it
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task CustomSequence_ShouldNotAddMessage_WhenCompletedByTimeoutMeanwhile(bool isCompletedWhileAdding, bool startsWithAnyMessage)
    {
        await RunHostAsync(
            new MarkedSequenceOptions
            {
                CompletionTimeout = TimeSpan.FromMilliseconds(300),
                TimedOutSequenceId = "A",
                StartsWithAnyMessage = startsWithAnyMessage,
                SequenceFound = (content, sequence) => WaitUntilCompleteAsync(content, !isCompletedWhileAdding, sequence),
                Adding = (content, sequence) => WaitUntilCompleteAsync(content, isCompletedWhileAdding && sequence.Length > 0, sequence)
            });

        await PublishAsync("A:start");
        await WaitUntilAsync(() => _events.Contains("A:start"));
        await PublishAsync("A:late");

        // The next sequence would interrupt the one that the message starts. A skipped message is instead committed only with the next one.
        if (startsWithAnyMessage)
            await Helper.WaitUntilAllMessagesAreConsumedAsync();

        await PublishAsync("B:start", "B:end");
        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        string[] lateSequence = startsWithAnyMessage ? ["begin", "A:late", "done"] : [];
        _events.ShouldBe(["begin", "A:start", "done", .. lateSequence, "begin", "B:start", "B:end", "done"]);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(4);
    }

    // The reader might start a sequence with every message that isn't part of another one
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task CustomSequence_ShouldSkipRepeatedLastMessage(bool startsWithAnyMessage, bool completesItself)
    {
        await RunHostAsync(
            new MarkedSequenceOptions
            {
                StartsWithAnyMessage = startsWithAnyMessage,
                CompletesItself = completesItself
            });

        await PublishAsync("A:start", "A:end", "A:end", "B:start", "B:end");
        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        _events.ShouldBe(["begin", "A:start", "A:end", "done", "begin", "B:start", "B:end", "done"]);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(5);
    }

    // The late message starts another sequence with the same id, while the one completed by its timeout is still being processed
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CustomSequence_ShouldNotCommitPastReplacedSequence_WhenStillProcessing(bool isRestarted)
    {
        TaskCompletionSource releaseFirst = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool isFirst = true;
        await RunHostAsync(
            new MarkedSequenceOptions
            {
                CompletionTimeout = TimeSpan.FromMilliseconds(200),
                AwaitsPreviousSequence = false,
                StartsWithAnyMessage = true
            },
            async (sequence, cancellationToken) =>
            {
                List<TestEventOne> messages = await sequence.ToListAsync(cancellationToken);

                if (isFirst)
                {
                    isFirst = false;
                    _events.Add("processing");
                    await releaseFirst.Task.WaitAsync(Timeout, cancellationToken);
                }

                _events.Add(string.Join(',', messages.Select(message => message.ContentEventOne)));
            });

        await PublishAsync("A:start");
        await WaitUntilAsync(() => _events.Contains("processing"));
        await PublishAsync("A:late");
        await WaitUntilAsync(() => _events.Contains("A:late"));
        await Task.Delay(100);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(0);

        if (isRestarted)
        {
            IConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();
            await consumer.StopAsync().AsTask().WaitAsync(Timeout);
            await consumer.StartAsync().AsTask().WaitAsync(Timeout);
        }

        releaseFirst.SetResult();
        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        // The messages consumed again after the restart can be part of the same sequence
        _events.Take(2).ShouldBe(["processing", "A:late"]);
        string.Join(',', _events.Skip(2)).ShouldBe(isRestarted ? "A:start,A:late" : "A:start");
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(2);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        await AsyncTestingUtil.WaitAsync(condition, Timeout);

        // The wait doesn't throw when it times out
        condition.Invoke().ShouldBeTrue();
    }

    private static Task WaitUntilCompleteAsync(string content, bool isEnabled, ISequence sequence) =>
        content == "A:late" && isEnabled ? WaitUntilAsync(() => sequence.IsComplete) : Task.CompletedTask;

    private Task RunHostAsync(MarkedSequenceOptions options) => RunHostAsync(options, (sequence, _) => HandleSequenceAsync(sequence));

    private async Task RunHostAsync(
        MarkedSequenceOptions options,
        Func<IAsyncEnumerable<TestEventOne>, CancellationToken, Task> handler) =>
        await Host.ConfigureServicesAndRunAsync(services => services
            .AddSingleton(options)
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(brokerOptions => brokerOptions
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(1)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddProducer(producer => producer.Produce<TestEventOne>(endpoint => endpoint.ProduceTo(DefaultTopicName)))
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .CommitOffsetEach(1)
                    .Consume<TestEventOne>(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddTransientSequenceReader<MarkedSequenceReader>()
            .AddDelegateSubscriber(handler));

    private async Task HandleSequenceAsync(IAsyncEnumerable<TestEventOne> sequence)
    {
        _events.Add("begin");

        await foreach (TestEventOne message in sequence)
        {
            _events.Add(message.ContentEventOne!);
        }

        await Task.Delay(200);
        _events.Add("done");
    }

    private async Task PublishAsync(params string[] contents)
    {
        using IServiceScope scope = Host.ServiceProvider.CreateScope();
        IPublisher publisher = scope.ServiceProvider.GetRequiredService<IPublisher>();

        foreach (string content in contents)
        {
            await publisher.PublishEventAsync(new TestEventOne { ContentEventOne = content });
        }
    }
}
