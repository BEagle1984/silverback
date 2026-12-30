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
using MQTTnet.Exceptions;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Mqtt;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Publishing;
using Silverback.Tests.Integration.E2E.TestHost;
using Silverback.Tests.Integration.E2E.TestTypes;
using Silverback.Tests.Integration.E2E.TestTypes.Messages;
using Xunit;

namespace Silverback.Tests.Integration.E2E.Mqtt;

public class DisconnectionTests : MqttTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    // Longer than the interval of the connection checks
    private static readonly TimeSpan ConnectionCheckDelay = TimeSpan.FromMilliseconds(700);

    private readonly ConcurrentQueue<string> _received = new();

    private readonly ConcurrentQueue<Exception> _publishFailures = new();

    private readonly ConcurrentQueue<int> _sessions = new();

    public DisconnectionTests(ITestOutputHelper testOutputHelper)
        : base(testOutputHelper)
    {
    }

    private IConsumer Consumer => Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();

    private IMqttClientWrapper Client => (IMqttClientWrapper)Consumer.Client;

    private RecordingMqttNetClientFactory ClientFactory =>
        (RecordingMqttNetClientFactory)Host.ServiceProvider.GetRequiredService<IMqttNetClientFactory>();

    [Theory]
    [InlineData("disconnect", false)]
    [InlineData("disconnect", true)]
    [InlineData("host shutdown", false)]
    [InlineData("host shutdown", true)]
    [InlineData("reconnect", false)]
    [InlineData("reconnect", true)]
    [InlineData("reconnect by consumer", false)]
    [InlineData("reconnect by consumer", true)]
    public async Task Disconnection_ShouldAcknowledgeWhatCompletesMeanwhile(string cause, bool isBatch)
    {
        TaskCompletionSource processing = CreateSource();
        TaskCompletionSource canceled = CreateSource();
        TaskCompletionSource release = CreateSource();
        await RunHostAsync(
            async (_, cancellationToken) =>
            {
                if (_received.Count < 2 || !processing.TrySetResult())
                    return;

                // Completes the processing despite the cancellation
                await using CancellationTokenRegistration registration = cancellationToken.Register(() => canceled.TrySetResult());
                await release.Task.WaitAsync(Timeout, CancellationToken.None);
            },
            batchSize: isBatch ? 2 : null);
        await PublishAsync("1", "2");
        await processing.Task.WaitAsync(Timeout);

        Task disconnecting = DisconnectAsync(cause);

        await canceled.Task.WaitAsync(Timeout);
        release.SetResult();
        await disconnecting.WaitAsync(Timeout);
        await WaitUntilAsync(() => GetAcknowledged().Count == 2);

        if (cause is "disconnect" or "host shutdown")
        {
            DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);
            Client.Status.ShouldBe(ClientStatus.Disconnected);

            if (cause == "disconnect")
                await Client.ConnectAsync();
        }

        if (cause != "host shutdown")
        {
            await WaitUntilAsync(() => _sessions.Count == 1);
            await PublishAsync("3", "4");
            await WaitUntilAsync(() => GetAcknowledged().Count == 4);
            _received.ShouldBe(["1", "2", "3", "4"]);
        }

        ClientFactory.LateAcknowledgments.ShouldBeEmpty();
    }

    [Fact]
    public async Task StopPolicy_ShouldAcknowledgeWhatCompletesBeforeDisconnecting()
    {
        TaskCompletionSource processing = CreateSource();
        TaskCompletionSource canceled = CreateSource();
        TaskCompletionSource release = CreateSource();
        await RunHostAsync(
            async (message, cancellationToken) =>
            {
                if (message == "2")
                {
                    await processing.Task.WaitAsync(Timeout, CancellationToken.None);
                    throw new InvalidOperationException("The subscriber failed.");
                }

                // Completes the processing despite the cancellation
                await using CancellationTokenRegistration registration = cancellationToken.Register(() => canceled.TrySetResult());
                processing.TrySetResult();
                await release.Task.WaitAsync(Timeout, CancellationToken.None);
            },
            channelsCount: 2);

        await PublishAsync("1", "2");
        await canceled.Task.WaitAsync(Timeout);
        release.SetResult();
        await WaitUntilAsync(() => Client.Status == ClientStatus.Disconnected);

        GetAcknowledged().ShouldBe(["1"]);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(1);
        ClientFactory.LateAcknowledgments.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("reconnect")]
    [InlineData("reconnect by consumer")]
    public async Task Reconnection_ShouldNotStartChannelOnOldConnection_WhenItCompletesFirst(string cause)
    {
        TaskCompletionSource bothProcessing = CreateSource();
        TaskCompletionSource canceled = CreateSource();
        TaskCompletionSource releaseFirst = CreateSource();
        TaskCompletionSource releaseSecond = CreateSource();
        await RunHostAsync(
            async (message, cancellationToken) =>
            {
                if (message is not ("1" or "2"))
                    return;

                await using CancellationTokenRegistration registration = cancellationToken.Register(() => canceled.TrySetResult());

                if (_received.Count == 2)
                    bothProcessing.TrySetResult();

                await (message == "1" ? releaseFirst : releaseSecond).Task.WaitAsync(Timeout, CancellationToken.None);
            },
            channelsCount: 2);
        await PublishAsync("1", "2", "3", "4");
        await bothProcessing.Task.WaitAsync(Timeout);

        Task reconnecting = DisconnectAsync(cause);
        await canceled.Task.WaitAsync(Timeout);
        releaseFirst.SetResult();
        await WaitUntilAsync(() => GetAcknowledged().Count == 1);
        await Task.Delay(ConnectionCheckDelay);

        _received.Order().ShouldBe(["1", "2"]);
        _sessions.ShouldBeEmpty();

        releaseSecond.SetResult();
        await reconnecting.WaitAsync(Timeout);
        await WaitUntilAsync(() => _received.Count == 4);
        await Helper.WaitUntilAllMessagesAreConsumedAsync(Timeout);
        _received.Order().ShouldBe(["1", "2", "3", "4"]);
        GetAcknowledged().ShouldBe(["1", "2", "3", "4"]);
        ClientFactory.LateAcknowledgments.ShouldBeEmpty();
    }

    [Fact]
    public async Task DisconnectAsync_ShouldNotConnectAgain_WhenConnectionIsLostMeanwhile()
    {
        TaskCompletionSource processing = CreateSource();
        TaskCompletionSource release = CreateSource();
        await RunHostAsync(async (_, _) =>
        {
            processing.TrySetResult();
            await release.Task.WaitAsync(Timeout, CancellationToken.None);
        });
        await PublishAsync("1");
        await processing.Task.WaitAsync(Timeout);

        Task disconnecting = Client.DisconnectAsync().AsTask();
        ClientFactory.LoseConnection(DefaultClientId);
        await Task.Delay(ConnectionCheckDelay);
        disconnecting.IsCompleted.ShouldBeFalse();

        release.SetResult();
        await disconnecting.WaitAsync(Timeout);
        await Task.Delay(ConnectionCheckDelay);

        Client.Status.ShouldBe(ClientStatus.Disconnected);
        _sessions.ShouldBeEmpty();
        GetAcknowledged().ShouldBeEmpty();

        await Client.ConnectAsync();
        await WaitUntilAsync(() => GetAcknowledged().Count == 1);
        _received.ShouldBe(["1", "1"]);
    }

    // The disconnection is requested when the client is already connecting again, and the broker has more messages than the queue can hold
    [Fact]
    public async Task DisconnectAsync_ShouldReceiveNothing_WhenClientIsConnectingAgain()
    {
        await RunHostAsync((_, _) => Task.CompletedTask);
        TaskCompletionSource<Task> disconnectingSource = CreateSource<Task>();
        TaskCompletionSource releaseDisconnection = CreateSource();
        int receivedCount = 0;
        Client.Disconnecting.AddHandler(async _ => await releaseDisconnection.Task.WaitAsync(Timeout));
        Client.SessionOpening.AddHandler(_ =>
        {
            if (!disconnectingSource.Task.IsCompleted)
                disconnectingSource.SetResult(Client.DisconnectAsync().AsTask());

            return ValueTask.CompletedTask;
        });
        Client.MessageReceived.AddHandler(_ =>
        {
            Interlocked.Increment(ref receivedCount);

            return ValueTask.CompletedTask;
        });

        ClientFactory.LoseConnection(DefaultClientId);
        await PublishAsync("1", "2", "3", "4", "5");
        Task disconnecting = await disconnectingSource.Task.WaitAsync(Timeout);
        await Task.Delay(ConnectionCheckDelay);

        receivedCount.ShouldBe(0);
        Client.IsConnected.ShouldBeFalse();

        releaseDisconnection.SetResult();
        await disconnecting.WaitAsync(Timeout);
        Client.Status.ShouldBe(ClientStatus.Disconnected);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(5);

        await Client.ConnectAsync();
        await WaitUntilAsync(() => GetAcknowledged().Count == 5);
        _received.ShouldBe(["1", "2", "3", "4", "5"]);
    }

    [Fact]
    public async Task DisconnectAsync_ShouldComplete_WhenConsumerIsStoppedAndQueueIsFull()
    {
        await RunHostAsync((_, _) => Task.CompletedTask);
        await Consumer.StopAsync().AsTask().WaitAsync(Timeout);
        await PublishAsync("1", "2", "3", "4", "5");
        await Task.Delay(50);

        await Client.DisconnectAsync().AsTask().WaitAsync(Timeout);

        DefaultClientSession.GetPendingMessagesCount().ShouldBe(5);
        await Client.ConnectAsync();
        await WaitUntilAsync(() => GetAcknowledged().Count == 5);
        _received.ShouldBe(["1", "2", "3", "4", "5"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Publish_ShouldFailAndLetClientReconnect_WhenCalledBySubscriber(bool isAcknowledgmentFailed)
    {
        TaskCompletionSource processing = CreateSource();
        TaskCompletionSource interrupted = CreateSource();
        TaskCompletionSource closing = CreateSource();
        TaskCompletionSource published = CreateSource();
        await RunHostAsync(
            async (message, cancellationToken) =>
            {
                if (message != "2" || _received.Count(content => content == "2") > 1)
                    return;

                await using CancellationTokenRegistration registration = cancellationToken.Register(() => interrupted.TrySetResult());
                processing.TrySetResult();
                await (isAcknowledgmentFailed ? closing : interrupted).Task.WaitAsync(Timeout, CancellationToken.None);

                try
                {
                    await PublishFromConsumerClientAsync().WaitAsync(Timeout, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    _publishFailures.Enqueue(ex);
                    throw;
                }
                finally
                {
                    published.TrySetResult();
                }
            },
            channelsCount: 2);

        if (isAcknowledgmentFailed)
        {
            ClientFactory.Acknowledging = async (_, _) =>
            {
                ClientFactory.Acknowledging = null;
                await processing.Task.WaitAsync(Timeout, CancellationToken.None);
                throw new MqttCommunicationTimedOutException();
            };

            // The subscriber publishes while the broken connection is still up
            ClientFactory.Disconnecting = async _ =>
            {
                ClientFactory.Disconnecting = null;
                closing.TrySetResult();
                await published.Task.WaitAsync(Timeout);
            };
        }

        await PublishAsync("1", "2");
        await processing.Task.WaitAsync(Timeout);

        if (!isAcknowledgmentFailed)
            ClientFactory.LoseConnection(DefaultClientId);

        await WaitUntilAsync(() => _sessions.Count == 1);
        await WaitUntilAsync(() => _received.Count(content => content == "2") == 2);
        await Helper.WaitUntilAllMessagesAreConsumedAsync(Timeout);

        _publishFailures.Single().ShouldBeOfType<ProduceException>();
        Client.IsConnected.ShouldBeTrue();
    }

    [Theory]
    [InlineData("disconnecting")]
    [InlineData("connection closing")]
    [InlineData("disconnected")]
    [InlineData("initializing")]
    [InlineData("session opening")]
    [InlineData("connected")]
    public async Task DisconnectAsync_ShouldWin_WhenRequestedDuringReconnection(string moment)
    {
        await RunHostAsync((_, _) => Task.CompletedTask);
        TaskCompletionSource<Task> disconnectingSource = CreateSource<Task>();

        switch (moment)
        {
            case "disconnecting":
                Client.Disconnecting.AddHandler(OnClientEventAsync);
                break;
            case "connection closing":
                Client.ConnectionClosing.AddHandler(OnClientEventAsync);
                break;
            case "disconnected":
                Client.Disconnected.AddHandler(OnClientEventAsync);
                break;
            case "initializing":
                Client.Initializing.AddHandler(OnClientEventAsync);
                break;
            case "session opening":
                Client.SessionOpening.AddHandler(_ => OnClientEventAsync(null));
                break;
            case "connected":
                Client.Connected.AddHandler(OnClientEventAsync);
                break;
        }

        await Client.ReconnectAsync().AsTask().WaitAsync(Timeout);
        Task disconnecting = await disconnectingSource.Task.WaitAsync(Timeout);
        await disconnecting.WaitAsync(Timeout);
        await WaitUntilAsync(() => Client.Status == ClientStatus.Disconnected);
        await Task.Delay(ConnectionCheckDelay);

        Client.Status.ShouldBe(ClientStatus.Disconnected);
        Client.IsConnected.ShouldBeFalse();

        ValueTask OnClientEventAsync(BrokerClient? client)
        {
            if (!disconnectingSource.Task.IsCompleted)
                disconnectingSource.TrySetResult(Client.DisconnectAsync().AsTask());

            return ValueTask.CompletedTask;
        }
    }

    [Theory]
    [InlineData("connection broken", false)]
    [InlineData("connection broken", true)]
    [InlineData("connection closing handler", false)]
    [InlineData("connection closing handler", true)]
    [InlineData("disconnected handler", false)]
    [InlineData("disconnected handler", true)]
    public async Task ConnectAsync_ShouldConsumeAgain_WhenDisconnectionFailed(string failure, bool isReconnecting)
    {
        await RunHostAsync((_, _) => Task.CompletedTask);
        await PublishAsync("1");
        await Helper.WaitUntilAllMessagesAreConsumedAsync(Timeout);
        int failuresCount = 0;

        switch (failure)
        {
            case "connection broken":
                ClientFactory.Disconnecting = _ =>
                {
                    ClientFactory.LoseConnection(DefaultClientId);

                    return Interlocked.Increment(ref failuresCount) == 1
                        ? throw new MqttCommunicationException("The connection is broken.")
                        : Task.CompletedTask;
                };
                break;
            case "connection closing handler":
                Client.ConnectionClosing.AddHandler(FailOnce);
                break;
            case "disconnected handler":
                Client.Disconnected.AddHandler(FailOnce);
                break;
        }

        if (isReconnecting)
        {
            await Client.ReconnectAsync().AsTask().WaitAsync(Timeout);
        }
        else
        {
            await Should.ThrowAsync<Exception>(Client.DisconnectAsync().AsTask().WaitAsync(Timeout));
            Client.Status.ShouldBe(ClientStatus.Disconnected);
            Client.IsConnected.ShouldBeFalse();
            await Client.ConnectAsync().AsTask().WaitAsync(Timeout);
        }

        await PublishAsync("2");
        await WaitUntilAsync(() => GetAcknowledged().Count == 2);
        _received.ShouldBe(["1", "2"]);
        failuresCount.ShouldBe(1);

        ValueTask FailOnce(BrokerClient client) =>
            Interlocked.Increment(ref failuresCount) == 1
                ? throw new InvalidOperationException("The handler failed.")
                : ValueTask.CompletedTask;
    }

    private static TaskCompletionSource CreateSource() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static TaskCompletionSource<T> CreateSource<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        await AsyncTestingUtil.WaitAsync(condition, Timeout);

        // The wait doesn't throw when it times out
        condition.Invoke().ShouldBeTrue();
    }

    private async Task RunHostAsync(
        Func<string, CancellationToken, Task> handler,
        int channelsCount = 1,
        int? batchSize = null)
    {
        await Host.ConfigureServicesAndRunAsync(services =>
        {
            SilverbackBuilder builder = services
                .AddLogging()
                .AddSilverback()
                .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
                .AddMqttClients(clients => clients
                    .ConnectViaTcp("e2e-mqtt-broker")
                    .AddClient(client => client
                        .WithClientId(DefaultClientId)
                        .RequestPersistentSession()
                        .EnableParallelProcessing(channelsCount)
                        .Produce<TestEventTwo>(endpoint => endpoint.ProduceTo("e2e/other").WithAtLeastOnceQoS())
                        .Consume<TestEventOne>(endpoint =>
                        {
                            endpoint.ConsumeFrom(DefaultTopicName).WithAtLeastOnceQoS();

                            if (batchSize is { } size)
                                endpoint.EnableBatchProcessing(size, TimeSpan.FromMinutes(1));
                        }))
                    .AddClient(client => client
                        .WithClientId("other-client")
                        .Produce<TestEventOne>(endpoint => endpoint.ProduceTo(DefaultTopicName).WithAtLeastOnceQoS())));

            if (batchSize == null)
                builder.AddDelegateSubscriber<TestEventOne, CancellationToken>(HandleAsync);
            else
                builder.AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>, CancellationToken>(HandleBatchAsync);

            services.AddSingleton<IMqttNetClientFactory, RecordingMqttNetClientFactory>();
        });

        Client.SessionOpening.AddHandler(sessionNumber =>
        {
            _sessions.Enqueue(sessionNumber);

            return ValueTask.CompletedTask;
        });

        async Task HandleAsync(TestEventOne message, CancellationToken cancellationToken)
        {
            string content = message.ContentEventOne.ShouldNotBeNull();
            _received.Enqueue(content);
            await handler.Invoke(content, cancellationToken);
        }

        async Task HandleBatchAsync(IAsyncEnumerable<TestEventOne> messages, CancellationToken cancellationToken)
        {
            await foreach (TestEventOne message in messages.WithCancellation(CancellationToken.None))
            {
                _received.Enqueue(message.ContentEventOne.ShouldNotBeNull());
            }

            await handler.Invoke("batch", cancellationToken);
        }
    }

    private Task DisconnectAsync(string cause) => cause switch
    {
        "disconnect" => Client.DisconnectAsync().AsTask(),
        "host shutdown" => Host.ServiceProvider.GetRequiredService<IHost>().StopAsync(),
        "reconnect" => Client.ReconnectAsync().AsTask(),
        "reconnect by consumer" => Consumer.TriggerReconnectAsync().AsTask(),
        _ => throw new ArgumentOutOfRangeException(nameof(cause), cause, null)
    };

    private async Task PublishAsync(params string[] contents)
    {
        using IServiceScope scope = Host.ServiceProvider.CreateScope();
        IPublisher publisher = scope.ServiceProvider.GetRequiredService<IPublisher>();

        foreach (string content in contents)
        {
            await publisher.PublishEventAsync(new TestEventOne { ContentEventOne = content });
        }
    }

    private async Task PublishFromConsumerClientAsync()
    {
        using IServiceScope scope = Host.ServiceProvider.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IPublisher>().PublishEventAsync(new TestEventTwo { ContentEventTwo = "other" });
    }

    private List<string> GetAcknowledged() => [.. ClientFactory.Acknowledgments.Select(payload => payload.Split('"')[3])];
}
