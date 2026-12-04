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
using MQTTnet.Formatter;
using MQTTnet.Packets;
using MQTTnet.Protocol;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Broker.Mqtt.Mocks;
using Silverback.Messaging.Configuration.Mqtt;
using Xunit;

namespace Silverback.Tests.Integration.Mqtt.Testing.Messaging.Broker.Mqtt.Mocks;

public class MockedMqttClientTests
{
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
        IMockedMqttOptions mockOptions = Substitute.For<IMockedMqttOptions>();
        mockOptions.ConnectionDelay.Returns(TimeSpan.FromHours(1));
        using MockedMqttClient client = new(broker, mockOptions);
        using CancellationTokenSource cancellationTokenSource = new(TimeSpan.FromMilliseconds(50));

        Func<Task> act = () => client.ConnectAsync(CreateOptions(), cancellationTokenSource.Token);

        await act.ShouldThrowAsync<OperationCanceledException>();
        client.IsConnected.ShouldBeFalse();
        Should.Throw<InvalidOperationException>(() => broker.GetClientSession("client"));
    }

    [Fact]
    public async Task ConnectAsync_ShouldConnect_WhenPreviousConnectionDelayWasCanceled()
    {
        using InMemoryMqttBroker broker = new();
        IMockedMqttOptions mockOptions = Substitute.For<IMockedMqttOptions>();
        mockOptions.ConnectionDelay.Returns(TimeSpan.FromHours(1));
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
        IMockedMqttOptions mockOptions = Substitute.For<IMockedMqttOptions>();
        mockOptions.ConnectionDelay.Returns(TimeSpan.FromHours(1));
        using MockedMqttClient client = new(broker, mockOptions);
        using CancellationTokenSource cancellationTokenSource = new();
        Task firstConnectTask = client.ConnectAsync(CreateOptions(), cancellationTokenSource.Token);

        Func<Task> act = () => client.ConnectAsync(CreateOptions());

        (await act.ShouldThrowAsync<InvalidOperationException>()).Message.ShouldBe("ConnectAsync shouldn't be called concurrently.");

        await cancellationTokenSource.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(firstConnectTask.WaitAsync(TimeSpan.FromSeconds(5)));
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

    [Theory]
    [InlineData(MqttProtocolVersion.V500, 1)]
    [InlineData(MqttProtocolVersion.V311, 0)]
    public async Task OnSessionTakenOver_ShouldReportDisconnectPacketBeforeDisconnectedEventOnlyForMqtt5(
        MqttProtocolVersion protocolVersion,
        int expectedReportedPacketsCount)
    {
        using InMemoryMqttBroker broker = new();
        IMockedMqttOptions mockOptions = Substitute.For<IMockedMqttOptions>();
        mockOptions.ConnectionDelay.Returns(TimeSpan.Zero);
        ConcurrentQueue<MqttDisconnectPacket> reportedPackets = new();
        using MockedMqttClient client = new(broker, mockOptions, reportedPackets.Enqueue);
        TaskCompletionSource<int> disconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        client.DisconnectedAsync += _ =>
        {
            disconnected.TrySetResult(reportedPackets.Count);
            return Task.CompletedTask;
        };
        await client.ConnectAsync(
            new MqttClientOptionsBuilder()
                .WithClientId("client")
                .WithTcpServer("server")
                .WithProtocolVersion(protocolVersion)
                .Build());

        client.OnSessionTakenOver();

        int reportedPacketsCountAtDisconnection = await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(5));
        reportedPacketsCountAtDisconnection.ShouldBe(expectedReportedPacketsCount);
        reportedPackets.ShouldAllBe(packet => packet.ReasonCode == MqttDisconnectReasonCode.SessionTakenOver);
    }

    [Fact]
    public async Task OnSessionTakenOver_ShouldNotFlowExecutionContextOfCaller()
    {
        using InMemoryMqttBroker broker = new();
        IMockedMqttOptions mockOptions = Substitute.For<IMockedMqttOptions>();
        mockOptions.ConnectionDelay.Returns(TimeSpan.Zero);
        AsyncLocal<string?> callerContext = new();
        TaskCompletionSource<string?> reportedContext = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using MockedMqttClient client = new(broker, mockOptions, _ => reportedContext.TrySetResult(callerContext.Value));
        await client.ConnectAsync(
            new MqttClientOptionsBuilder()
                .WithClientId("client")
                .WithTcpServer("server")
                .WithProtocolVersion(MqttProtocolVersion.V500)
                .Build());
        callerContext.Value = "taking over";

        client.OnSessionTakenOver();

        string? context = await reportedContext.Task.WaitAsync(TimeSpan.FromSeconds(5));
        context.ShouldBeNull();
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

    private static MqttClientOptions CreateOptions() =>
        new MqttClientOptionsBuilder()
            .WithClientId("client")
            .WithTcpServer("server")
            .Build();

    private static async Task<MockedMqttClient> CreateConnectedClientAsync(InMemoryMqttBroker broker)
    {
        IMockedMqttOptions mockOptions = Substitute.For<IMockedMqttOptions>();
        mockOptions.ConnectionDelay.Returns(TimeSpan.Zero);

        MockedMqttClient client = new(broker, mockOptions);
        await client.ConnectAsync(
            new MqttClientOptionsBuilder()
                .WithClientId("client")
                .WithTcpServer("server")
                .Build());

        return client;
    }
}
