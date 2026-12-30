// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using MQTTnet;
using MQTTnet.Packets;
using MQTTnet.Protocol;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Broker.Mqtt.Mocks;
using Silverback.Messaging.Configuration.Mqtt;
using Xunit;

namespace Silverback.Tests.Integration.Mqtt.Testing.Messaging.Broker.Mqtt.Mocks;

public class ClientSessionTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public void Connect_ShouldKeepCurrentConnection_WhenAlreadyConnected()
    {
        MockedMqttClient client1 = CreateClient();
        MockedMqttClient client2 = CreateClient();
        using ClientSession session = new(client1, _ => { });
        session.Connect(client1, false);

        session.Connect(client2, true);

        session.IsConnected.ShouldBeTrue();
        session.Client.ShouldBeSameAs(client1);
        session.IsPersistent.ShouldBeFalse();
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The action is invoked before disposing")]
    public void Subscribe_ShouldThrow_WhenClientOptionsAreNotSet()
    {
        using ClientSession session = new(CreateClient(), _ => { });

        Action act = () => session.Subscribe([new MqttTopicFilter { Topic = "topic" }]);

        act.ShouldThrow<InvalidOperationException>().Message.ShouldBe("Client.Options is null");
    }

    [Fact]
    public async Task PushAsync_ShouldCountMessageAsConsumedOnce_WhenHandlerAcknowledgesAndAutoAcknowledgeIsLeftEnabled()
    {
        MockedMqttClient client = CreateClient();
        int receivedCount = 0;
        TaskCompletionSource secondMessageAcknowledged = new(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ApplicationMessageReceivedAsync += async args =>
        {
            await args.AcknowledgeAsync(CancellationToken.None);

            if (Interlocked.Increment(ref receivedCount) == 2)
                secondMessageAcknowledged.TrySetResult();
        };
        using ClientSession session = new(client, _ => { });
        session.Connect(client, false);

        await session.PushAsync(CreateMessage("topic"), MqttQualityOfServiceLevel.AtLeastOnce);
        await session.PushAsync(CreateMessage("topic"), MqttQualityOfServiceLevel.AtLeastOnce);

        // The messages are delivered one at a time, so the automatic acknowledgment of the first one already happened
        await secondMessageAcknowledged.Task.WaitAsync(TestTimeout);

        session.GetPendingMessagesCount().ShouldBe(0);
        session.GetPendingMessagesCount("topic").ShouldBe(0);
    }

    // The reader of the first connection (index 0) read the message before the connection was closed
    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public async Task DeliverAsync_ShouldDeliverMessageUnlessConnectionWasClosedAfterRead(bool isDisconnected, int expectedReceivedCount)
    {
        MockedMqttClient client = CreateClient();
        int receivedCount = 0;
        client.ApplicationMessageReceivedAsync += _ =>
        {
            Interlocked.Increment(ref receivedCount);
            return Task.CompletedTask;
        };
        using ClientSession session = new(client, _ => { });
        session.Connect(client, false);

        if (isDisconnected)
            session.Disconnect();

        ClientSession.PendingMessage message = new(CreateMessage("topic"), MqttQualityOfServiceLevel.AtLeastOnce);

        await session.DeliverAsync(client, message, 0);

        receivedCount.ShouldBe(expectedReceivedCount);
    }

    [Fact]
    public async Task DeliverAsync_ShouldNotSetDupFlag_WhenPreviousDeliveryNeverReachedClient()
    {
        MockedMqttClient client = CreateClient();
        List<bool> dupFlags = [];

        client.ApplicationMessageReceivedAsync += args =>
        {
            dupFlags.Add(args.ApplicationMessage.Dup);
            return Task.CompletedTask;
        };

        using ClientSession session = new(client, _ => { });
        session.Connect(client, true);
        session.Disconnect();

        ClientSession.PendingMessage message = new(CreateMessage("topic"), MqttQualityOfServiceLevel.AtLeastOnce);

        // The reader of the first connection (index 0) read the message before the connection was closed
        await session.DeliverAsync(client, message, 0);
        dupFlags.ShouldBeEmpty();

        await session.DeliverAsync(client, message, 1);
        await session.DeliverAsync(client, message, 1);

        dupFlags.ShouldBe([false, true]);
    }

    private static MockedMqttClient CreateClient()
    {
        IMockedMqttOptions mockOptions = Substitute.For<IMockedMqttOptions>();
        mockOptions.ConnectionDelay.Returns(TimeSpan.Zero);

        return new MockedMqttClient(Substitute.For<IInMemoryMqttBroker>(), mockOptions);
    }

    private static MqttApplicationMessage CreateMessage(string topic) =>
        new MqttApplicationMessageBuilder()
            .WithTopic(topic)
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
            .Build();
}
