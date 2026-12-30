// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using Silverback.Configuration;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Broker.Mqtt;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Configuration.Mqtt;
using Silverback.Messaging.Publishing;
using Silverback.Messaging.Sequences;
using Silverback.Tests.Integration.E2E.TestHost;
using Silverback.Tests.Integration.E2E.TestTypes;
using Silverback.Tests.Integration.E2E.TestTypes.Logging;
using Silverback.Tests.Integration.E2E.TestTypes.Messages;
using Xunit;

namespace Silverback.Tests.Integration.E2E.Mqtt;

public class CustomSequenceTests : MqttTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly TestingCollection<string> _events = [];

    private readonly LogEventsCollector _logEventsCollector = new();

    public CustomSequenceTests(ITestOutputHelper testOutputHelper)
        : base(testOutputHelper)
    {
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CustomSequence_ShouldNotAcknowledgeMessagesBeforeItIsProcessed(bool trackIdentifiers)
    {
        TaskCompletionSource completing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await RunHostAsync(
            new MarkedSequenceOptions { TrackIdentifiers = trackIdentifiers },
            async sequence =>
            {
                await foreach (TestEventOne message in sequence)
                {
                    _events.Add(message.ContentEventOne!);
                }

                completing.TrySetResult();
                await releaseCompletion.Task.WaitAsync(Timeout);
            });

        await PublishAsync("A:start", "A:1", "A:end");
        await completing.Task.WaitAsync(Timeout);
        await Task.Delay(100);

        DefaultClientSession.GetPendingMessagesCount().ShouldBe(3);

        releaseCompletion.SetResult();
        await WaitUntilAllMessagesAreAcknowledgedAsync();
        _events.ShouldBe(["A:start", "A:1", "A:end"]);
    }

    [Theory]
    [InlineData("A:start")]
    [InlineData("A:1")]
    public async Task CustomSequence_ShouldNotAcknowledgeHeldMessageBeforeItIsProcessed(string heldMessage)
    {
        await RunHostAsync(
            new MarkedSequenceOptions { HeldMessage = heldMessage },
            async sequence =>
            {
                await foreach (TestEventOne message in sequence)
                {
                    _events.Add(message.ContentEventOne!);
                }
            });

        await PublishAsync("A:start", "A:1");
        await WaitUntilAsync(() => heldMessage == "A:start" ? _events.Contains("A:1") : _events.Contains("A:start"));
        await Task.Delay(100);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(2);

        await PublishAsync("A:end");
        await WaitUntilAllMessagesAreAcknowledgedAsync();
        _events.ShouldBe(["A:start", "A:1", "A:end"]);
    }

    // The second sequence is committed after the first one was rolled back, hence it's processed again
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CustomSequence_ShouldNotRaiseCommitted_WhenPreviousSequenceIsRolledBackMeanwhile(bool trackIdentifiers)
    {
        TaskCompletionSource committing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseCommit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource failing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int isFirstSequence = 1;
        int isFirstCommit = 1;
        DelegateConsumerBehavior behavior = new(
            BrokerBehaviorsSortIndexes.Consumer.Sequencer - 1,
            (context, next, cancellationToken) =>
            {
                if (context.Envelope.Message is TestEventOne { ContentEventOne: "B:start" })
                {
                    context.TransactionManager.Committing.AddHandler(async _ =>
                    {
                        _events.Add("B:committing");

                        if (Interlocked.Exchange(ref isFirstCommit, 0) == 0)
                            return;

                        committing.TrySetResult();
                        await releaseCommit.Task.WaitAsync(Timeout);
                    });
                    context.TransactionManager.Committed.AddHandler(_ =>
                    {
                        _events.Add("B:committed");

                        return ValueTask.CompletedTask;
                    });
                }

                return next(context, cancellationToken);
            });
        await RunHostAsync(
            new MarkedSequenceOptions { TrackIdentifiers = trackIdentifiers, AwaitsPreviousSequence = false },
            async sequence =>
            {
                IAsyncEnumerator<TestEventOne> enumerator = sequence.GetAsyncEnumerator();

                while (true)
                {
                    Task<bool> moveNextTask = enumerator.MoveNextAsync().AsTask();

                    // The first sequence fails while waiting for its second message
                    if (_events.Contains("A:start") && Interlocked.Exchange(ref isFirstSequence, 0) == 1)
                    {
                        await committing.Task.WaitAsync(Timeout);
                        failing.TrySetResult();
                        throw new InvalidOperationException("Retry!");
                    }

                    if (!await moveNextTask)
                        return;

                    _events.Add(enumerator.Current.ContentEventOne!);
                }
            },
            endpoint => endpoint.OnError(policy => policy.Retry(2)),
            behavior);

        await PublishAsync("A:start");
        await WaitUntilAsync(() => _events.Contains("A:start"));
        await PublishAsync("B:start", "B:end");
        await failing.Task.WaitAsync(Timeout);

        // The time for the rollback of the first sequence, which waits for the second one afterward
        await Task.Delay(300);
        releaseCommit.SetResult();
        await PublishAsync("A:end");
        await WaitUntilAllMessagesAreAcknowledgedAsync();

        _events.Count(item => item == "A:start").ShouldBe(2);
        _events.Count(item => item == "B:end").ShouldBe(2);
        _events.Where(item => item is "B:committing" or "B:committed").ShouldBe(["B:committing", "B:committing", "B:committed"]);
    }

    // The rollback includes the messages of the other pending sequences
    [Fact]
    public async Task CustomSequence_ShouldBeRetriedWithoutReconnecting_WhenItFailsWhileMessagesAreAddedToAnotherOne()
    {
        const int messagesCount = 1000;
        TaskCompletionSource failing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource failed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int connectionsCount = 0;
        int isFirstAttempt = 1;
        await RunHostAsync(
            new MarkedSequenceOptions { AwaitsPreviousSequence = false },
            async sequence =>
            {
                string sequenceId = "";
                int count = 0;

                IAsyncEnumerator<TestEventOne> enumerator = sequence.GetAsyncEnumerator();

                while (true)
                {
                    // The next message is received only once the subscriber asked for this one
                    Task<bool> moveNextTask = enumerator.MoveNextAsync().AsTask();

                    if (sequenceId == "A" && Interlocked.Exchange(ref isFirstAttempt, 0) == 1)
                    {
                        await failing.Task.WaitAsync(Timeout);
                        failed.TrySetResult();
                        throw new InvalidOperationException("Retry!");
                    }

                    if (!await moveNextTask)
                        break;

                    sequenceId = enumerator.Current.ContentEventOne!.Split(':')[0];

                    if (++count == messagesCount / 10 && sequenceId == "B")
                        failing.TrySetResult();
                }

                _events.Add($"{sequenceId}: {count}");
            },
            endpoint => endpoint.OnError(policy => policy.Retry(5)));
        IConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();
        ((IMqttClientWrapper)consumer.Client).Connected.AddHandler(_ =>
        {
            Interlocked.Increment(ref connectionsCount);

            return ValueTask.CompletedTask;
        });

        await PublishAsync(["A:start", "B:start", .. Enumerable.Range(2, messagesCount - 2).Select(i => $"B:{i}"), "B:end", "A:end"]);
        await WaitUntilAllMessagesAreAcknowledgedAsync();

        failed.Task.IsCompleted.ShouldBeTrue();
        _events.ShouldContain("A: 2");
        _events.ShouldContain($"B: {messagesCount}");
        connectionsCount.ShouldBe(0);
    }

    // The sequence is recognized only from its first message
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task CustomSequence_ShouldBeReplayedFromFirstMessage_WhenItWasFiltered(bool trackIdentifiers, bool isStopped)
    {
        int isFirstAttempt = 1;
        await RunHostAsync(
            new MarkedSequenceOptions { TrackIdentifiers = trackIdentifiers },
            async sequence =>
            {
                _events.Add("begin");

                await foreach (TestEventOne message in sequence)
                {
                    _events.Add(message.ContentEventOne!);

                    if (!isStopped && message.ContentEventOne == "A:1" && Interlocked.Exchange(ref isFirstAttempt, 0) == 1)
                        throw new InvalidOperationException("Retry!");
                }

                _events.Add("done");
            },
            endpoint => endpoint
                .Filter(message => message!.ContentEventOne != "A:start")
                .OnError(policy => policy.Retry(2)));

        await PublishAsync("A:start", "A:1");
        await WaitUntilAsync(() => _events.Contains("A:1"));

        if (isStopped)
        {
            IConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();
            await consumer.StopAsync().AsTask().WaitAsync(Timeout);
            await consumer.StartAsync().AsTask().WaitAsync(Timeout);
        }

        await PublishAsync("A:end");
        await WaitUntilAllMessagesAreAcknowledgedAsync();

        _events.ShouldBe(["begin", "A:1", "begin", "A:1", "A:end", "done"]);
    }

    // The timeout completes the sequence when the message was already assigned to it
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CustomSequence_ShouldProcessMessageInNextSequence_WhenCompletedByTimeoutMeanwhile(bool isCompletedWhileAdding)
    {
        await RunHostAsync(
            new MarkedSequenceOptions
            {
                CompletionTimeout = TimeSpan.FromMilliseconds(300),
                StartsWithAnyMessage = true,
                SequenceFound = (content, sequence) => WaitUntilCompleteAsync(content, !isCompletedWhileAdding, sequence),
                Adding = (content, sequence) => WaitUntilCompleteAsync(content, isCompletedWhileAdding && sequence.Length > 0, sequence)
            },
            ProcessSlowlyAsync);

        await PublishAsync("A:start");
        await WaitUntilAsync(() => _events.Contains("A:start"));
        await PublishAsync("A:late");
        await WaitUntilAllMessagesAreAcknowledgedAsync();

        // The sequences don't overlap
        _events.ShouldBe(["begin", "A:start", "done", "begin", "A:late", "done"]);
    }

    // The message is not the beginning of another sequence. The reader might return the complete sequence again.
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task CustomSequence_ShouldSkipMessageWithWarning_WhenCompletedByTimeoutMeanwhileAndMessageDoesNotStartAnother(
        bool isCompletedWhileAdding,
        bool returnsTimedOutSequence)
    {
        await RunHostAsync(
            new MarkedSequenceOptions
            {
                CompletionTimeout = TimeSpan.FromMilliseconds(300),
                TimedOutSequenceId = "A",
                ReturnsTimedOutSequence = returnsTimedOutSequence,
                SequenceFound = (content, sequence) => WaitUntilCompleteAsync(content, !isCompletedWhileAdding, sequence),
                Adding = (content, sequence) => WaitUntilCompleteAsync(content, isCompletedWhileAdding, sequence)
            },
            ProcessSlowlyAsync);

        await PublishAsync("A:start");
        await WaitUntilAsync(() => _events.Contains("A:start"));
        await PublishAsync("A:late", "B:start", "B:end");
        await WaitUntilAllMessagesAreAcknowledgedAsync();

        _events.ShouldBe(["begin", "A:start", "done", "begin", "B:start", "B:end", "done"]);
        _logEventsCollector.Count(IntegrationLogEvents.IncompleteSequenceSkipped.EventId).ShouldBe(1);
    }

    // The sequences are processed in parallel. The timeout completes the first one, whose subscriber is still processing it when its late
    // message starts another one with the same identifier.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CustomSequence_ShouldNotAffectOtherSequences_WhenLateMessageStartsAnotherWhileProcessing(bool isFailing)
    {
        TaskCompletionSource releaseFirst = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int isFirstAttempt = 1;
        await RunHostAsync(
            new MarkedSequenceOptions
            {
                AwaitsPreviousSequence = false,
                StartsWithAnyMessage = true,
                CompletionTimeout = TimeSpan.FromMilliseconds(200),
                TimedOutSequenceId = "A"
            },
            async sequence =>
            {
                List<string> contents = [];

                await foreach (TestEventOne message in sequence)
                {
                    contents.Add(message.ContentEventOne!);
                }

                if (Interlocked.Exchange(ref isFirstAttempt, 0) == 1)
                {
                    _events.Add("processing");
                    await releaseFirst.Task.WaitAsync(Timeout);

                    if (isFailing)
                        throw new InvalidOperationException("Retry!");
                }

                _events.Add(string.Join(',', contents));
            },
            endpoint => endpoint.OnError(policy => policy.Retry(2)));

        await PublishAsync("A:start");
        await WaitUntilAsync(() => _events.Contains("processing"));
        await PublishAsync("B:start", "A:late", "B:1", "B:end");
        await WaitUntilAsync(() => _events.Contains("B:start,B:1,B:end") && _events.Contains("A:late"));

        DefaultClientSession.GetPendingMessagesCount().ShouldBe(5);
        releaseFirst.SetResult();
        await WaitUntilAllMessagesAreAcknowledgedAsync();

        _events.Count.ShouldBe(4);
        _events[^1].ShouldBe("A:start");
    }

    // The sequences are processed in parallel, and the late message of the first one isn't added to it
    [Fact]
    public async Task CustomSequence_ShouldNotDelayOtherSequence_WhenCompletedByTimeoutMeanwhile()
    {
        TaskCompletionSource releaseFirst = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await RunHostAsync(
            new MarkedSequenceOptions
            {
                AwaitsPreviousSequence = false,
                CompletionTimeout = TimeSpan.FromSeconds(1),
                TimedOutSequenceId = "A",
                Adding = (content, sequence) => WaitUntilCompleteAsync(content, true, sequence)
            },
            async sequence =>
            {
                string content = "";

                await foreach (TestEventOne message in sequence)
                {
                    content = message.ContentEventOne!;
                    _events.Add(content);
                }

                if (content.StartsWith('A'))
                    await releaseFirst.Task.WaitAsync(Timeout);

                _events.Add($"{content[0]} done");
            });

        await PublishAsync("B:start", "A:start", "A:late", "B:1", "B:end");
        await WaitUntilAsync(() => _events.Contains("B done"));

        _events.ShouldBe(["B:start", "A:start", "B:1", "B:end", "B done"], ignoreOrder: true);

        releaseFirst.SetResult();
        await WaitUntilAllMessagesAreAcknowledgedAsync();

        _events[^1].ShouldBe("A done");
    }

    // The reader might start a sequence with every message that isn't part of another one
    [Theory]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    public async Task CustomSequence_ShouldSkipRepeatedLastMessage(
        bool isTimeoutElapsedWhileAdding,
        bool startsWithAnyMessage,
        bool completesItself)
    {
        await RunHostAsync(
            new MarkedSequenceOptions
            {
                CompletionTimeout = TimeSpan.FromSeconds(1),
                TimedOutSequenceId = "A",
                StartsWithAnyMessage = startsWithAnyMessage,
                CompletesItself = completesItself
            },
            async sequence =>
            {
                _events.Add("begin");

                await foreach (TestEventOne message in sequence)
                {
                    _events.Add(message.ContentEventOne!);

                    // The last message is added only once the subscriber asks for the next one
                    if (isTimeoutElapsedWhileAdding && message.ContentEventOne == "A:end")
                        await Task.Delay(1500);
                }

                _events.Add("done");
            });

        await PublishAsync("A:start", "A:end", "A:end", "B:start", "B:end");
        await WaitUntilAllMessagesAreAcknowledgedAsync();

        _events.ShouldBe(["begin", "A:start", "A:end", "done", "begin", "B:start", "B:end", "done"]);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        await AsyncTestingUtil.WaitAsync(condition, Timeout);

        // The wait doesn't throw when it times out
        condition.Invoke().ShouldBeTrue();
    }

    private static Task WaitUntilCompleteAsync(string content, bool isEnabled, ISequence sequence) =>
        content == "A:late" && isEnabled ? WaitUntilAsync(() => sequence.IsComplete) : Task.CompletedTask;

    private async Task ProcessSlowlyAsync(IAsyncEnumerable<TestEventOne> sequence)
    {
        _events.Add("begin");

        await foreach (TestEventOne message in sequence)
        {
            _events.Add(message.ContentEventOne!);
        }

        await Task.Delay(200);
        _events.Add("done");
    }

    private async Task RunHostAsync(
        MarkedSequenceOptions options,
        Func<IAsyncEnumerable<TestEventOne>, Task> handler,
        Action<MqttConsumerEndpointConfigurationBuilder<TestEventOne>>? configureEndpoint = null,
        IConsumerBehavior? behavior = null) =>
        await Host.ConfigureServicesAndRunAsync(services =>
        {
            SilverbackBuilder builder = services
                .AddSingleton(options)
                .AddLogging(logging => logging.AddProvider(_logEventsCollector))
                .AddSilverback()
                .WithConnectionToMessageBroker(brokerOptions => brokerOptions.AddMockedMqtt())
                .AddMqttClients(clients => clients
                    .ConnectViaTcp("e2e-mqtt-broker")
                    .AddClient(client => client
                        .WithClientId(DefaultClientId)
                        .RequestPersistentSession()
                        .Produce<TestEventOne>(endpoint => endpoint
                            .ProduceTo(DefaultTopicName)
                            .WithAtLeastOnceQoS())
                        .Consume<TestEventOne>(endpoint =>
                        {
                            endpoint
                                .ConsumeFrom(DefaultTopicName)
                                .WithAtLeastOnceQoS();
                            configureEndpoint?.Invoke(endpoint);
                        })))
                .AddTransientSequenceReader<MarkedSequenceReader>()
                .AddDelegateSubscriber(handler);

            if (behavior != null)
                builder.AddSingletonBrokerBehavior(behavior);
        });

    private async Task PublishAsync(params string[] contents)
    {
        using IServiceScope scope = Host.ServiceProvider.CreateScope();
        IPublisher publisher = scope.ServiceProvider.GetRequiredService<IPublisher>();

        foreach (string content in contents)
        {
            await publisher.PublishEventAsync(new TestEventOne { ContentEventOne = content });
        }
    }

    private Task WaitUntilAllMessagesAreAcknowledgedAsync() =>
        WaitUntilAsync(() => DefaultClientSession.GetPendingMessagesCount() == 0);
}
