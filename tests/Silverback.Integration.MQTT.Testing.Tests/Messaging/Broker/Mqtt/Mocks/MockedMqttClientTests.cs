// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MQTTnet;
using MQTTnet.Exceptions;
using MQTTnet.Protocol;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Broker.Mqtt.Mocks;
using Silverback.Messaging.Configuration.Mqtt;
using Xunit;

namespace Silverback.Tests.Integration.Mqtt.Testing.Messaging.Broker.Mqtt.Mocks;

public class MockedMqttClientTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task SubscribeAsync_ShouldGrantRequestedQualityOfService()
    {
        using InMemoryMqttBroker broker = new();
        using MockedMqttClient client = await CreateConnectedClientAsync(broker);

        MqttClientSubscribeResult result = await client.SubscribeAsync(
            new MqttClientSubscribeOptionsBuilder()
                .WithTopicFilter("topic1")
                .WithTopicFilter("topic2", MqttQualityOfServiceLevel.AtLeastOnce)
                .WithTopicFilter("topic3", MqttQualityOfServiceLevel.ExactlyOnce)
                .Build());

        result.Items.Select(item => item.ResultCode).ShouldBe(
        [
            MqttClientSubscribeResultCode.GrantedQoS0,
            MqttClientSubscribeResultCode.GrantedQoS1,
            MqttClientSubscribeResultCode.GrantedQoS2
        ]);
    }

    // Like the real client, which leaves the other invalid filters (e.g. 'topic/sub#') to the broker
    [Theory]
    [InlineData("topic/#/sub")]
    [InlineData("#/sub")]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The action is awaited before disposing")]
    public async Task SubscribeAsync_ShouldThrow_WhenMultiLevelWildcardIsNotLast(string topicFilter)
    {
        using InMemoryMqttBroker broker = new();
        using MockedMqttClient client = await CreateConnectedClientAsync(broker);

        Func<Task> act = () => client.SubscribeAsync(
            new MqttClientSubscribeOptionsBuilder()
                .WithTopicFilter(topicFilter)
                .Build());

        await act.ShouldThrowAsync<MqttProtocolViolationException>();
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The action is awaited before disposing")]
    public async Task ConnectAsync_ShouldLeaveClientDisconnectedWithoutSession_WhenConnectionDelayCanceled()
    {
        using InMemoryMqttBroker broker = new();
        IMockedMqttOptions mockOptions = CreateMockOptions(TimeSpan.FromHours(1));
        using MockedMqttClient client = new(broker, mockOptions);
        using CancellationTokenSource cancellationTokenSource = new(TimeSpan.FromMilliseconds(50));

        Func<Task> act = () => client.ConnectAsync(CreateOptions(), cancellationTokenSource.Token);

        (await act.ShouldThrowAsync<OperationCanceledException>()).CancellationToken.ShouldBe(cancellationTokenSource.Token);
        client.IsConnected.ShouldBeFalse();
        Should.Throw<InvalidOperationException>(() => broker.GetClientSession("client"));
    }

    [Fact]
    public async Task ConnectAsync_ShouldConnect_WhenPreviousConnectionDelayWasCanceled()
    {
        using InMemoryMqttBroker broker = new();
        IMockedMqttOptions mockOptions = CreateMockOptions(TimeSpan.FromHours(1));
        using MockedMqttClient client = new(broker, mockOptions);
        using CancellationTokenSource cancellationTokenSource = new(TimeSpan.FromMilliseconds(50));

        try
        {
            await client.ConnectAsync(CreateOptions(), cancellationTokenSource.Token);
        }
        catch (OperationCanceledException)
        {
            // Expected
        }

        mockOptions.ConnectionDelay.Returns(TimeSpan.Zero);
        await client.ConnectAsync(CreateOptions());

        client.IsConnected.ShouldBeTrue();
        broker.GetClientSession("client").ShouldNotBeNull();
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The action is awaited before disposing")]
    public async Task ConnectAsync_ShouldThrow_WhenCalledConcurrently()
    {
        using InMemoryMqttBroker broker = new();
        IMockedMqttOptions mockOptions = CreateMockOptions(TimeSpan.FromHours(1));
        using MockedMqttClient client = new(broker, mockOptions);
        using CancellationTokenSource cancellationTokenSource = new();
        Task firstConnectTask = client.ConnectAsync(CreateOptions(), cancellationTokenSource.Token);

        Func<Task> act = () => client.ConnectAsync(CreateOptions());

        (await act.ShouldThrowAsync<InvalidOperationException>()).Message.ShouldBe("ConnectAsync shouldn't be called concurrently.");

        await cancellationTokenSource.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(firstConnectTask.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The handlers complete before disposing")]
    public async Task ConnectAsync_ShouldRaiseConnectingBeforeReceivingMessages()
    {
        using InMemoryMqttBroker broker = new();
        using MockedMqttClient publisher = await CreateConnectedClientAsync(broker, "publisher");
        using MockedMqttClient client = await CreateSubscribedClientAsync(broker);
        MqttClientOptions options = client.Options!;
        await client.DisconnectAsync();
        await publisher.PublishAsync(CreateMessage("1"));

        ConcurrentQueue<string> events = new();

        client.ConnectingAsync += async args =>
        {
            args.ClientOptions.ShouldBeSameAs(options);
            client.IsConnected.ShouldBeFalse();
            await Task.Delay(50);
            events.Enqueue("connecting 1");
        };

        client.ConnectingAsync += _ =>
        {
            events.Enqueue("connecting 2");
            return Task.CompletedTask;
        };

        client.ApplicationMessageReceivedAsync += args =>
        {
            events.Enqueue($"received {args.ApplicationMessage.ConvertPayloadToString()}");
            return Task.CompletedTask;
        };

        await client.ConnectAsync(options);
        await AsyncTestingUtil.WaitAsync(() => events.Count >= 3);

        events.ShouldBe(["connecting 1", "connecting 2", "received 1"]);
    }

    // Like MQTTnet, whose disconnection waits for the handlers
    [Fact]
    public async Task ConnectAsync_ShouldRaiseConnectingAfterMessageHandlersOfPreviousConnection_WhenHandlerIsSlow()
    {
        using InMemoryMqttBroker broker = new();
        using MockedMqttClient publisher = await CreateConnectedClientAsync(broker, "publisher");
        using MockedMqttClient client = await CreateSubscribedClientAsync(broker);
        MqttClientOptions options = client.Options!;
        TaskCompletionSource handlerStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource handlerReleased = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ConcurrentQueue<string> events = new();

        client.ApplicationMessageReceivedAsync += async args =>
        {
            handlerStarted.TrySetResult();
            await handlerReleased.Task;
            events.Enqueue($"handled {args.ApplicationMessage.Dup}");
        };

        // A second handler that returns immediately must not hide that the first one is still running
        client.ApplicationMessageReceivedAsync += _ => Task.CompletedTask;

        client.ConnectingAsync += _ =>
        {
            events.Enqueue("connecting");
            return Task.CompletedTask;
        };

        await publisher.PublishAsync(CreateMessage("1"));
        await handlerStarted.Task.WaitAsync(TestTimeout);

        Task disconnectTask = client.DisconnectAsync();
        Task connectTask = client.ConnectAsync(options);
        await Task.Delay(50);

        disconnectTask.IsCompleted.ShouldBeFalse();
        connectTask.IsCompleted.ShouldBeFalse();
        client.IsConnected.ShouldBeFalse();
        events.ShouldBeEmpty();

        handlerReleased.SetResult();
        await disconnectTask.WaitAsync(TestTimeout);
        await connectTask.WaitAsync(TestTimeout);
        await AsyncTestingUtil.WaitAsync(() => events.Count >= 3);

        events.ShouldBe(["handled False", "connecting", "handled True"]);
    }

    [Fact]
    public async Task DisconnectAsync_ShouldDisconnectWithoutWaitingForMessageHandlers_WhenCanceled()
    {
        using InMemoryMqttBroker broker = new();
        using MockedMqttClient publisher = await CreateConnectedClientAsync(broker, "publisher");
        using MockedMqttClient client = await CreateSubscribedClientAsync(broker);
        using CancellationTokenSource cancellationTokenSource = new();
        TaskCompletionSource handlerStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource handlerReleased = new(TaskCreationOptions.RunContinuationsAsynchronously);

        client.ApplicationMessageReceivedAsync += async _ =>
        {
            handlerStarted.TrySetResult();
            await handlerReleased.Task;
        };

        await publisher.PublishAsync(CreateMessage("1"));
        await handlerStarted.Task.WaitAsync(TestTimeout);

        Task disconnectTask = client.DisconnectAsync(new MqttClientDisconnectOptions(), cancellationTokenSource.Token);
        disconnectTask.IsCompleted.ShouldBeFalse();
        await cancellationTokenSource.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(disconnectTask.WaitAsync(TestTimeout));
        client.IsConnected.ShouldBeFalse();
        handlerReleased.SetResult();
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The handler completes before disposing")]
    public async Task ConnectAsync_ShouldRaiseConnectingOncePerAttempt()
    {
        using InMemoryMqttBroker broker = new();
        IMockedMqttOptions mockOptions = CreateMockOptions(TimeSpan.FromHours(1));
        using MockedMqttClient client = new(broker, mockOptions);
        using CancellationTokenSource cancellationTokenSource = new();
        int connectingCount = 0;

        client.ConnectingAsync += _ =>
        {
            connectingCount++;
            return cancellationTokenSource.CancelAsync();
        };

        await Should.ThrowAsync<OperationCanceledException>(
            client.ConnectAsync(CreateOptions(), cancellationTokenSource.Token).WaitAsync(TestTimeout));
        connectingCount.ShouldBe(1);

        // Not raised if the token is already canceled
        await Should.ThrowAsync<OperationCanceledException>(
            client.ConnectAsync(CreateOptions(), cancellationTokenSource.Token).WaitAsync(TestTimeout));
        connectingCount.ShouldBe(1);

        mockOptions.ConnectionDelay.Returns(TimeSpan.Zero);
        await client.ConnectAsync(CreateOptions());

        connectingCount.ShouldBe(2);
        client.IsConnected.ShouldBeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConnectAsync_ShouldFail_WhenDisconnectedOrDisposedWhileConnecting(bool isDisposed)
    {
        using InMemoryMqttBroker broker = new();
        IMockedMqttOptions mockOptions = CreateMockOptions(TimeSpan.FromHours(1));
        MockedMqttClient client = new(broker, mockOptions);

        Task connectTask = client.ConnectAsync(CreateOptions());

        if (isDisposed)
            client.Dispose();
        else
            await client.DisconnectAsync();

        await Should.ThrowAsync<OperationCanceledException>(connectTask.WaitAsync(TestTimeout));
        client.IsConnected.ShouldBeFalse();
        Should.Throw<InvalidOperationException>(() => broker.GetClientSession("client"));
    }

    [Fact]
    public async Task ConnectAsync_ShouldThrow_WhenAbortedAttemptIsStillRunning()
    {
        using InMemoryMqttBroker broker = new();
        using MockedMqttClient client = new(broker, CreateMockOptions());
        TaskCompletionSource connectingReleased = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int connectingCount = 0;
        client.ConnectingAsync += _ => ++connectingCount == 1 ? connectingReleased.Task : Task.CompletedTask;

        Task abortedConnectTask = client.ConnectAsync(CreateOptions());
        await client.DisconnectAsync();

        InvalidOperationException exception = await Should.ThrowAsync<InvalidOperationException>(
            client.ConnectAsync(CreateOptions()).WaitAsync(TestTimeout));
        exception.Message.ShouldBe("ConnectAsync shouldn't be called concurrently.");

        connectingReleased.SetResult();
        await Should.ThrowAsync<OperationCanceledException>(abortedConnectTask.WaitAsync(TestTimeout));

        await client.ConnectAsync(CreateOptions()).WaitAsync(TestTimeout);
        client.IsConnected.ShouldBeTrue();
        connectingCount.ShouldBe(2);
    }

    [Fact]
    public async Task ConnectAsync_ShouldNotRaiseConnecting_WhenAbortedWhileMessageHandlerIsRunning()
    {
        using InMemoryMqttBroker broker = new();
        using MockedMqttClient publisher = await CreateConnectedClientAsync(broker, "publisher");
        using MockedMqttClient client = await CreateSubscribedClientAsync(broker);
        TaskCompletionSource handlerStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource handlerReleased = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int connectingCount = 0;

        client.ApplicationMessageReceivedAsync += _ =>
        {
            handlerStarted.TrySetResult();
            return handlerReleased.Task;
        };

        client.ConnectingAsync += _ =>
        {
            connectingCount++;
            return Task.CompletedTask;
        };

        await publisher.PublishAsync(CreateMessage("1"));
        await handlerStarted.Task.WaitAsync(TestTimeout);
        Task firstDisconnectTask = client.DisconnectAsync();

        Task connectTask = client.ConnectAsync(client.Options!);
        Task secondDisconnectTask = client.DisconnectAsync();

        // Fails without waiting for the handler
        await Should.ThrowAsync<OperationCanceledException>(connectTask.WaitAsync(TestTimeout));
        connectingCount.ShouldBe(0);
        firstDisconnectTask.IsCompleted.ShouldBeFalse();
        secondDisconnectTask.IsCompleted.ShouldBeFalse();

        handlerReleased.SetResult();
        await Task.WhenAll(firstDisconnectTask, secondDisconnectTask).WaitAsync(TestTimeout);
        await client.ConnectAsync(client.Options!).WaitAsync(TestTimeout);
        connectingCount.ShouldBe(1);
        client.IsConnected.ShouldBeTrue();
    }

    [Fact]
    public async Task ConnectAsync_ShouldConnect_WhenConnectionWasClosedThroughBroker()
    {
        using InMemoryMqttBroker broker = new();
        using MockedMqttClient client = await CreateConnectedClientAsync(broker);

        broker.Disconnect(client);
        client.IsConnected.ShouldBeFalse();

        await client.ConnectAsync(CreateOptions()).WaitAsync(TestTimeout);
        client.IsConnected.ShouldBeTrue();
        client.OpenSession.ShouldBe(broker.GetClientSession("client"));
    }

    [Fact]
    public async Task ConnectAsync_ShouldThrowWithoutRaisingConnecting_WhenAlreadyConnected()
    {
        using InMemoryMqttBroker broker = new();
        using MockedMqttClient client = await CreateConnectedClientAsync(broker);
        int connectingCount = 0;

        client.ConnectingAsync += _ =>
        {
            connectingCount++;
            return Task.CompletedTask;
        };

        InvalidOperationException exception = await Should.ThrowAsync<InvalidOperationException>(
            client.ConnectAsync(CreateOptions()).WaitAsync(TestTimeout));

        exception.Message.ShouldBe("It is not allowed to connect with a server after the connection is established.");
        connectingCount.ShouldBe(0);
        client.IsConnected.ShouldBeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisconnectAsync_ShouldCloseConnection_WhenClientIdWasModifiedAfterConnecting(bool isSessionPersistent)
    {
        using InMemoryMqttBroker broker = new();
        using MockedMqttClient client = new(broker, CreateMockOptions());
        MqttClientOptions options = CreateOptions("client", isSessionPersistent);
        await client.ConnectAsync(options);
        ClientSession session = client.OpenSession.ShouldNotBeNull();

        options.ClientId = "other";
        await client.DisconnectAsync();

        session.IsConnected.ShouldBeFalse();

        if (isSessionPersistent)
            broker.GetClientSession("client").ShouldBe(session);
        else
            Should.Throw<InvalidOperationException>(() => broker.GetClientSession("client"));

        await client.ConnectAsync(options).WaitAsync(TestTimeout);
        client.IsConnected.ShouldBeTrue();
        client.OpenSession.ShouldBe(broker.GetClientSession("other"));
    }

    [Fact]
    public async Task ConnectAsync_ShouldWaitForMessageHandler_WhenSessionWasTakenOver()
    {
        using InMemoryMqttBroker broker = new();
        using MockedMqttClient publisher = await CreateConnectedClientAsync(broker, "publisher");
        using MockedMqttClient client = await CreateSubscribedClientAsync(broker);
        TaskCompletionSource handlerStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource handlerReleased = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ConcurrentQueue<string> events = new();

        client.ApplicationMessageReceivedAsync += async args =>
        {
            handlerStarted.TrySetResult();
            await handlerReleased.Task;

            if (!args.ApplicationMessage.Dup)
                events.Enqueue("handled");
        };

        client.ConnectingAsync += _ =>
        {
            events.Enqueue("connecting");
            return Task.CompletedTask;
        };

        await publisher.PublishAsync(CreateMessage("1"));
        await handlerStarted.Task.WaitAsync(TestTimeout);

        using MockedMqttClient otherClient = new(broker, CreateMockOptions());
        await otherClient.ConnectAsync(client.Options!);
        Task connectTask = client.ConnectAsync(client.Options!);
        await Task.Delay(50);

        events.ShouldBeEmpty();
        connectTask.IsCompleted.ShouldBeFalse();

        handlerReleased.SetResult();
        await connectTask.WaitAsync(TestTimeout);

        events.ShouldBe(["handled", "connecting"]);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The action is awaited before disposing")]
    public async Task ConnectAsync_ShouldConnect_WhenConnectingHandlerFailedPreviousAttempt()
    {
        using InMemoryMqttBroker broker = new();
        using MockedMqttClient client = new(broker, CreateMockOptions());
        int connectingCount = 0;
        client.ConnectingAsync += _ => ++connectingCount == 1 ? throw new InvalidOperationException("test") : Task.CompletedTask;

        Func<Task> act = () => client.ConnectAsync(CreateOptions());

        (await act.ShouldThrowAsync<InvalidOperationException>()).Message.ShouldBe("test");
        client.IsConnected.ShouldBeFalse();
        Should.Throw<InvalidOperationException>(() => broker.GetClientSession("client"));

        await client.ConnectAsync(CreateOptions());
        client.IsConnected.ShouldBeTrue();
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The action is awaited before disposing")]
    public async Task DisconnectAsync_ShouldThrow_WhenConnectAsyncWasNeverCalled()
    {
        using InMemoryMqttBroker broker = new();
        using MockedMqttClient client = new(broker, Substitute.For<IMockedMqttOptions>());

        Func<Task> act = () => client.DisconnectAsync(new MqttClientDisconnectOptions());

        await act.ShouldThrowAsync<InvalidOperationException>();
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The action is awaited before disposing")]
    public async Task PublishAsync_ShouldThrow_WhenConnectAsyncWasNeverCalled()
    {
        using InMemoryMqttBroker broker = new();
        using MockedMqttClient client = new(broker, Substitute.For<IMockedMqttOptions>());

        Func<Task> act = () => client.PublishAsync(new MqttApplicationMessageBuilder().WithTopic("topic").Build());

        (await act.ShouldThrowAsync<InvalidOperationException>()).Message.ShouldBe("The client is not connected.");
        broker.GetMessages("topic").ShouldBeEmpty();
    }

    [Fact]
    public async Task PublishAsync_ShouldAcknowledgeDeliveredMessage_WhenSubscriberHasNoMessageHandler()
    {
        using InMemoryMqttBroker broker = new();
        using MockedMqttClient client = await CreateConnectedClientAsync(broker);
        await client.SubscribeAsync(
            new MqttClientSubscribeOptionsBuilder()
                .WithTopicFilter("topic", MqttQualityOfServiceLevel.AtLeastOnce)
                .Build());

        await client.PublishAsync(
            new MqttApplicationMessageBuilder()
                .WithTopic("topic")
                .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
                .Build());

        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
        await broker.WaitUntilAllMessagesAreConsumedAsync([], timeout.Token);

        broker.GetClientSession("client").GetPendingMessagesCount().ShouldBe(0);
    }

    [Fact]
    public async Task OnSessionTakenOver_ShouldReportNormalDisconnection_WhenConnectAsyncWasNeverCalled()
    {
        using InMemoryMqttBroker broker = new();
        using MockedMqttClient client = new(broker, Substitute.For<IMockedMqttOptions>());
        TaskCompletionSource<MqttClientDisconnectedEventArgs> disconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        client.DisconnectedAsync += args =>
        {
            disconnected.TrySetResult(args);
            return Task.CompletedTask;
        };

        client.OnSessionTakenOver();

        MqttClientDisconnectedEventArgs eventArgs = await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(5));
        eventArgs.Reason.ShouldBe(MqttClientDisconnectReason.NormalDisconnection);
    }

    [Fact]
    public async Task PingAsync_ShouldComplete()
    {
        using InMemoryMqttBroker broker = new();
        using MockedMqttClient client = await CreateConnectedClientAsync(broker);

        Task pingTask = client.PingAsync();

        pingTask.IsCompletedSuccessfully.ShouldBeTrue();
        await pingTask;
    }

    [Fact]
    public async Task SendEnhancedAuthenticationExchangeDataAsync_ShouldComplete()
    {
        using InMemoryMqttBroker broker = new();
        using MockedMqttClient client = await CreateConnectedClientAsync(broker);

        Task sendTask = client.SendEnhancedAuthenticationExchangeDataAsync(new MqttEnhancedAuthenticationExchangeData());

        sendTask.IsCompletedSuccessfully.ShouldBeTrue();
        await sendTask;
    }

    private static IMockedMqttOptions CreateMockOptions(TimeSpan connectionDelay = default)
    {
        IMockedMqttOptions mockOptions = Substitute.For<IMockedMqttOptions>();
        mockOptions.ConnectionDelay.Returns(connectionDelay);

        return mockOptions;
    }

    private static MqttClientOptions CreateOptions(string clientId = "client", bool isSessionPersistent = false) =>
        new MqttClientOptionsBuilder()
            .WithClientId(clientId)
            .WithTcpServer("server")
            .WithCleanSession(!isSessionPersistent)
            .WithSessionExpiryInterval(isSessionPersistent ? uint.MaxValue : 0)
            .Build();

    private static MqttApplicationMessage CreateMessage(string payload) =>
        new MqttApplicationMessageBuilder()
            .WithTopic("topic")
            .WithPayload(payload)
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
            .Build();

    private static async Task<MockedMqttClient> CreateConnectedClientAsync(
        InMemoryMqttBroker broker,
        string clientId = "client",
        bool isSessionPersistent = false)
    {
        MockedMqttClient client = new(broker, CreateMockOptions());
        await client.ConnectAsync(CreateOptions(clientId, isSessionPersistent));

        return client;
    }

    private static async Task<MockedMqttClient> CreateSubscribedClientAsync(InMemoryMqttBroker broker)
    {
        MockedMqttClient client = await CreateConnectedClientAsync(broker, isSessionPersistent: true);
        await client.SubscribeAsync(
            new MqttClientSubscribeOptionsBuilder()
                .WithTopicFilter("topic", MqttQualityOfServiceLevel.AtLeastOnce)
                .Build());

        return client;
    }
}
