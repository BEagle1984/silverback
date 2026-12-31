// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MQTTnet.Protocol;
using Shouldly;
using Silverback.Configuration;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Broker.Mqtt;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Configuration.Mqtt;
using Silverback.Messaging.Publishing;
using Silverback.Tests.Integration.E2E.TestHost;
using Silverback.Tests.Integration.E2E.TestTypes;
using Silverback.Tests.Integration.E2E.TestTypes.Logging;
using Silverback.Tests.Integration.E2E.TestTypes.Messages;
using Xunit;

namespace Silverback.Tests.Integration.E2E.Mqtt;

public class AcknowledgmentTests : MqttTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly ConcurrentQueue<string> _processed = new();

    private int _reconnectionsCount;

    public AcknowledgmentTests(ITestOutputHelper testOutputHelper)
        : base(testOutputHelper)
    {
    }

    public static TheoryData<string, MqttQualityOfServiceLevel> FailedAcknowledgmentScenarios =>
        new MatrixTheoryData<string, MqttQualityOfServiceLevel>(
            ["none", "timeout", "connection lost", "stop", "stop and start", "disconnect", "reconnect", "reconnect by consumer"],
            [MqttQualityOfServiceLevel.AtLeastOnce, MqttQualityOfServiceLevel.ExactlyOnce]);

    private IConsumer Consumer => Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();

    private IMqttClientWrapper Client => (IMqttClientWrapper)Consumer.Client;

    private RecordingMqttNetClientFactory ClientFactory =>
        (RecordingMqttNetClientFactory)Host.ServiceProvider.GetRequiredService<IMqttNetClientFactory>();

    [Fact]
    public async Task Acknowledgment_ShouldWaitForSlowMessageWithoutDelayingProcessing()
    {
        TaskCompletionSource releaseFirst = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await RunHostAsync(
            async (message, _) =>
            {
                if (message == "1")
                    await releaseFirst.Task.WaitAsync(Timeout, CancellationToken.None);
            },
            client => client.EnableParallelProcessing(3));

        await PublishAsync("1", "2", "3", "5", "6");
        await WaitUntilAsync(() => _processed.Count == 3);

        // The fourth message is waiting for the first one, in the same channel
        _processed.Order().ShouldBe(["2", "3", "6"]);
        await Task.Delay(100);
        GetAcknowledged().ShouldBeEmpty();
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(5);

        releaseFirst.SetResult();
        await Helper.WaitUntilAllMessagesAreConsumedAsync(Timeout);

        GetAcknowledged().ShouldBe(["1", "2", "3", "5", "6"]);
    }

    [Fact]
    public async Task Acknowledgment_ShouldWaitForReplayOfRolledBackMessage()
    {
        TaskCompletionSource releaseReplay = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int attemptsCount = 0;
        await RunHostAsync(
            async (message, _) =>
            {
                if (message != "1")
                    return;

                if (Interlocked.Increment(ref attemptsCount) == 1)
                    throw new InvalidOperationException("Retry!");

                await releaseReplay.Task.WaitAsync(Timeout, CancellationToken.None);
            },
            client => client.EnableParallelProcessing(2),
            endpoint => endpoint.OnError(policy => policy.Retry(1)));

        await PublishAsync("1", "2");
        await WaitUntilAsync(() => attemptsCount == 2 && _processed.Contains("2"));
        await Task.Delay(100);
        GetAcknowledged().ShouldBeEmpty();

        releaseReplay.SetResult();
        await Helper.WaitUntilAllMessagesAreConsumedAsync(Timeout);

        GetAcknowledged().ShouldBe(["1", "2"]);
    }

    [Theory]
    [MemberData(nameof(FailedAcknowledgmentScenarios))]
    public async Task Acknowledgment_ShouldReconnectOnceAndConsumeEveryMessage_WhenItFails(
        string scenario,
        MqttQualityOfServiceLevel qualityOfServiceLevel)
    {
        TaskCompletionSource sending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseSending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await RunHostAsync(
            (_, _) => Task.CompletedTask,
            client => client
                .EnableParallelProcessing(4)
                .WithAcknowledgmentTimeout(TimeSpan.FromSeconds(1)),
            endpoint => endpoint.OnError(policy => policy.Stop()),
            qualityOfServiceLevel);
        ClientFactory.Acknowledging = async (_, cancellationToken) =>
        {
            if (!sending.TrySetResult())
                return;

            if (scenario == "timeout")
                await Task.Delay(System.Threading.Timeout.Infinite, cancellationToken);

            await releaseSending.Task.WaitAsync(Timeout, CancellationToken.None);
            throw new InvalidOperationException("The acknowledgment failed.");
        };

        await PublishAsync("1", "2", "3", "4", "5", "6");
        await sending.Task.WaitAsync(Timeout);
        await WaitUntilAsync(() => _processed.Count == 6);
        Task action = scenario switch
        {
            "stop" => Consumer.StopAsync().AsTask(),
            "stop and start" => StopAndStartAsync(),
            "disconnect" => Client.DisconnectAsync().AsTask(),
            "reconnect" => Client.ReconnectAsync().AsTask(),
            "reconnect by consumer" => Consumer.TriggerReconnectAsync().AsTask(),
            _ => Task.CompletedTask
        };

        if (scenario == "connection lost")
            ClientFactory.LoseConnection(DefaultClientId);

        releaseSending.SetResult();
        await action.WaitAsync(Timeout);

        if (scenario == "disconnect")
        {
            await Task.Delay(700);
            _reconnectionsCount.ShouldBe(0);
            await Client.ConnectAsync();
        }

        await WaitUntilAsync(() => _reconnectionsCount == 1);

        if (scenario == "stop")
        {
            await Task.Delay(100);
            Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);
            _processed.Count.ShouldBe(6);
            await Consumer.StartAsync();
        }

        await PublishAsync("7");
        await WaitUntilAsync(() => _processed.Contains("7"));
        await Helper.WaitUntilAllMessagesAreConsumedAsync(Timeout);

        // Longer than the interval of the connection checks
        await Task.Delay(700);

        // Nothing was sent past the failed acknowledgment, hence all the messages were delivered again
        GetAcknowledged().ShouldBe(["1", "2", "3", "4", "5", "6", "7"]);
        ClientFactory.LateAcknowledgments.ShouldBeEmpty();
        _reconnectionsCount.ShouldBe(1);

        // The client would stay disconnected if the failure was handled by the error policy
        Client.Status.ShouldBe(ClientStatus.Initialized);

        async Task StopAndStartAsync()
        {
            await Consumer.StopAsync();
            await Consumer.StartAsync();
        }
    }

    [Theory]
    [InlineData("acknowledgment failed")]
    [InlineData("connection lost")]
    [InlineData("stop without waiting")]
    [InlineData("disconnect")]
    [InlineData("reconnect")]
    [InlineData("trigger reconnect")]
    [InlineData("message failed")]
    public async Task StopAsync_ShouldBlockUntilProcessingFinished_WhenProcessingIsAlreadyCanceled(string cause)
    {
        TaskCompletionSource slowStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource slowCanceled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseSlow = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await RunHostAsync(
            async (message, cancellationToken) =>
            {
                if (message != "slow")
                {
                    if (cause != "message failed")
                        return;

                    await slowStarted.Task.WaitAsync(Timeout, CancellationToken.None);
                    throw new InvalidOperationException("The message failed.");
                }

                slowStarted.TrySetResult();

                // Ignores the cancellation
                await using CancellationTokenRegistration registration = cancellationToken.Register(() => slowCanceled.TrySetResult());
                await releaseSlow.Task.WaitAsync(Timeout, CancellationToken.None);
            },
            client => client.EnableParallelProcessing(2));
        ClientFactory.Acknowledging = async (_, _) =>
        {
            await slowStarted.Task.WaitAsync(Timeout, CancellationToken.None);

            if (cause == "acknowledgment failed" && !slowCanceled.Task.IsCompleted)
                throw new InvalidOperationException("The acknowledgment failed.");
        };
        await PublishAsync("fast", "slow");
        await slowStarted.Task.WaitAsync(Timeout);

        Task action = cause switch
        {
            "stop without waiting" => Consumer.StopAsync(false).AsTask(),
            "disconnect" => Client.DisconnectAsync().AsTask(),
            "reconnect" => Client.ReconnectAsync().AsTask(),
            "trigger reconnect" => Consumer.TriggerReconnectAsync().AsTask(),
            _ => Task.CompletedTask
        };

        if (cause == "connection lost")
            ClientFactory.LoseConnection(DefaultClientId);

        await slowCanceled.Task.WaitAsync(Timeout);
        Task stopping = Consumer.StopAsync().AsTask();
        await Task.Delay(100);
        stopping.IsCompleted.ShouldBeFalse();

        releaseSlow.SetResult();
        await stopping.WaitAsync(Timeout);
        _processed.ShouldContain("slow");
        Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);
        await action.WaitAsync(Timeout);

        // It stays stopped when the client connects again
        if (cause is "acknowledgment failed" or "connection lost" or "reconnect")
            await WaitUntilAsync(() => _reconnectionsCount == 1);

        Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Acknowledgment_ShouldNotBeSentOnNextConnection_WhenConnectionIsLost(bool isLossNoticedFirst)
    {
        TaskCompletionSource firstCanceled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseFirst = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await RunHostAsync(
            async (message, cancellationToken) =>
            {
                if (message != "1")
                    return;

                // Ignores the cancellation
                await using CancellationTokenRegistration registration = cancellationToken.Register(() => firstCanceled.TrySetResult());
                await releaseFirst.Task.WaitAsync(Timeout, CancellationToken.None);
            },
            client => client.EnableParallelProcessing(2));
        await PublishAsync("1", "2");
        await WaitUntilAsync(() => _processed.Contains("2"));

        ClientFactory.LoseConnection(DefaultClientId);

        if (isLossNoticedFirst)
            await firstCanceled.Task.WaitAsync(Timeout);

        releaseFirst.SetResult();
        await WaitUntilAsync(() => _reconnectionsCount == 1);
        await Helper.WaitUntilAllMessagesAreConsumedAsync(Timeout);

        _processed.Order().ShouldBe(["1", "1", "2", "2"]);
        GetAcknowledged().ShouldBe(["1", "2"]);
        ClientFactory.LateAcknowledgments.ShouldBeEmpty();
    }

    [Fact]
    public async Task Acknowledgment_ShouldHoldBackNextConnection_WhenBeingSentWhileConnectionIsLost()
    {
        TaskCompletionSource sending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseSending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await RunHostAsync((_, _) => Task.CompletedTask, _ => { });
        ClientFactory.Acknowledging = async (_, _) =>
        {
            if (sending.TrySetResult())
                await releaseSending.Task.WaitAsync(Timeout, CancellationToken.None);
        };
        await PublishAsync("1");
        await sending.Task.WaitAsync(Timeout);

        ClientFactory.LoseConnection(DefaultClientId);

        // Longer than the interval of the connection checks
        await Task.Delay(700);
        _reconnectionsCount.ShouldBe(0);

        releaseSending.SetResult();
        await WaitUntilAsync(() => _reconnectionsCount == 1);
        await Helper.WaitUntilAllMessagesAreConsumedAsync(Timeout);
        ClientFactory.LateAcknowledgments.ShouldBeEmpty();
    }

    // The messages processed after the one that is still being processed are held back, and delivered again
    [Fact]
    public async Task Acknowledgment_ShouldBeSentOnlyIfDue_WhenDisconnecting()
    {
        TaskCompletionSource thirdProcessing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await RunHostAsync(
            async (message, cancellationToken) =>
            {
                if (message != "3" || !thirdProcessing.TrySetResult())
                    return;

                await Task.Delay(System.Threading.Timeout.Infinite, cancellationToken);
            },
            client => client.EnableParallelProcessing(4));
        ClientFactory.Acknowledging = (_, _) => Task.Delay(50, CancellationToken.None);
        await PublishAsync("1", "2", "3", "4");
        await thirdProcessing.Task.WaitAsync(Timeout);
        await WaitUntilAsync(() => _processed.Count == 3);

        await Client.DisconnectAsync().AsTask().WaitAsync(Timeout);

        GetAcknowledged().ShouldBe(["1", "2"]);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(2);

        await Client.ConnectAsync();
        await WaitUntilAsync(() => GetAcknowledged().Count == 4);
        GetAcknowledged().ShouldBe(["1", "2", "3", "4"]);
        _processed.Order().ShouldBe(["1", "2", "3", "4", "4"]);
    }

    [Fact]
    public async Task Dispose_ShouldReleaseReceivedMessages_WhenQueueIsFull()
    {
        await RunHostAsync((_, _) => Task.CompletedTask, client => client.LimitBackpressure(1));
        IConsumer consumer = Consumer;
        IMqttClientWrapper client = Client;

        // Stops the consumer without disconnecting the client yet
        Host.ServiceProvider.GetRequiredService<IHostApplicationLifetime>().StopApplication();
        await WaitUntilAsync(() => consumer.StatusInfo.Status == ConsumerStatus.Stopped);
        await PublishAsync("1", "2", "3");

        // The time for the second message to be received and wait for room in the queue
        await Task.Delay(200);
        ((IDisposable)consumer).Dispose();

        // The disconnection waits for the message being received
        await client.DisconnectAsync().AsTask().WaitAsync(Timeout);
        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        await WaitUntilAsync(() => _reconnectionsCount == 1);
        await PublishAsync("4");
        await Task.Delay(200);
        await client.DisconnectAsync().AsTask().WaitAsync(Timeout);

        _processed.ShouldBeEmpty();
        GetAcknowledged().ShouldBeEmpty();
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(4);
    }

    [Theory]
    [InlineData("none", true)]
    [InlineData("disconnect", true)]
    [InlineData("disconnect", false)]
    [InlineData("connection lost", true)]
    [InlineData("connection lost", false)]
    public async Task Dispose_ShouldConsumeMessageAgain_WhenConnectionEndsBeforeItIsProcessed(string cause, bool isCompleted)
    {
        TaskCompletionSource processing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource canceled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await RunHostAsync(
            async (_, cancellationToken) =>
            {
                await using CancellationTokenRegistration registration = cancellationToken.Register(() => canceled.TrySetResult());
                processing.TrySetResult();
                await release.Task.WaitAsync(Timeout, CancellationToken.None);

                if (!isCompleted)
                    cancellationToken.ThrowIfCancellationRequested();
            },
            _ => { });
        IConsumer consumer = Consumer;
        IMqttClientWrapper client = Client;
        await PublishAsync("1");
        await processing.Task.WaitAsync(Timeout);

        Task disposal = Task.Run(() => ((IDisposable)consumer).Dispose());
        await canceled.Task.WaitAsync(Timeout);
        await Task.Delay(100);
        disposal.IsCompleted.ShouldBeFalse();

        if (cause == "disconnect")
        {
            // Doesn't wait for the consumer being disposed
            await client.DisconnectAsync().AsTask().WaitAsync(Timeout);
        }
        else if (cause == "connection lost")
        {
            ClientFactory.LoseConnection(DefaultClientId);
            await Task.Delay(100);
        }

        release.SetResult();
        await disposal.WaitAsync(Timeout);
        await Task.Delay(100);

        // Acknowledged only if it's processed while the client is connected, otherwise the broker delivers it again
        _processed.ShouldBe(isCompleted ? ["1"] : []);
        GetAcknowledged().ShouldBe(cause == "none" ? ["1"] : []);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(cause == "none" ? 0 : 1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Consume_ShouldIgnoreMessageSentAgain_WhenNotAcknowledgedYet(bool isProcessed)
    {
        TaskCompletionSource releaseFirst = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await RunHostAsync(
            async (message, _) =>
            {
                if (message == "1")
                    await releaseFirst.Task.WaitAsync(Timeout, CancellationToken.None);
            },
            client => client.EnableParallelProcessing(2));

        await DeliverAsync("1", 1);
        await DeliverAsync("2", 2);
        await WaitUntilAsync(() => _processed.Contains("2"));

        // Either still being processed, or processed but held back by the previous one
        await DeliverAsync(isProcessed ? "2" : "1", (ushort)(isProcessed ? 2 : 1), true);
        await DeliverAsync("3", 3);
        await DeliverAsync("4", 4);
        releaseFirst.SetResult();
        await WaitUntilAsync(() => GetAcknowledged().Count == 4);
        await Task.Delay(50);

        _processed.Order().ShouldBe(["1", "2", "3", "4"]);
        GetAcknowledged().ShouldBe(["1", "2", "3", "4"]);
    }

    // The broker doesn't expect the acknowledgment of the older message anymore, which must not hold back the other ones. The DUP flag
    // alone doesn't tell that it's the same message.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Consume_ShouldProcessMessageAsNew_WhenPacketIdentifierIsReused(bool isDuplicate)
    {
        TaskCompletionSource releaseFirst = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await RunHostAsync(
            async (message, _) =>
            {
                if (message == "1")
                    await releaseFirst.Task.WaitAsync(Timeout, CancellationToken.None);
            },
            client => client.EnableParallelProcessing(3));

        await DeliverAsync("1", 1);
        await DeliverAsync("2", 2);
        await WaitUntilAsync(() => _processed.Contains("2"));
        await Task.Delay(50);
        GetAcknowledged().ShouldBeEmpty();

        await DeliverAsync("3", 1, isDuplicate);
        await WaitUntilAsync(() => GetAcknowledged().Count == 2);

        releaseFirst.SetResult();
        await WaitUntilAsync(() => _processed.Count == 3);
        await Task.Delay(50);
        GetAcknowledged().ShouldBe(["2", "3"]);
    }

    [Theory]
    [InlineData("single", "stop", BrokerBehaviorsSortIndexes.Consumer.TransactionHandler - 1)]
    [InlineData("single", "stop", BrokerBehaviorsSortIndexes.Consumer.TransactionHandler + 1)]
    [InlineData("single", "stop", BrokerBehaviorsSortIndexes.Consumer.Publisher - 1)]
    [InlineData("single", "disconnect", BrokerBehaviorsSortIndexes.Consumer.TransactionHandler + 1)]
    [InlineData("single", "reconnect", BrokerBehaviorsSortIndexes.Consumer.TransactionHandler + 1)]
    [InlineData("single", "reconnect by consumer", BrokerBehaviorsSortIndexes.Consumer.TransactionHandler + 1)]
    [InlineData("stream", "stop", BrokerBehaviorsSortIndexes.Consumer.Publisher - 1)]
    [InlineData("stream", "reconnect", BrokerBehaviorsSortIndexes.Consumer.TransactionHandler + 1)]
    [InlineData("chunked", "stop", BrokerBehaviorsSortIndexes.Consumer.TransactionHandler + 1)]
    [InlineData("chunked", "stop", BrokerBehaviorsSortIndexes.Consumer.Publisher - 1)]
    [InlineData("chunked", "reconnect", BrokerBehaviorsSortIndexes.Consumer.Publisher - 1)]
    [InlineData("batch", "stop", BrokerBehaviorsSortIndexes.Consumer.TransactionHandler + 1)]
    [InlineData("batch", "stop", BrokerBehaviorsSortIndexes.Consumer.Publisher - 1)]
    [InlineData("batch", "reconnect", BrokerBehaviorsSortIndexes.Consumer.TransactionHandler + 1)]
    [InlineData("batch", "reconnect", BrokerBehaviorsSortIndexes.Consumer.Publisher - 1)]
    [InlineData("custom sequence", "stop", BrokerBehaviorsSortIndexes.Consumer.TransactionHandler + 1)]
    [InlineData("custom sequence", "stop", BrokerBehaviorsSortIndexes.Consumer.Publisher - 1)]
    [InlineData("custom sequence", "reconnect", BrokerBehaviorsSortIndexes.Consumer.Publisher - 1)]
    public async Task Acknowledgment_ShouldNotIncludeMessage_WhenCustomBehaviorReturnsBecauseOfCancellation(
        string kind,
        string cause,
        int sortIndex)
    {
        TaskCompletionSource waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        LogEventsCollector logEventsCollector = new();
        await RunHostAsync(
            (_, _) => Task.CompletedTask,
            _ => { },
            endpoint =>
            {
                if (kind == "batch")
                    endpoint.EnableBatchProcessing(3, TimeSpan.FromMinutes(1));
                else if (kind == "stream")
                    endpoint.AllowStreaming();
            },
            configureProducer: endpoint =>
            {
                if (kind == "chunked")
                    endpoint.EnableChunking(10);
            },
            configureSilverback: builder =>
            {
                builder
                    .AddSingletonBrokerBehavior(new DelegateConsumerBehavior(sortIndex, WaitAsync))
                    .Services.AddSingleton<ILoggerProvider>(logEventsCollector);

                if (kind == "custom sequence")
                    builder.AddTransientSequenceReader<TestEventOneSequenceReader>();
            },
            isStreamed: kind is not ("single" or "chunked"));

        // Like a rate limiter
        async ValueTask WaitAsync(ConsumerPipelineContext context, ConsumerBehaviorHandler next, CancellationToken cancellationToken)
        {
            if (waiting.TrySetResult())
            {
                try
                {
                    await Task.Delay(Timeout, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }

            await next(context, cancellationToken);
        }

        await PublishAsync("1", "2", "3");
        await waiting.Task.WaitAsync(Timeout);

        switch (cause)
        {
            case "stop":
                await Consumer.StopAsync().AsTask().WaitAsync(Timeout);
                ClientFactory.Acknowledgments.ShouldBeEmpty();
                await Consumer.StartAsync();
                break;
            case "disconnect":
                await Client.DisconnectAsync().AsTask().WaitAsync(Timeout);
                ClientFactory.Acknowledgments.ShouldBeEmpty();
                await Client.ConnectAsync();
                break;
            case "reconnect":
                await Client.ReconnectAsync().AsTask().WaitAsync(Timeout);
                break;
            default:
                await Consumer.TriggerReconnectAsync();
                break;
        }

        await WaitUntilAsync(() => _processed.Count == 3);
        await Helper.WaitUntilAllMessagesAreConsumedAsync(Timeout);

        _processed.ShouldBe(["1", "2", "3"]);
        logEventsCollector.Contains(IntegrationLogEvents.DroppedMessageSkipped.EventId, "").ShouldBeFalse();
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        await AsyncTestingUtil.WaitAsync(condition, Timeout);

        // The wait doesn't throw when it times out
        condition.Invoke().ShouldBeTrue();
    }

    private async Task RunHostAsync(
        Func<string, CancellationToken, Task> handler,
        Action<MqttClientConfigurationBuilder> configureClient,
        Action<MqttConsumerEndpointConfigurationBuilder<TestEventOne>>? configureEndpoint = null,
        MqttQualityOfServiceLevel qualityOfServiceLevel = MqttQualityOfServiceLevel.AtLeastOnce,
        Action<MqttProducerEndpointConfigurationBuilder<TestEventOne>>? configureProducer = null,
        Action<SilverbackBuilder>? configureSilverback = null,
        bool isStreamed = false)
    {
        await Host.ConfigureServicesAndRunAsync(ConfigureServices);

        Client.Connected.AddHandler(_ =>
        {
            Interlocked.Increment(ref _reconnectionsCount);

            return ValueTask.CompletedTask;
        });

        void ConfigureServices(IServiceCollection services)
        {
            SilverbackBuilder builder = services
                .AddLogging()
                .AddSilverback()
                .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
                .AddMqttClients(clients => clients
                    .ConnectViaTcp("e2e-mqtt-broker")
                    .AddClient(client => client
                        .WithClientId("producer")
                        .Produce<TestEventOne>(endpoint =>
                        {
                            endpoint
                                .ProduceTo(DefaultTopicName)
                                .WithQualityOfServiceLevel(qualityOfServiceLevel);
                            configureProducer?.Invoke(endpoint);
                        }))
                    .AddClient(client =>
                    {
                        client
                            .WithClientId(DefaultClientId)
                            .RequestPersistentSession()
                            .Consume<TestEventOne>(endpoint =>
                            {
                                endpoint
                                    .ConsumeFrom(DefaultTopicName)
                                    .WithQualityOfServiceLevel(qualityOfServiceLevel);
                                configureEndpoint?.Invoke(endpoint);
                            });
                        configureClient.Invoke(client);
                    }));

            if (isStreamed)
                builder.AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleStreamAsync);
            else
                builder.AddDelegateSubscriber<TestEventOne, CancellationToken>(HandleAsync);

            services.AddSingleton<IMqttNetClientFactory, RecordingMqttNetClientFactory>();
            configureSilverback?.Invoke(builder);
        }

        async Task HandleStreamAsync(IAsyncEnumerable<TestEventOne> messages)
        {
            await foreach (TestEventOne message in messages)
            {
                await HandleAsync(message, CancellationToken.None);
            }
        }

        async Task HandleAsync(TestEventOne message, CancellationToken cancellationToken)
        {
            string content = message.ContentEventOne.ShouldNotBeNull();
            await handler.Invoke(content, cancellationToken);
            _processed.Enqueue(content);
        }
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

    private Task DeliverAsync(string content, ushort packetIdentifier, bool isDuplicate = false) =>
        ClientFactory.DeliverAsync(
            DefaultClientId,
            DefaultTopicName,
            $"{{\"ContentEventOne\":\"{content}\"}}",
            packetIdentifier,
            isDuplicate);

    private List<string> GetAcknowledged() => [.. ClientFactory.Acknowledgments.Select(payload => payload.Split('"')[3])];
}
