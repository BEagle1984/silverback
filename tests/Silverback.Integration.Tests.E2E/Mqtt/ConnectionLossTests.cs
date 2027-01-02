// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Messaging.Broker.Mqtt;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Publishing;
using Silverback.Tests.Integration.E2E.TestHost;
using Silverback.Tests.Integration.E2E.TestTypes;
using Silverback.Tests.Integration.E2E.TestTypes.Messages;
using Xunit;

namespace Silverback.Tests.Integration.E2E.Mqtt;

public class ConnectionLossTests : MqttTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly ConcurrentQueue<string?> _receivedMessages = new();

    private int _connectionsCount;

    public ConnectionLossTests(ITestOutputHelper testOutputHelper)
        : base(testOutputHelper)
    {
    }

    private IConsumer Consumer => Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();

    private IMqttClientWrapper Client => (IMqttClientWrapper)Consumer.Client;

    [Fact]
    public async Task ConnectionLoss_ShouldBeRecoveredOnlyAfterSubscriberReturned()
    {
        TaskCompletionSource processingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseProcessing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int activeCount = 0;
        int overlappingCount = 0;

        await RunHostAsync(async (_, _) =>
        {
            if (Interlocked.Increment(ref activeCount) > 1)
                Interlocked.Increment(ref overlappingCount);

            processingStarted.TrySetResult();

            // Ignores the cancellation
            await releaseProcessing.Task.WaitAsync(Timeout, CancellationToken.None);
            Interlocked.Decrement(ref activeCount);
        });
        await PublishAsync("1");
        await processingStarted.Task.WaitAsync(Timeout);

        LoseConnection();
        await ShouldNotConnectAsync();
        _receivedMessages.ShouldBe(["1"]);
        releaseProcessing.SetResult();

        await PublishAsync("2");
        await WaitUntilAsync(() => _receivedMessages.Contains("2"));
        await Helper.WaitUntilAllMessagesAreConsumedAsync(Timeout);
        _receivedMessages.ShouldBe(["1", "1", "2"]);
        overlappingCount.ShouldBe(0);
        await WaitUntilAsync(() => _connectionsCount == 1);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);
    }

    [Fact]
    public async Task ConnectionLoss_ShouldLeaveConsumerStopped_WhenStoppedByUser()
    {
        await RunHostAsync((_, _) => Task.CompletedTask);
        await Consumer.StopAsync().AsTask().WaitAsync(Timeout);

        LoseConnection();
        await WaitUntilAsync(() => _connectionsCount == 1);
        await PublishAsync("1");
        await Task.Delay(200);

        Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);
        _receivedMessages.ShouldBeEmpty();

        await Consumer.StartAsync().AsTask().WaitAsync(Timeout);
        await WaitUntilAsync(() => _receivedMessages.Contains("1"));
    }

    [Fact]
    public async Task ConnectionLoss_ShouldNotBeRecovered_WhenStopIsRequestedByErrorPolicy()
    {
        TaskCompletionSource processingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource processingCanceled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseProcessing = new(TaskCreationOptions.RunContinuationsAsynchronously);

        await RunHostAsync(
            async (message, cancellationToken) =>
            {
                if (_receivedMessages.Count(content => content == message.ContentEventOne) > 1)
                    return;

                if (message.ContentEventOne == "failing")
                {
                    await processingStarted.Task.WaitAsync(Timeout, CancellationToken.None);
                    throw new InvalidOperationException("Processing failed.");
                }

                processingStarted.TrySetResult();
                await Task.WhenAny(Task.Delay(System.Threading.Timeout.Infinite, cancellationToken));
                processingCanceled.TrySetResult();
                await releaseProcessing.Task.WaitAsync(Timeout, CancellationToken.None);
            },
            channelsCount: 2);
        await PublishAsync("processed");
        await PublishAsync("failing");
        await processingCanceled.Task.WaitAsync(Timeout);

        LoseConnection();
        await ShouldNotConnectAsync();
        releaseProcessing.SetResult();

        await WaitUntilAsync(() => Client.Status == ClientStatus.Disconnected);
        await ShouldNotConnectAsync();
        Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);

        await Client.ConnectAsync().AsTask().WaitAsync(Timeout);
        await WaitUntilAsync(() => _receivedMessages.Count(content => content == "failing") == 2);
    }

    [Fact]
    public async Task ConnectionLoss_ShouldEndRetryDelay()
    {
        await RunHostAsync(
            (_, _) => _receivedMessages.Count == 1
                ? throw new InvalidOperationException("Processing failed.")
                : Task.CompletedTask,
            configureErrorPolicy: policy => policy.Retry(1, retry => retry.WithInterval(TimeSpan.FromHours(1))));
        await PublishAsync("1");
        await WaitUntilAsync(() => _receivedMessages.Count == 1);

        // Leaves the policy the time to begin the delay
        await Task.Delay(200);

        LoseConnection();
        await WaitUntilAsync(() => _receivedMessages.Count == 2);
        _receivedMessages.ShouldBe(["1", "1"]);
        await WaitUntilAsync(() => _connectionsCount == 1);
    }

    // The publish can't wait for a connection that is established only after the disconnection it's part of
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConnectionLoss_ShouldNotBlockDisconnection_WhenCallbackPublishes(bool isLostBefore)
    {
        PublishingDisconnectingCallback callback = new(
            async () =>
            {
                if (!isLostBefore)
                    LoseConnection();

                // Bounded, for the host to be disposed even if the publish never completes
                await PublishAsync("from-callback", isFromConsumerClient: true).WaitAsync(Timeout);
            });
        await RunHostAsync((_, _) => Task.CompletedTask, callback);

        if (isLostBefore)
            LoseConnection();

        await Should.ThrowAsync<BrokerClientCallbackInvocationException>(Client.DisconnectAsync().AsTask().WaitAsync(Timeout));

        Client.Status.ShouldBe(ClientStatus.Disconnected);
        await ShouldNotConnectAsync();

        callback.IsEnabled = false;
        await Client.ConnectAsync().AsTask().WaitAsync(Timeout);
        await PublishAsync("1");
        await WaitUntilAsync(() => _receivedMessages.Contains("1"));
        _receivedMessages.ShouldBe(["1"]);
    }

    [Fact]
    public async Task ConnectionLoss_ShouldNotBlockDisconnection_WhenSubscriberPublishesMeanwhile()
    {
        TaskCompletionSource processingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        await RunHostAsync(async (_, cancellationToken) =>
        {
            if (_receivedMessages.Count > 1)
                return;

            processingStarted.TrySetResult();
            await Task.WhenAny(Task.Delay(System.Threading.Timeout.Infinite, cancellationToken));
            LoseConnection();
            await PublishAsync("from-subscriber", isFromConsumerClient: true);
        });
        await PublishAsync("1");
        await processingStarted.Task.WaitAsync(Timeout);

        await Client.DisconnectAsync().AsTask().WaitAsync(Timeout);

        Client.Status.ShouldBe(ClientStatus.Disconnected);
        await ShouldNotConnectAsync();

        await Client.ConnectAsync().AsTask().WaitAsync(Timeout);
        await WaitUntilAsync(() => _receivedMessages.Count == 2);
        _receivedMessages.ShouldBe(["1", "1"]);
    }

    // The subscriber waits for the connection, which can't wait for the handler
    [Fact]
    public async Task ConnectionLoss_ShouldBeRecovered_WhenDisconnectedHandlerStopsConsumerWhoseSubscriberPublishes()
    {
        TaskCompletionSource processingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource handlerStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource consumerStopped = new(TaskCreationOptions.RunContinuationsAsynchronously);

        await RunHostAsync(async (message, _) =>
        {
            if (message.ContentEventOne != "1" || consumerStopped.Task.IsCompleted)
                return;

            processingStarted.TrySetResult();
            await handlerStarted.Task.WaitAsync(Timeout, CancellationToken.None);
            await PublishAsync("from-subscriber");
        });
        IMqttClientWrapper otherClient = Host.ServiceProvider.GetRequiredService<IBrokerClientCollection>()
            .OfType<IMqttClientWrapper>()
            .Single(client => client != Client);
        otherClient.Disconnected.AddHandler(async _ =>
        {
            Task stopping = Consumer.StopAsync().AsTask();
            handlerStarted.TrySetResult();
            await stopping;
            consumerStopped.TrySetResult();
        });
        await PublishAsync("1");
        await processingStarted.Task.WaitAsync(Timeout);

        LoseConnection("other-client");

        await consumerStopped.Task.WaitAsync(Timeout);
        otherClient.IsConnected.ShouldBeTrue();

        await Consumer.StartAsync().AsTask().WaitAsync(Timeout);
        await WaitUntilAsync(() => _receivedMessages.Contains("from-subscriber"));
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        await AsyncTestingUtil.WaitAsync(condition, Timeout);

        // The wait doesn't throw when it times out
        condition.Invoke().ShouldBeTrue();
    }

    private async Task RunHostAsync(
        Func<TestEventOne, CancellationToken, Task> handler,
        PublishingDisconnectingCallback? callback = null,
        int channelsCount = 1,
        Action<IErrorPolicyBuilder>? configureErrorPolicy = null)
    {
        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
            .AddMqttClients(clients => clients
                .ConnectViaTcp("e2e-mqtt-broker")
                .AddClient(client => client
                    .WithClientId(DefaultClientId)
                    .AddCallback(callback ?? new PublishingDisconnectingCallback(() => Task.CompletedTask))
                    .RequestPersistentSession()
                    .EnableParallelProcessing(channelsCount)
                    .Produce<TestEventTwo>(endpoint => endpoint.ProduceTo("e2e/other").WithAtLeastOnceQoS())
                    .Consume<TestEventOne>(endpoint => endpoint
                        .ConsumeFrom(DefaultTopicName)
                        .WithAtLeastOnceQoS()
                        .OnError(configureErrorPolicy ?? (policy => policy.Stop()))))
                .AddClient(client => client
                    .WithClientId("other-client")
                    .Produce<TestEventOne>(endpoint => endpoint.ProduceTo(DefaultTopicName).WithAtLeastOnceQoS())))
            .AddDelegateSubscriber<TestEventOne, CancellationToken>(HandleAsync)
            .Services.AddSingleton<IMqttNetClientFactory, RecordingMqttNetClientFactory>());

        Client.Connected.AddHandler(_ =>
        {
            Interlocked.Increment(ref _connectionsCount);

            return ValueTask.CompletedTask;
        });

        async Task HandleAsync(TestEventOne message, CancellationToken cancellationToken)
        {
            _receivedMessages.Enqueue(message.ContentEventOne);
            await handler.Invoke(message, cancellationToken);
        }
    }

    private async Task PublishAsync(string content, bool isFromConsumerClient = false)
    {
        using IServiceScope scope = Host.ServiceProvider.CreateScope();
        IPublisher publisher = scope.ServiceProvider.GetRequiredService<IPublisher>();

        if (isFromConsumerClient)
            await publisher.PublishEventAsync(new TestEventTwo { ContentEventTwo = content });
        else
            await publisher.PublishEventAsync(new TestEventOne { ContentEventOne = content });
    }

    private void LoseConnection(string clientId = DefaultClientId) =>
        ((RecordingMqttNetClientFactory)Host.ServiceProvider.GetRequiredService<IMqttNetClientFactory>()).LoseConnection(clientId);

    private async Task ShouldNotConnectAsync()
    {
        // Longer than the interval of the connection checks
        await Task.Delay(700);

        Client.IsConnected.ShouldBeFalse();
        _connectionsCount.ShouldBe(0);
    }

    private sealed class PublishingDisconnectingCallback : IMqttClientDisconnectingCallback
    {
        private readonly Func<Task> _publishFunction;

        public PublishingDisconnectingCallback(Func<Task> publishFunction)
        {
            _publishFunction = publishFunction;
        }

        public bool IsEnabled { get; set; } = true;

        public Task OnClientDisconnectingAsync(MqttClientDisconnectingCallbackContext context) =>
            IsEnabled ? _publishFunction.Invoke() : Task.CompletedTask;
    }
}
