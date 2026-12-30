// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Protocol;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Broker.Mqtt.Mocks;
using Silverback.Messaging.Configuration.Mqtt;
using Xunit;

namespace Silverback.Tests.Integration.Mqtt.Testing.Messaging.Broker.Mqtt.Mocks;

public class InMemoryMqttBrokerTests
{
    [Fact]
    public void GetMessages_ShouldReturnEmpty_WhenTopicHasNoMessages()
    {
        using InMemoryMqttBroker broker = new();

        broker.GetMessages("topic").ShouldBeEmpty();
    }

    [Fact]
    public async Task GetMessages_ShouldReturnSnapshot()
    {
        using InMemoryMqttBroker broker = new();
        MockedMqttClient client = await CreateConnectedClientAsync(broker);
        await client.PublishAsync(CreateMessage("topic"));

        IReadOnlyList<MqttApplicationMessage> messages = broker.GetMessages("topic");
        await client.PublishAsync(CreateMessage("topic"));

        messages.Count.ShouldBe(1);
        broker.GetMessages("topic").Count.ShouldBe(2);
    }

    [Fact]
    public async Task GetMessages_ShouldNotThrow_WhenMessagesArePublishedConcurrently()
    {
        using InMemoryMqttBroker broker = new();
        MockedMqttClient client = await CreateConnectedClientAsync(broker);
        using CancellationTokenSource cancellationTokenSource = new(TimeSpan.FromSeconds(5));
        CancellationToken cancellationToken = cancellationTokenSource.Token;

        Task producer = Task.Run(
            async () =>
            {
                for (int i = 0; i < 10_000 && !cancellationToken.IsCancellationRequested; i++)
                {
                    // Publish to a new topic every few messages to also grow the dictionary
                    await client.PublishAsync(CreateMessage($"topic{i / 10}"));
                }
            });

        while (!producer.IsCompleted)
        {
            Should.NotThrow(
                () =>
                {
                    foreach (MqttApplicationMessage message in broker.GetMessages("topic1"))
                    {
                        message.ShouldNotBeNull();
                    }
                });
        }

        await producer;
        broker.GetMessages("topic1").Count.ShouldBe(10);
    }

    [Fact]
    public async Task PublishAsync_ShouldDistributeSharedSubscriptionMessagesRoundRobin()
    {
        using InMemoryMqttBroker broker = new();
        MockedMqttClient publisher = await CreateConnectedClientAsync(broker);
        ConcurrentQueue<string> received1 = new();
        ConcurrentQueue<string> received2 = new();
        await CreateSubscribedClientAsync(broker, "consumer1", received1, "$share/group/topic");
        await CreateSubscribedClientAsync(broker, "consumer2", received2, "$share/group/topic");

        for (int i = 1; i <= 4; i++)
        {
            await publisher.PublishAsync(CreateMessage("topic", $"{i}"));
        }

        await WaitUntilAllMessagesAreConsumedAsync(broker);

        received1.Count.ShouldBe(2);
        received2.Count.ShouldBe(2);
        received1.Union(received2).ShouldBe(["1", "2", "3", "4"], true);
    }

    [Fact]
    public async Task PublishAsync_ShouldDeliverSharedSubscriptionMessagesToConnectedSessions()
    {
        using InMemoryMqttBroker broker = new();
        MockedMqttClient publisher = await CreateConnectedClientAsync(broker);
        ConcurrentQueue<string> received1 = new();
        ConcurrentQueue<string> received2 = new();
        MockedMqttClient consumer1 = await CreateSubscribedClientAsync(broker, "consumer1", received1, ["$share/group/topic"], false);
        await CreateSubscribedClientAsync(broker, "consumer2", received2, "$share/group/topic");
        await consumer1.DisconnectAsync();

        for (int i = 1; i <= 4; i++)
        {
            await publisher.PublishAsync(CreateMessage("topic", $"{i}"));
        }

        await WaitUntilAllMessagesAreConsumedAsync(broker);

        received1.ShouldBeEmpty();
        received2.ShouldBe(["1", "2", "3", "4"]);
        broker.GetClientSession("consumer1").GetPendingMessagesCount().ShouldBe(0);
    }

    [Fact]
    public async Task PublishAsync_ShouldQueueSharedSubscriptionMessagesInPersistentSessions_WhenNoSessionIsConnected()
    {
        using InMemoryMqttBroker broker = new();
        MockedMqttClient publisher = await CreateConnectedClientAsync(broker);
        ConcurrentQueue<string> received1 = new();
        ConcurrentQueue<string> received2 = new();
        MockedMqttClient consumer1 = await CreateSubscribedClientAsync(broker, "consumer1", received1, ["$share/group/topic"], false);
        MockedMqttClient consumer2 = await CreateSubscribedClientAsync(broker, "consumer2", received2, ["$share/group/topic"], false);
        MqttClientOptions options1 = consumer1.Options!;
        MqttClientOptions options2 = consumer2.Options!;
        await consumer1.DisconnectAsync();
        await consumer2.DisconnectAsync();

        await publisher.PublishAsync(CreateMessage("topic", "1"));
        await publisher.PublishAsync(CreateMessage("topic", "2"));

        await consumer1.ConnectAsync(options1);
        await consumer2.ConnectAsync(options2);
        await WaitUntilAllMessagesAreConsumedAsync(broker);

        received1.ShouldBe(["1"]);
        received2.ShouldBe(["2"]);
    }

    [Fact]
    public async Task PublishAsync_ShouldDeliverToEachSharedSubscription_WhenGroupSharesDifferentFilters()
    {
        using InMemoryMqttBroker broker = new();
        MockedMqttClient publisher = await CreateConnectedClientAsync(broker);
        ConcurrentQueue<string> received1 = new();
        ConcurrentQueue<string> received2 = new();
        await CreateSubscribedClientAsync(broker, "consumer1", received1, "$share/group/topic/#");
        await CreateSubscribedClientAsync(broker, "consumer2", received2, "$share/group/topic/+");

        await publisher.PublishAsync(CreateMessage("topic/a", "1"));

        await WaitUntilAllMessagesAreConsumedAsync(broker);

        received1.ShouldBe(["1"]);
        received2.ShouldBe(["1"]);
    }

    [Fact]
    public async Task PublishAsync_ShouldNotDeliverDollarTopic_WhenFilterStartsWithWildcard()
    {
        using InMemoryMqttBroker broker = new();
        MockedMqttClient publisher = await CreateConnectedClientAsync(broker);
        ConcurrentQueue<string> received1 = new();
        ConcurrentQueue<string> received2 = new();
        await CreateSubscribedClientAsync(broker, "consumer1", received1, "#");
        await CreateSubscribedClientAsync(broker, "consumer2", received2, "$SYS/#");

        await publisher.PublishAsync(CreateMessage("$SYS/uptime", "1"));
        await publisher.PublishAsync(CreateMessage("topic", "2"));

        await WaitUntilAllMessagesAreConsumedAsync(broker);

        received1.ShouldBe(["2"]);
        received2.ShouldBe(["1"]);
    }

    [Fact]
    public async Task Subscribe_ShouldKeepSharedAndPlainSubscriptions_WhenSubscribingSharedFilterAgain()
    {
        using InMemoryMqttBroker broker = new();
        MockedMqttClient publisher = await CreateConnectedClientAsync(broker);
        ConcurrentQueue<string> received1 = new();
        ConcurrentQueue<string> received2 = new();
        MockedMqttClient consumer1 = await CreateSubscribedClientAsync(broker, "consumer1", received1, "$share/group/topic", "topic");
        await CreateSubscribedClientAsync(broker, "consumer2", received2, "$share/group/topic");
        await consumer1.SubscribeAsync(
            new MqttClientSubscribeOptionsBuilder()
                .WithTopicFilter("$share/group/topic")
                .Build());

        await publisher.PublishAsync(CreateMessage("topic", "1"));
        await publisher.PublishAsync(CreateMessage("topic", "2"));

        await WaitUntilAllMessagesAreConsumedAsync(broker);

        // The plain subscription delivers all messages to consumer1, while the shared one delivers an additional copy alternating
        // between the two consumers
        received1.ShouldBe(["1", "1", "2"]);
        received2.ShouldBe(["2"]);
    }

    [Fact]
    public async Task Unsubscribe_ShouldRemoveSharedSubscriptionOnly()
    {
        using InMemoryMqttBroker broker = new();
        MockedMqttClient publisher = await CreateConnectedClientAsync(broker);
        ConcurrentQueue<string> received1 = new();
        ConcurrentQueue<string> received2 = new();
        MockedMqttClient consumer1 = await CreateSubscribedClientAsync(broker, "consumer1", received1, "$share/group/topic", "topic");
        await CreateSubscribedClientAsync(broker, "consumer2", received2, "$share/group/topic");

        await consumer1.UnsubscribeAsync(
            new MqttClientUnsubscribeOptionsBuilder()
                .WithTopicFilter("$share/group/topic")
                .Build());
        await publisher.PublishAsync(CreateMessage("topic", "1"));
        await publisher.PublishAsync(CreateMessage("topic", "2"));

        await WaitUntilAllMessagesAreConsumedAsync(broker);

        // consumer1 still receives through the plain subscription, while consumer2 is the only member of the share group
        received1.ShouldBe(["1", "2"]);
        received2.ShouldBe(["1", "2"]);
    }

    [Fact]
    public async Task PublishAsync_ShouldDistributeSharedSubscriptionMessagesPerBroker()
    {
        using InMemoryMqttBroker broker = new();
        MockedMqttClient publisher1 = await CreateClientAsync(broker, "publisher1", true, "server1");
        MockedMqttClient publisher2 = await CreateClientAsync(broker, "publisher2", true, "server2");
        ConcurrentQueue<string> received1 = new();
        ConcurrentQueue<string> received2 = new();
        ConcurrentQueue<string> received3 = new();
        ConcurrentQueue<string> received4 = new();
        await CreateSubscribedClientAsync(broker, "consumer1", received1, ["$share/group/topic"], true, "server1");
        await CreateSubscribedClientAsync(broker, "consumer2", received2, ["$share/group/topic"], true, "server1");
        await CreateSubscribedClientAsync(broker, "consumer3", received3, ["$share/group/topic"], true, "server2");
        await CreateSubscribedClientAsync(broker, "consumer4", received4, ["$share/group/topic"], true, "server2");

        for (int i = 1; i <= 2; i++)
        {
            await publisher1.PublishAsync(CreateMessage("topic", $"server1-{i}"));
            await publisher2.PublishAsync(CreateMessage("topic", $"server2-{i}"));
        }

        await WaitUntilAllMessagesAreConsumedAsync(broker);

        received1.Count.ShouldBe(1);
        received2.Count.ShouldBe(1);
        received3.Count.ShouldBe(1);
        received4.Count.ShouldBe(1);
    }

    [Fact]
    public async Task WaitUntilAllMessagesAreConsumedAsync_ShouldWaitForTopicsMatchingFilter()
    {
        using InMemoryMqttBroker broker = new();
        MockedMqttClient publisher = await CreateConnectedClientAsync(broker);
        TaskCompletionSource<bool> releaseHandler = new(TaskCreationOptions.RunContinuationsAsynchronously);
        MockedMqttClient consumer = await CreateClientAsync(broker, "consumer");
        consumer.ApplicationMessageReceivedAsync += _ => releaseHandler.Task;
        await consumer.SubscribeAsync(
            new MqttClientSubscribeOptionsBuilder()
                .WithTopicFilter("topic/+")
                .Build());

        await publisher.PublishAsync(CreateMessage("topic/a", "1"));

        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
        Task filterWait = broker.WaitUntilAllMessagesAreConsumedAsync(["topic/+"], timeout.Token);
        Task sharedFilterWait = broker.WaitUntilAllMessagesAreConsumedAsync(["$share/group/topic/#"], timeout.Token);
        await broker.WaitUntilAllMessagesAreConsumedAsync(["other/+"], timeout.Token);

        filterWait.IsCompleted.ShouldBeFalse();
        sharedFilterWait.IsCompleted.ShouldBeFalse();

        releaseHandler.SetResult(true);
        await filterWait;
        await sharedFilterWait;
    }

    // Publishing concurrently to many new topics makes it likely that a message is handled right after being written to the channel
    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The tasks are awaited before disposing")]
    public async Task WaitUntilAllMessagesAreConsumedAsync_ShouldComplete_WhenMessagesOfManyTopicsArePublishedConcurrently()
    {
        using InMemoryMqttBroker broker = new();
        MockedMqttClient publisher = await CreateConnectedClientAsync(broker);
        ConcurrentQueue<string> received = new();
        await CreateSubscribedClientAsync(broker, "consumer", received, "topic/#");

        await Task.WhenAll(
            Enumerable.Range(0, 2 * Environment.ProcessorCount).Select(task => Task.Run(async () =>
            {
                for (int i = 0; i < 100; i++)
                {
                    await publisher.PublishAsync(CreateMessage($"topic/{task}/{i}"));
                }
            })));

        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
        await broker.WaitUntilAllMessagesAreConsumedAsync(["topic/#"], timeout.Token);

        received.Count.ShouldBe(2 * Environment.ProcessorCount * 100);
        broker.GetClientSession("consumer").GetPendingMessagesCount().ShouldBe(0);
    }

    [Fact]
    public async Task PublishAsync_ShouldDeliverSingleCopy_WhenOverlappingSubscriptionsMatch()
    {
        using InMemoryMqttBroker broker = new();
        MockedMqttClient publisher = await CreateConnectedClientAsync(broker);
        ConcurrentQueue<string> received = new();
        await CreateSubscribedClientAsync(broker, "consumer", received, "topic/#", "topic/a", "topic/+");

        await publisher.PublishAsync(CreateMessage("topic/a", "1"));

        await WaitUntilAllMessagesAreConsumedAsync(broker);

        received.ShouldBe(["1"]);
        broker.GetClientSession("consumer").GetPendingMessagesCount().ShouldBe(0);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The task is awaited before disposing")]
    public async Task PublishAsync_ShouldNotThrow_WhenClientsConnectAndDisconnectConcurrently()
    {
        using InMemoryMqttBroker broker = new();
        MockedMqttClient publisher = await CreateConnectedClientAsync(broker);
        using CancellationTokenSource cancellationTokenSource = new(TimeSpan.FromSeconds(5));
        CancellationToken cancellationToken = cancellationTokenSource.Token;

        Task connecting = Task.Run(
            async () =>
            {
                for (int i = 0; i < 1_000 && !cancellationToken.IsCancellationRequested; i++)
                {
                    MockedMqttClient client = await CreateClientAsync(broker, $"consumer{i}");
                    await client.DisconnectAsync();
                }
            });

        while (!connecting.IsCompleted)
        {
            await Should.NotThrowAsync(() => publisher.PublishAsync(CreateMessage("topic")));
        }

        await connecting;
    }

    // The delivery is QoS 0 also when only the subscription is
    [Theory]
    [InlineData(MqttQualityOfServiceLevel.AtMostOnce, MqttQualityOfServiceLevel.AtLeastOnce)]
    [InlineData(MqttQualityOfServiceLevel.AtLeastOnce, MqttQualityOfServiceLevel.AtMostOnce)]
    public async Task PublishAsync_ShouldNotAssignPacketIdentifier_WhenDeliveryIsAtMostOnce(
        MqttQualityOfServiceLevel publishQualityOfServiceLevel,
        MqttQualityOfServiceLevel subscriptionQualityOfServiceLevel)
    {
        using InMemoryMqttBroker broker = new();
        MockedMqttClient publisher = await CreateConnectedClientAsync(broker);
        ConcurrentQueue<MqttApplicationMessageReceivedEventArgs> received = new();
        await CreateManuallyAcknowledgingClientAsync(broker, "consumer", true, received, subscriptionQualityOfServiceLevel);

        await publisher.PublishAsync(CreateMessage("topic", "1", publishQualityOfServiceLevel));
        await AsyncTestingUtil.WaitAsync(() => !received.IsEmpty);

        received.Single().PacketIdentifier.ShouldBe((ushort)0);
        received.Single().ApplicationMessage.QualityOfServiceLevel.ShouldBe(MqttQualityOfServiceLevel.AtMostOnce);
    }

    [Fact]
    public async Task PublishAsync_ShouldReuseAcknowledgedPacketIdentifiersOnly_WhenAllIdentifiersWereAssigned()
    {
        using InMemoryMqttBroker broker = new();
        MockedMqttClient publisher = await CreateConnectedClientAsync(broker);
        MockedMqttClient consumer = await CreateClientAsync(broker, "consumer", false);
        MqttClientOptions options = consumer.Options!;
        ConcurrentQueue<MqttApplicationMessageReceivedEventArgs> received = new();

        // All the messages are acknowledged, except the first one
        consumer.ApplicationMessageReceivedAsync += args =>
        {
            args.AutoAcknowledge = args.ApplicationMessage.ConvertPayloadToString() != "first";
            received.Enqueue(args);
            return Task.CompletedTask;
        };

        await SubscribeAsync(consumer, "topic", MqttQualityOfServiceLevel.AtLeastOnce);
        await publisher.PublishAsync(CreateMessage("topic", "first", MqttQualityOfServiceLevel.AtLeastOnce));
        await AsyncTestingUtil.WaitAsync(() => !received.IsEmpty);

        ushort firstPacketIdentifier = received.Single().PacketIdentifier;

        // The acknowledgment is sent too late: the message is redelivered and still uses its packet identifier
        await consumer.DisconnectAsync();
        await received.Single().AcknowledgeAsync(CancellationToken.None);

        await consumer.ConnectAsync(options);

        for (int i = 0; i < ushort.MaxValue; i++)
        {
            await publisher.PublishAsync(CreateMessage("topic", $"{i}", MqttQualityOfServiceLevel.AtLeastOnce));
        }

        await AsyncTestingUtil.WaitAsync(() => received.Count >= ushort.MaxValue + 2);

        ushort[] packetIdentifiers = [.. received.Select(eventArgs => eventArgs.PacketIdentifier)];
        packetIdentifiers[1].ShouldBe(firstPacketIdentifier);
        packetIdentifiers[2..].ShouldNotContain(firstPacketIdentifier);

        // The last message reuses the identifier of the first acknowledged one
        packetIdentifiers[2..^1].ShouldBeUnique();
        packetIdentifiers[^1].ShouldBe(packetIdentifiers[2]);
    }

    [Theory]
    [InlineData(MqttQualityOfServiceLevel.AtMostOnce, false, 0)]
    [InlineData(MqttQualityOfServiceLevel.AtMostOnce, true, 0)]
    [InlineData(MqttQualityOfServiceLevel.AtLeastOnce, false, 1)]
    [InlineData(MqttQualityOfServiceLevel.AtLeastOnce, true, 1)]
    [InlineData(MqttQualityOfServiceLevel.ExactlyOnce, false, 1)]
    [InlineData(MqttQualityOfServiceLevel.ExactlyOnce, true, 1)]
    public async Task PublishAsync_ShouldDeliverNextMessageAndRedeliverFailedOneUnlessAtMostOnce_WhenProcessingFailed(
        MqttQualityOfServiceLevel qualityOfServiceLevel,
        bool isExceptionThrown,
        int expectedPendingMessagesCount)
    {
        using InMemoryMqttBroker broker = new();
        MockedMqttClient publisher = await CreateConnectedClientAsync(broker);
        MockedMqttClient consumer = await CreateClientAsync(broker, "consumer", false);
        MqttClientOptions options = consumer.Options!;
        ConcurrentQueue<MqttApplicationMessageReceivedEventArgs> received = new();

        consumer.ApplicationMessageReceivedAsync += args =>
        {
            received.Enqueue(args);

            if (received.Count > 1)
                return Task.CompletedTask;

            args.ProcessingFailed = !isExceptionThrown;

            return isExceptionThrown ? Task.FromException(new InvalidOperationException("test")) : Task.CompletedTask;
        };

        // A second handler that succeeds must not hide the failure of the first one
        consumer.ApplicationMessageReceivedAsync += _ => Task.CompletedTask;

        await SubscribeAsync(consumer, "topic", qualityOfServiceLevel);

        await publisher.PublishAsync(CreateMessage("topic", "1", qualityOfServiceLevel));
        await publisher.PublishAsync(CreateMessage("topic", "2", qualityOfServiceLevel));

        // The second message is acknowledged after its handler returned
        await AsyncTestingUtil.WaitAsync(
            () => received.Count == 2 && broker.GetClientSession("consumer").GetPendingMessagesCount() == expectedPendingMessagesCount);

        GetPayloads(received).ShouldBe(["1", "2"]);
        broker.GetClientSession("consumer").GetPendingMessagesCount().ShouldBe(expectedPendingMessagesCount);

        await consumer.DisconnectAsync();
        await consumer.ConnectAsync(options);

        // Delivered after the messages to be redelivered, if any
        await publisher.PublishAsync(CreateMessage("topic", "3", qualityOfServiceLevel));
        await AsyncTestingUtil.WaitAsync(() => received.Any(args => args.ApplicationMessage.ConvertPayloadToString() == "3"));

        received.Skip(2).Select(args => (args.ApplicationMessage.ConvertPayloadToString(), args.ApplicationMessage.Dup))
            .ShouldBe([.. Enumerable.Repeat(("1", true), expectedPendingMessagesCount), ("3", false)]);
    }

    // A real broker would hold back the messages in excess
    [Fact]
    public async Task PublishAsync_ShouldDeliverAllMessages_WhenPacketIdentifiersAreExhausted()
    {
        using InMemoryMqttBroker broker = new();
        MockedMqttClient publisher = await CreateConnectedClientAsync(broker);
        ConcurrentQueue<MqttApplicationMessageReceivedEventArgs> received = new();
        await CreateManuallyAcknowledgingClientAsync(broker, "consumer", true, received);

        for (int i = 0; i <= ushort.MaxValue; i++)
        {
            await publisher.PublishAsync(CreateMessage("topic", $"{i}", MqttQualityOfServiceLevel.AtLeastOnce));
        }

        await AsyncTestingUtil.WaitAsync(() => received.Count > ushort.MaxValue);

        received.ShouldAllBe(eventArgs => eventArgs.PacketIdentifier > 0);
        received.Select(eventArgs => eventArgs.PacketIdentifier).Distinct().Count().ShouldBe(ushort.MaxValue);
    }

    [Fact]
    public async Task PublishAsync_ShouldDeliverPublishedMessage_WhenPublisherOrHandlerModifiesIt()
    {
        using InMemoryMqttBroker broker = new();
        MockedMqttClient publisher = await CreateConnectedClientAsync(broker);
        MockedMqttClient consumer = await CreateClientAsync(broker, "consumer", false);
        MqttClientOptions options = consumer.Options!;
        ConcurrentQueue<string> received = new();

        consumer.ApplicationMessageReceivedAsync += args =>
        {
            received.Enqueue(args.ApplicationMessage.Topic);
            args.AutoAcknowledge = false;
            args.ApplicationMessage.Topic = "modified";
            return Task.CompletedTask;
        };

        await SubscribeAsync(consumer, "topic", MqttQualityOfServiceLevel.AtLeastOnce);
        await consumer.DisconnectAsync();

        MqttApplicationMessage message = CreateMessage("topic", "1", MqttQualityOfServiceLevel.AtLeastOnce);
        await publisher.PublishAsync(message);

        message.Topic = null;

        await consumer.ConnectAsync(options);
        await AsyncTestingUtil.WaitAsync(() => !received.IsEmpty);

        await consumer.DisconnectAsync();
        await consumer.ConnectAsync(options);
        await AsyncTestingUtil.WaitAsync(() => received.Count >= 2);

        received.ShouldBe(["topic", "topic"]);
    }

    // Like the broker, which doesn't propagate the flag of the publisher
    [Fact]
    public async Task PublishAsync_ShouldNotSetDupFlagOfFirstDelivery_WhenPublishedMessageHasDupFlag()
    {
        using InMemoryMqttBroker broker = new();
        MockedMqttClient publisher = await CreateConnectedClientAsync(broker);
        ConcurrentQueue<MqttApplicationMessageReceivedEventArgs> received = new();
        await CreateManuallyAcknowledgingClientAsync(broker, "consumer", true, received);
        MqttApplicationMessage message = CreateMessage("topic", "1", MqttQualityOfServiceLevel.AtLeastOnce);
        message.Dup = true;

        await publisher.PublishAsync(message);
        await AsyncTestingUtil.WaitAsync(() => !received.IsEmpty);

        received.Single().ApplicationMessage.Dup.ShouldBeFalse();
    }

    [Theory]
    [InlineData(MqttQualityOfServiceLevel.AtLeastOnce)]
    [InlineData(MqttQualityOfServiceLevel.ExactlyOnce)]
    public async Task Connect_ShouldRedeliverWithDupFlagAndOriginalPacketIdentifier_WhenPersistentSessionIsResumed(
        MqttQualityOfServiceLevel qualityOfServiceLevel)
    {
        using InMemoryMqttBroker broker = new();
        MockedMqttClient publisher = await CreateConnectedClientAsync(broker);
        ConcurrentQueue<MqttApplicationMessageReceivedEventArgs> received = new();
        MockedMqttClient consumer = await CreateManuallyAcknowledgingClientAsync(
            broker,
            "consumer",
            false,
            received,
            qualityOfServiceLevel);
        MqttClientOptions options = consumer.Options!;

        await publisher.PublishAsync(CreateMessage("topic", "1", qualityOfServiceLevel));
        await publisher.PublishAsync(CreateMessage("topic", "2", qualityOfServiceLevel));
        await AsyncTestingUtil.WaitAsync(() => received.Count >= 2);

        ushort[] originalPacketIdentifiers = [.. received.Select(eventArgs => eventArgs.PacketIdentifier)];

        await consumer.DisconnectAsync();
        await publisher.PublishAsync(CreateMessage("topic", "3", qualityOfServiceLevel));
        await consumer.ConnectAsync(options);
        await AsyncTestingUtil.WaitAsync(() => received.Count >= 5);

        GetPayloads(received).ShouldBe(["1", "2", "1", "2", "3"]);
        received.Select(eventArgs => eventArgs.ApplicationMessage.Dup).ShouldBe([false, false, true, true, false]);

        ushort[] packetIdentifiers = [.. received.Select(eventArgs => eventArgs.PacketIdentifier)];
        packetIdentifiers[2..4].ShouldBe(originalPacketIdentifiers);
        packetIdentifiers[2..].ShouldBeUnique();
        packetIdentifiers.ShouldAllBe(packetIdentifier => packetIdentifier > 0);

        // The published messages are left untouched
        broker.GetMessages("topic").ShouldAllBe(message => !message.Dup);
    }

    [Fact]
    public async Task Connect_ShouldRedeliverUnacknowledgedMessagesBeforeNewerOnes_WhenPersistentSessionIsResumed()
    {
        using InMemoryMqttBroker broker = new();
        MockedMqttClient publisher = await CreateConnectedClientAsync(broker);
        ConcurrentQueue<MqttApplicationMessageReceivedEventArgs> received = new();
        MockedMqttClient consumer = await CreateManuallyAcknowledgingClientAsync(broker, "consumer", false, received);
        MqttClientOptions options = consumer.Options!;

        for (int i = 1; i <= 3; i++)
        {
            await publisher.PublishAsync(CreateMessage("topic", $"{i}", MqttQualityOfServiceLevel.AtLeastOnce));
        }

        await AsyncTestingUtil.WaitAsync(() => received.Count >= 3);
        await received.First().AcknowledgeAsync(CancellationToken.None);
        await consumer.DisconnectAsync();
        await publisher.PublishAsync(CreateMessage("topic", "4", MqttQualityOfServiceLevel.AtLeastOnce));

        broker.GetClientSession("consumer").GetPendingMessagesCount().ShouldBe(3);

        await consumer.ConnectAsync(options);
        await AsyncTestingUtil.WaitAsync(() => received.Count >= 6);

        GetPayloads(received).ShouldBe(["1", "2", "3", "2", "3", "4"]);

        foreach (MqttApplicationMessageReceivedEventArgs eventArgs in received.Skip(3))
        {
            await eventArgs.AcknowledgeAsync(CancellationToken.None);
        }

        broker.GetClientSession("consumer").GetPendingMessagesCount().ShouldBe(0);
        broker.GetClientSession("consumer").GetPendingMessagesCount("topic").ShouldBe(0);
    }

    [Fact]
    public async Task Connect_ShouldRedeliverMessage_WhenAcknowledgedAfterDisconnect()
    {
        using InMemoryMqttBroker broker = new();
        MockedMqttClient publisher = await CreateConnectedClientAsync(broker);
        ConcurrentQueue<MqttApplicationMessageReceivedEventArgs> received = new();
        MockedMqttClient consumer = await CreateManuallyAcknowledgingClientAsync(broker, "consumer", false, received);
        MqttClientOptions options = consumer.Options!;

        await publisher.PublishAsync(CreateMessage("topic", "1", MqttQualityOfServiceLevel.AtLeastOnce));
        await AsyncTestingUtil.WaitAsync(() => !received.IsEmpty);
        await consumer.DisconnectAsync();

        // The broker can't receive the acknowledgment once the connection is closed
        await received.Single().AcknowledgeAsync(CancellationToken.None);

        broker.GetClientSession("consumer").GetPendingMessagesCount().ShouldBe(1);

        await consumer.ConnectAsync(options);
        await AsyncTestingUtil.WaitAsync(() => received.Count >= 2);
        await received.Last().AcknowledgeAsync(CancellationToken.None);

        GetPayloads(received).ShouldBe(["1", "1"]);
        broker.GetClientSession("consumer").GetPendingMessagesCount().ShouldBe(0);
    }

    [Fact]
    public async Task Connect_ShouldIgnoreAcknowledgmentOfPreviousConnection_WhenMessageWasRedelivered()
    {
        using InMemoryMqttBroker broker = new();
        MockedMqttClient publisher = await CreateConnectedClientAsync(broker);
        ConcurrentQueue<MqttApplicationMessageReceivedEventArgs> received = new();
        MockedMqttClient consumer = await CreateManuallyAcknowledgingClientAsync(broker, "consumer", false, received);
        MqttClientOptions options = consumer.Options!;

        await publisher.PublishAsync(CreateMessage("topic", "1", MqttQualityOfServiceLevel.AtLeastOnce));
        await AsyncTestingUtil.WaitAsync(() => !received.IsEmpty);
        await consumer.DisconnectAsync();
        await consumer.ConnectAsync(options);
        await AsyncTestingUtil.WaitAsync(() => received.Count >= 2);

        // The acknowledgment of the first delivery must not acknowledge the redelivery
        await received.First().AcknowledgeAsync(CancellationToken.None);

        broker.GetClientSession("consumer").GetPendingMessagesCount().ShouldBe(1);

        await consumer.DisconnectAsync();
        await consumer.ConnectAsync(options);
        await AsyncTestingUtil.WaitAsync(() => received.Count >= 3);
        await received.Last().AcknowledgeAsync(CancellationToken.None);

        GetPayloads(received).ShouldBe(["1", "1", "1"]);
        broker.GetClientSession("consumer").GetPendingMessagesCount().ShouldBe(0);
    }

    [Fact]
    public async Task Connect_ShouldRedeliverSharedSubscriptionCopyOnly_WhenOnlySharedSubscriptionHasHigherQualityOfService()
    {
        using InMemoryMqttBroker broker = new();
        MockedMqttClient publisher = await CreateConnectedClientAsync(broker);
        ConcurrentQueue<MqttApplicationMessageReceivedEventArgs> received = new();
        MockedMqttClient consumer = await CreateManuallyAcknowledgingClientAsync(
            broker,
            "consumer",
            false,
            received,
            MqttQualityOfServiceLevel.AtMostOnce);
        await SubscribeAsync(consumer, "$share/group/topic", MqttQualityOfServiceLevel.AtLeastOnce);
        MqttClientOptions options = consumer.Options!;

        await publisher.PublishAsync(CreateMessage("topic", "1", MqttQualityOfServiceLevel.AtLeastOnce));
        await AsyncTestingUtil.WaitAsync(() => received.Count >= 2);
        await consumer.DisconnectAsync();

        await consumer.ConnectAsync(options);
        await publisher.PublishAsync(CreateMessage("topic", "2", MqttQualityOfServiceLevel.AtLeastOnce));
        await AsyncTestingUtil.WaitAsync(() => received.Count >= 5);

        // The plain subscription copy (QoS 0) is lost, while the shared subscription copy (QoS 1) precedes the newer messages
        GetPayloads(received).ShouldBe(["1", "1", "1", "2", "2"]);
    }

    [Fact]
    public async Task Connect_ShouldPreserveRedeliveryOrder_WhenDisconnectedAgainDuringRedelivery()
    {
        using InMemoryMqttBroker broker = new();
        MockedMqttClient publisher = await CreateConnectedClientAsync(broker);
        ConcurrentQueue<MqttApplicationMessageReceivedEventArgs> received = new();
        TaskCompletionSource<bool> releaseRedelivery = new(TaskCreationOptions.RunContinuationsAsynchronously);
        MockedMqttClient consumer = await CreateClientAsync(broker, "consumer", false);
        MqttClientOptions options = consumer.Options!;
        consumer.ApplicationMessageReceivedAsync += async args =>
        {
            args.AutoAcknowledge = false;
            received.Enqueue(args);

            // Block the first redelivery, so that the second message is still to be redelivered when disconnecting
            if (received.Count == 3)
                await releaseRedelivery.Task;
        };
        await SubscribeAsync(consumer, "topic", MqttQualityOfServiceLevel.AtLeastOnce);

        await publisher.PublishAsync(CreateMessage("topic", "1", MqttQualityOfServiceLevel.AtLeastOnce));
        await publisher.PublishAsync(CreateMessage("topic", "2", MqttQualityOfServiceLevel.AtLeastOnce));
        await AsyncTestingUtil.WaitAsync(() => received.Count >= 2);
        await consumer.DisconnectAsync();

        await consumer.ConnectAsync(options);
        await AsyncTestingUtil.WaitAsync(() => received.Count >= 3);
        Task disconnectTask = consumer.DisconnectAsync();
        releaseRedelivery.SetResult(true);
        await disconnectTask;

        await consumer.ConnectAsync(options);
        await AsyncTestingUtil.WaitAsync(() => received.Count >= 5);

        GetPayloads(received).ShouldBe(["1", "2", "1", "1", "2"]);
        broker.GetClientSession("consumer").GetPendingMessagesCount().ShouldBe(2);
    }

    [Theory]
    [InlineData(MqttQualityOfServiceLevel.AtMostOnce, MqttQualityOfServiceLevel.AtLeastOnce)]
    [InlineData(MqttQualityOfServiceLevel.AtLeastOnce, MqttQualityOfServiceLevel.AtMostOnce)]
    public async Task Connect_ShouldNotRedeliverUnacknowledgedMessages_WhenQualityOfServiceIsAtMostOnce(
        MqttQualityOfServiceLevel subscriptionQualityOfServiceLevel,
        MqttQualityOfServiceLevel messageQualityOfServiceLevel)
    {
        using InMemoryMqttBroker broker = new();
        MockedMqttClient publisher = await CreateConnectedClientAsync(broker);
        ConcurrentQueue<MqttApplicationMessageReceivedEventArgs> received = new();
        MockedMqttClient consumer = await CreateManuallyAcknowledgingClientAsync(
            broker,
            "consumer",
            false,
            received,
            subscriptionQualityOfServiceLevel);
        MqttClientOptions options = consumer.Options!;

        await publisher.PublishAsync(CreateMessage("topic", "1", messageQualityOfServiceLevel));
        await AsyncTestingUtil.WaitAsync(() => !received.IsEmpty);
        await consumer.DisconnectAsync();

        await consumer.ConnectAsync(options);
        await publisher.PublishAsync(CreateMessage("topic", "2", messageQualityOfServiceLevel));
        await AsyncTestingUtil.WaitAsync(() => received.Count >= 2);

        // The redelivered message would precede the newer one, while the lost delivery is no longer counted as pending
        GetPayloads(received).ShouldBe(["1", "2"]);
        broker.GetClientSession("consumer").GetPendingMessagesCount().ShouldBe(1);
        broker.GetClientSession("consumer").GetPendingMessagesCount("topic").ShouldBe(1);

        // The acknowledgment of the lost delivery mustn't acknowledge the newer message
        await received.First().AcknowledgeAsync(CancellationToken.None);

        broker.GetClientSession("consumer").GetPendingMessagesCount().ShouldBe(1);

        await received.Last().AcknowledgeAsync(CancellationToken.None);

        broker.GetClientSession("consumer").GetPendingMessagesCount().ShouldBe(0);
        broker.GetClientSession("consumer").GetPendingMessagesCount("topic").ShouldBe(0);
    }

    [Fact]
    public async Task WaitUntilAllMessagesAreConsumedAsync_ShouldReturn_WhenAtMostOnceDeliveryWasLostOnDisconnect()
    {
        using InMemoryMqttBroker broker = new();
        MockedMqttClient publisher = await CreateConnectedClientAsync(broker);
        ConcurrentQueue<MqttApplicationMessageReceivedEventArgs> received = new();
        MockedMqttClient consumer = await CreateManuallyAcknowledgingClientAsync(
            broker,
            "consumer",
            false,
            received,
            MqttQualityOfServiceLevel.AtMostOnce);
        MqttClientOptions options = consumer.Options!;

        await publisher.PublishAsync(CreateMessage("topic", "1"));
        await AsyncTestingUtil.WaitAsync(() => !received.IsEmpty);
        await consumer.DisconnectAsync();
        await consumer.ConnectAsync(options);

        // The QoS 0 delivery is never redelivered: waiting for it would never end on the resumed session
        await WaitUntilAllMessagesAreConsumedAsync(broker);

        received.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Connect_ShouldNotRedeliverUnacknowledgedMessages_WhenMqtt5SessionExpiresOnDisconnect()
    {
        using InMemoryMqttBroker broker = new();
        MockedMqttClient publisher = await CreateConnectedClientAsync(broker);
        ConcurrentQueue<MqttApplicationMessageReceivedEventArgs> received = new();
        MqttClientOptions options = CreateMqtt5ClientOptions("consumer", false, 0);
        MockedMqttClient consumer = await CreateManuallyAcknowledgingMqtt5ClientAsync(broker, options, received);

        await publisher.PublishAsync(CreateMessage("topic", "1", MqttQualityOfServiceLevel.AtLeastOnce));
        await AsyncTestingUtil.WaitAsync(() => !received.IsEmpty);
        await consumer.DisconnectAsync();

        // Without the clean start flag, the session still ends on disconnect, since it doesn't outlive the connection
        await consumer.ConnectAsync(options);
        await SubscribeAsync(consumer, "topic", MqttQualityOfServiceLevel.AtLeastOnce);
        await publisher.PublishAsync(CreateMessage("topic", "2", MqttQualityOfServiceLevel.AtLeastOnce));
        await AsyncTestingUtil.WaitAsync(() => received.Count >= 2);

        GetPayloads(received).ShouldBe(["1", "2"]);
        broker.GetClientSession("consumer").GetPendingMessagesCount().ShouldBe(1);
    }

    [Fact]
    public async Task Connect_ShouldRedeliverUnacknowledgedMessages_WhenMqtt5SessionWithExpiryIsResumed()
    {
        using InMemoryMqttBroker broker = new();
        MockedMqttClient publisher = await CreateConnectedClientAsync(broker);
        ConcurrentQueue<MqttApplicationMessageReceivedEventArgs> received = new();
        MqttClientOptions options = CreateMqtt5ClientOptions("consumer", false, 60);
        MockedMqttClient consumer = await CreateManuallyAcknowledgingMqtt5ClientAsync(broker, options, received);

        await publisher.PublishAsync(CreateMessage("topic", "1", MqttQualityOfServiceLevel.AtLeastOnce));
        await AsyncTestingUtil.WaitAsync(() => !received.IsEmpty);
        await consumer.DisconnectAsync();

        await consumer.ConnectAsync(options);
        await AsyncTestingUtil.WaitAsync(() => received.Count >= 2);

        GetPayloads(received).ShouldBe(["1", "1"]);
    }

    [Fact]
    public async Task Connect_ShouldResumeMqtt5SessionWithExpiry_WhenReconnectingWithoutExpiry()
    {
        using InMemoryMqttBroker broker = new();
        MockedMqttClient publisher = await CreateConnectedClientAsync(broker);
        ConcurrentQueue<MqttApplicationMessageReceivedEventArgs> received = new();
        MockedMqttClient consumer = await CreateManuallyAcknowledgingMqtt5ClientAsync(
            broker,
            CreateMqtt5ClientOptions("consumer", false, 60),
            received);

        await publisher.PublishAsync(CreateMessage("topic", "1", MqttQualityOfServiceLevel.AtLeastOnce));
        await AsyncTestingUtil.WaitAsync(() => !received.IsEmpty);
        await consumer.DisconnectAsync();
        await publisher.PublishAsync(CreateMessage("topic", "2", MqttQualityOfServiceLevel.AtLeastOnce));

        // The session outlived the previous connection, so it's resumed with its subscription and the queued messages, regardless of
        // the expiry interval of the new connection
        await consumer.ConnectAsync(CreateMqtt5ClientOptions("consumer", false, 0));
        await AsyncTestingUtil.WaitAsync(() => received.Count >= 3);

        GetPayloads(received).ShouldBe(["1", "1", "2"]);

        // The session ends with the new connection, which has no expiry interval
        await consumer.DisconnectAsync();

        Should.Throw<InvalidOperationException>(() => broker.GetClientSession("consumer"));
    }

    [Fact]
    public async Task Connect_ShouldTakeOverPersistentSession_WhenAnotherClientConnectsWithSameClientId()
    {
        using InMemoryMqttBroker broker = new();
        MockedMqttClient publisher = await CreateConnectedClientAsync(broker);
        ConcurrentQueue<MqttApplicationMessageReceivedEventArgs> oldReceived = new();
        ConcurrentQueue<MqttApplicationMessageReceivedEventArgs> newReceived = new();
        MqttClientOptions options = CreateMqtt5ClientOptions("consumer", false, uint.MaxValue);
        MockedMqttClient oldClient = await CreateManuallyAcknowledgingMqtt5ClientAsync(broker, options, oldReceived);
        List<MqttClientDisconnectedEventArgs> disconnections = [];
        oldClient.DisconnectedAsync += args =>
        {
            disconnections.Add(args);
            return Task.CompletedTask;
        };

        await publisher.PublishAsync(CreateMessage("topic", "1", MqttQualityOfServiceLevel.AtLeastOnce));
        await AsyncTestingUtil.WaitAsync(() => !oldReceived.IsEmpty);

        MockedMqttClient newClient = await CreateManuallyAcknowledgingMqtt5ClientAsync(broker, options, newReceived, false);
        await AsyncTestingUtil.WaitAsync(() => !newReceived.IsEmpty);
        await publisher.PublishAsync(CreateMessage("topic", "2", MqttQualityOfServiceLevel.AtLeastOnce));
        await AsyncTestingUtil.WaitAsync(() => newReceived.Count >= 2);

        // The old client observes the disconnection, doesn't receive anything else and doesn't affect the new connection
        await AsyncTestingUtil.WaitAsync(() => disconnections.Count > 0);
        disconnections.Single().Reason.ShouldBe(MqttClientDisconnectReason.SessionTakenOver);
        disconnections.Single().ClientWasConnected.ShouldBeTrue();
        oldClient.IsConnected.ShouldBeFalse();
        newClient.IsConnected.ShouldBeTrue();
        GetPayloads(oldReceived).ShouldBe(["1"]);
        GetPayloads(newReceived).ShouldBe(["1", "2"]);

        await oldClient.DisconnectAsync();
        await Should.ThrowAsync<InvalidOperationException>(() => oldClient.PublishAsync(CreateMessage("topic", "x")));
        await publisher.PublishAsync(CreateMessage("topic", "3", MqttQualityOfServiceLevel.AtLeastOnce));
        await AsyncTestingUtil.WaitAsync(() => newReceived.Count >= 3);

        GetPayloads(newReceived).ShouldBe(["1", "2", "3"]);
        GetPayloads(oldReceived).ShouldBe(["1"]);
        newClient.IsConnected.ShouldBeTrue();

        foreach (MqttApplicationMessageReceivedEventArgs eventArgs in newReceived.Skip(1))
        {
            await eventArgs.AcknowledgeAsync(CancellationToken.None);
        }

        broker.GetClientSession("consumer").GetPendingMessagesCount().ShouldBe(1);
    }

    [Fact]
    public async Task Connect_ShouldDisconnectMqtt311ClientWithoutReasonOrConnectResult_WhenAnotherClientConnectsWithSameClientId()
    {
        using InMemoryMqttBroker broker = new();
        IMockedMqttOptions mockOptions = Substitute.For<IMockedMqttOptions>();
        mockOptions.ConnectionDelay.Returns(TimeSpan.Zero);
        MqttClientOptions options = new MqttClientOptionsBuilder()
            .WithClientId("consumer")
            .WithTcpServer("server")
            .WithProtocolVersion(MqttProtocolVersion.V311)
            .WithCleanSession(false)
            .Build();
        MockedMqttClient oldClient = new(broker, mockOptions);
        List<MqttClientDisconnectedEventArgs> disconnections = [];
        oldClient.DisconnectedAsync += args =>
        {
            disconnections.Add(args);
            return Task.CompletedTask;
        };
        await oldClient.ConnectAsync(options);

        await new MockedMqttClient(broker, mockOptions).ConnectAsync(options);

        // Like MQTTnet, since the broker just closes the connection
        await AsyncTestingUtil.WaitAsync(() => disconnections.Count > 0);
        disconnections.Single().Reason.ShouldBe(MqttClientDisconnectReason.NormalDisconnection);
        disconnections.Single().ClientWasConnected.ShouldBeTrue();
        disconnections.Single().ConnectResult.ShouldBeNull();
        disconnections.Single().Exception.ShouldBeNull();
        oldClient.IsConnected.ShouldBeFalse();
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callback runs while awaiting ConnectAsync, before the broker is disposed")]
    public async Task Connect_ShouldKeepTakenOverClientDisconnected_WhenSessionIsTakenOverWhileConnecting()
    {
        using InMemoryMqttBroker broker = new();
        IMockedMqttOptions mockOptions = Substitute.For<IMockedMqttOptions>();
        mockOptions.ConnectionDelay.Returns(TimeSpan.Zero);
        MqttClientOptions options = CreateMqtt5ClientOptions("consumer", false, uint.MaxValue);
        IInMemoryMqttBroker wrappingBroker = Substitute.For<IInMemoryMqttBroker>();
        MockedMqttClient oldClient = new(wrappingBroker, mockOptions);
        MockedMqttClient newClient = new(broker, mockOptions);

        // Another client takes over the session right after the first one registered it, before its ConnectAsync completes
        wrappingBroker.When(wrapped => wrapped.Connect(Arg.Any<MockedMqttClient>())).Do(
            callInfo =>
            {
                broker.Connect(callInfo.Arg<MockedMqttClient>());
                newClient.ConnectAsync(options).GetAwaiter().GetResult();
            });

        await oldClient.ConnectAsync(options);

        oldClient.IsConnected.ShouldBeFalse();
        newClient.IsConnected.ShouldBeTrue();
    }

    [Fact]
    public async Task Connect_ShouldStartCleanSession_WhenAnotherClientConnectsWithSameClientIdAndSessionIsNotPersistent()
    {
        using InMemoryMqttBroker broker = new();
        MockedMqttClient publisher = await CreateConnectedClientAsync(broker);
        ConcurrentQueue<MqttApplicationMessageReceivedEventArgs> oldReceived = new();
        ConcurrentQueue<MqttApplicationMessageReceivedEventArgs> newReceived = new();
        MqttClientOptions options = CreateMqtt5ClientOptions("consumer", false, 0);
        await CreateManuallyAcknowledgingMqtt5ClientAsync(broker, options, oldReceived);

        await publisher.PublishAsync(CreateMessage("topic", "1", MqttQualityOfServiceLevel.AtLeastOnce));
        await AsyncTestingUtil.WaitAsync(() => !oldReceived.IsEmpty);

        MockedMqttClient newClient = await CreateManuallyAcknowledgingMqtt5ClientAsync(broker, options, newReceived, false);
        await publisher.PublishAsync(CreateMessage("topic", "2", MqttQualityOfServiceLevel.AtLeastOnce));
        await Task.Delay(100);

        // The session ended with the connection that was taken over, so neither its subscription nor its unacknowledged message survive
        newReceived.ShouldBeEmpty();
        broker.GetClientSession("consumer").GetPendingMessagesCount().ShouldBe(0);

        await SubscribeAsync(newClient, "topic", MqttQualityOfServiceLevel.AtLeastOnce);
        await publisher.PublishAsync(CreateMessage("topic", "3", MqttQualityOfServiceLevel.AtLeastOnce));
        await AsyncTestingUtil.WaitAsync(() => !newReceived.IsEmpty);

        GetPayloads(newReceived).ShouldBe(["3"]);
    }

    [Fact]
    public async Task Connect_ShouldStartCleanSession_WhenAnotherClientConnectsWithSameClientIdAndCleanStart()
    {
        using InMemoryMqttBroker broker = new();
        MockedMqttClient publisher = await CreateConnectedClientAsync(broker);
        ConcurrentQueue<MqttApplicationMessageReceivedEventArgs> oldReceived = new();
        ConcurrentQueue<MqttApplicationMessageReceivedEventArgs> newReceived = new();
        MockedMqttClient oldClient = await CreateManuallyAcknowledgingMqtt5ClientAsync(
            broker,
            CreateMqtt5ClientOptions("consumer", false, uint.MaxValue),
            oldReceived);

        await publisher.PublishAsync(CreateMessage("topic", "1", MqttQualityOfServiceLevel.AtLeastOnce));
        await AsyncTestingUtil.WaitAsync(() => !oldReceived.IsEmpty);

        MockedMqttClient newClient = await CreateManuallyAcknowledgingMqtt5ClientAsync(
            broker,
            CreateMqtt5ClientOptions("consumer", true, uint.MaxValue),
            newReceived,
            false);
        await publisher.PublishAsync(CreateMessage("topic", "2", MqttQualityOfServiceLevel.AtLeastOnce));
        await Task.Delay(100);

        // The previous session, with its subscriptions and pending messages, is discarded
        oldClient.IsConnected.ShouldBeFalse();
        newClient.IsConnected.ShouldBeTrue();
        newReceived.ShouldBeEmpty();
        broker.GetClientSession("consumer").GetPendingMessagesCount().ShouldBe(0);

        await SubscribeAsync(newClient, "topic", MqttQualityOfServiceLevel.AtLeastOnce);
        await publisher.PublishAsync(CreateMessage("topic", "3", MqttQualityOfServiceLevel.AtLeastOnce));
        await AsyncTestingUtil.WaitAsync(() => !newReceived.IsEmpty);

        GetPayloads(newReceived).ShouldBe(["3"]);
        GetPayloads(oldReceived).ShouldBe(["1"]);
    }

    [Fact]
    public async Task Connect_ShouldResumeSession_WhenAnotherClientConnectsWithSameClientIdAfterDisconnect()
    {
        using InMemoryMqttBroker broker = new();
        MockedMqttClient publisher = await CreateConnectedClientAsync(broker);
        ConcurrentQueue<MqttApplicationMessageReceivedEventArgs> oldReceived = new();
        ConcurrentQueue<MqttApplicationMessageReceivedEventArgs> newReceived = new();
        MqttClientOptions options = CreateMqtt5ClientOptions("consumer", false, uint.MaxValue);
        MockedMqttClient oldClient = await CreateManuallyAcknowledgingMqtt5ClientAsync(broker, options, oldReceived);

        await publisher.PublishAsync(CreateMessage("topic", "1", MqttQualityOfServiceLevel.AtLeastOnce));
        await AsyncTestingUtil.WaitAsync(() => !oldReceived.IsEmpty);
        await oldClient.DisconnectAsync();
        await publisher.PublishAsync(CreateMessage("topic", "2", MqttQualityOfServiceLevel.AtLeastOnce));

        await CreateManuallyAcknowledgingMqtt5ClientAsync(broker, options, newReceived, false);
        await AsyncTestingUtil.WaitAsync(() => newReceived.Count >= 2);

        GetPayloads(newReceived).ShouldBe(["1", "2"]);
        GetPayloads(oldReceived).ShouldBe(["1"]);
    }

    [Fact]
    public async Task Connect_ShouldDiscardPersistentSession_WhenMqtt5CleanStartIsRequested()
    {
        using InMemoryMqttBroker broker = new();
        MockedMqttClient publisher = await CreateConnectedClientAsync(broker);
        ConcurrentQueue<MqttApplicationMessageReceivedEventArgs> received = new();
        MqttClientOptions options = CreateMqtt5ClientOptions("consumer", true, 60);
        MockedMqttClient consumer = await CreateManuallyAcknowledgingMqtt5ClientAsync(broker, options, received);

        await publisher.PublishAsync(CreateMessage("topic", "1", MqttQualityOfServiceLevel.AtLeastOnce));
        await AsyncTestingUtil.WaitAsync(() => !received.IsEmpty);
        await consumer.DisconnectAsync();

        // The session with an expiry interval outlives the connection, even if it was created with the clean start flag
        await publisher.PublishAsync(CreateMessage("topic", "2", MqttQualityOfServiceLevel.AtLeastOnce));
        broker.GetClientSession("consumer").GetPendingMessagesCount().ShouldBe(2);

        // The clean start discards it when reconnecting
        await consumer.ConnectAsync(options);
        await SubscribeAsync(consumer, "topic", MqttQualityOfServiceLevel.AtLeastOnce);
        await publisher.PublishAsync(CreateMessage("topic", "3", MqttQualityOfServiceLevel.AtLeastOnce));
        await AsyncTestingUtil.WaitAsync(() => received.Count >= 2);

        GetPayloads(received).ShouldBe(["1", "3"]);
        broker.GetClientSession("consumer").GetPendingMessagesCount().ShouldBe(1);
    }

    [Fact]
    public async Task Connect_ShouldNotRedeliverUnacknowledgedMessages_WhenSessionIsClean()
    {
        using InMemoryMqttBroker broker = new();
        MockedMqttClient publisher = await CreateConnectedClientAsync(broker);
        ConcurrentQueue<MqttApplicationMessageReceivedEventArgs> received = new();
        MockedMqttClient consumer = await CreateManuallyAcknowledgingClientAsync(broker, "consumer", true, received);
        MqttClientOptions options = consumer.Options!;

        await publisher.PublishAsync(CreateMessage("topic", "1", MqttQualityOfServiceLevel.AtLeastOnce));
        await AsyncTestingUtil.WaitAsync(() => !received.IsEmpty);
        await consumer.DisconnectAsync();

        await consumer.ConnectAsync(options);
        await SubscribeAsync(consumer, "topic", MqttQualityOfServiceLevel.AtLeastOnce);
        await publisher.PublishAsync(CreateMessage("topic", "2", MqttQualityOfServiceLevel.AtLeastOnce));
        await AsyncTestingUtil.WaitAsync(() => received.Count >= 2);

        GetPayloads(received).ShouldBe(["1", "2"]);
        broker.GetClientSession("consumer").GetPendingMessagesCount().ShouldBe(1);
    }

    [Theory]
    [InlineData(MqttQualityOfServiceLevel.AtMostOnce, MqttQualityOfServiceLevel.AtLeastOnce)]
    [InlineData(MqttQualityOfServiceLevel.AtLeastOnce, MqttQualityOfServiceLevel.AtMostOnce)]
    public async Task Connect_ShouldRedeliverUnacknowledgedMessages_WhenAnyOverlappingSubscriptionHasHigherQualityOfService(
        MqttQualityOfServiceLevel firstSubscriptionQualityOfServiceLevel,
        MqttQualityOfServiceLevel secondSubscriptionQualityOfServiceLevel)
    {
        using InMemoryMqttBroker broker = new();
        MockedMqttClient publisher = await CreateConnectedClientAsync(broker);
        ConcurrentQueue<MqttApplicationMessageReceivedEventArgs> received = new();
        MockedMqttClient consumer = await CreateManuallyAcknowledgingClientAsync(
            broker,
            "consumer",
            false,
            received,
            firstSubscriptionQualityOfServiceLevel,
            "topic/#");
        await SubscribeAsync(consumer, "topic/a", secondSubscriptionQualityOfServiceLevel);
        MqttClientOptions options = consumer.Options!;

        await publisher.PublishAsync(CreateMessage("topic/a", "1", MqttQualityOfServiceLevel.ExactlyOnce));
        await AsyncTestingUtil.WaitAsync(() => !received.IsEmpty);
        await consumer.DisconnectAsync();

        await consumer.ConnectAsync(options);
        await AsyncTestingUtil.WaitAsync(() => received.Count >= 2);

        GetPayloads(received).ShouldBe(["1", "1"]);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The action is invoked before disposing")]
    public void Connect_ShouldThrow_WhenClientOptionsAreNotSet()
    {
        using InMemoryMqttBroker broker = new();
        MockedMqttClient client = new(broker, Substitute.For<IMockedMqttOptions>());

        Action act = () => broker.Connect(client);

        act.ShouldThrow<InvalidOperationException>().Message.ShouldBe("Client options not set.");
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The action is invoked before disposing")]
    public void Disconnect_ShouldThrow_WhenClientOptionsAreNotSet()
    {
        using InMemoryMqttBroker broker = new();
        MockedMqttClient client = new(broker, Substitute.For<IMockedMqttOptions>());

        Action act = () => broker.Disconnect(client);

        act.ShouldThrow<InvalidOperationException>().Message.ShouldBe("Client options not set.");
    }

    [Fact]
    public async Task Disconnect_ShouldDoNothing_WhenClientSessionAlreadyEnded()
    {
        using InMemoryMqttBroker broker = new();
        MockedMqttClient client = await CreateClientAsync(broker, "consumer");
        await client.DisconnectAsync();

        await client.DisconnectAsync();

        client.IsConnected.ShouldBeFalse();
        Should.Throw<InvalidOperationException>(() => broker.GetClientSession("consumer"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PublishAsync_ShouldThrow_WhenClientIsDisconnected(bool cleanSession)
    {
        using InMemoryMqttBroker broker = new();
        MockedMqttClient client = await CreateClientAsync(broker, "client", cleanSession);
        await client.DisconnectAsync();

        Func<Task> act = () => client.PublishAsync(CreateMessage("topic"));

        (await act.ShouldThrowAsync<InvalidOperationException>()).Message.ShouldBe("The client is not connected.");
        broker.GetMessages("topic").ShouldBeEmpty();
    }

    [Fact]
    public async Task Subscribe_ShouldIgnoreSubscription_WhenClientIsNotConnectedYet()
    {
        using InMemoryMqttBroker broker = new();
        MockedMqttClient publisher = await CreateConnectedClientAsync(broker);
        IMockedMqttOptions mockOptions = Substitute.For<IMockedMqttOptions>();
        mockOptions.ConnectionDelay.Returns(TimeSpan.Zero);
        MockedMqttClient consumer = new(broker, mockOptions);
        consumer.ApplicationMessageReceivedAsync += args =>
        {
            args.AutoAcknowledge = false;
            return Task.CompletedTask;
        };

        await SubscribeAsync(consumer, "topic", MqttQualityOfServiceLevel.AtLeastOnce);
        await consumer.ConnectAsync(CreateMqtt5ClientOptions("consumer", false, uint.MaxValue));
        await publisher.PublishAsync(CreateMessage("topic", "1", MqttQualityOfServiceLevel.AtLeastOnce));

        // The messages are counted while publishing and the client never acknowledges them, so a subscription would be visible
        broker.GetClientSession("consumer").GetPendingMessagesCount().ShouldBe(0);
    }

    [Fact]
    public async Task Subscribe_ShouldSubscribeWithAtMostOnce_WhenTopicNamesAreSpecified()
    {
        using InMemoryMqttBroker broker = new();
        MockedMqttClient publisher = await CreateConnectedClientAsync(broker);
        ConcurrentQueue<MqttApplicationMessageReceivedEventArgs> received = new();
        MockedMqttClient consumer = await CreateClientAsync(broker, "consumer", false);
        consumer.ApplicationMessageReceivedAsync += args =>
        {
            args.AutoAcknowledge = false;
            received.Enqueue(args);
            return Task.CompletedTask;
        };
        MqttClientOptions options = consumer.Options.ShouldNotBeNull();

        broker.Subscribe(consumer, ["topic"]);

        await publisher.PublishAsync(CreateMessage("topic", "1", MqttQualityOfServiceLevel.AtLeastOnce));
        await AsyncTestingUtil.WaitAsync(() => !received.IsEmpty);
        await consumer.DisconnectAsync();
        await consumer.ConnectAsync(options);
        await publisher.PublishAsync(CreateMessage("topic", "2", MqttQualityOfServiceLevel.AtLeastOnce));
        await AsyncTestingUtil.WaitAsync(() => received.Count >= 2);

        // The QoS 0 delivery of the unacknowledged message is lost on disconnect instead of being redelivered
        GetPayloads(received).ShouldBe(["1", "2"]);
        broker.GetClientSession("consumer").GetPendingMessagesCount().ShouldBe(1);
    }

    [Fact]
    public async Task Subscribe_ShouldNotCreateSession_WhenClientSessionEnded()
    {
        using InMemoryMqttBroker broker = new();
        MockedMqttClient client = await CreateClientAsync(broker, "consumer");
        await client.DisconnectAsync();

        await SubscribeAsync(client, "topic", MqttQualityOfServiceLevel.AtLeastOnce);

        Should.Throw<InvalidOperationException>(() => broker.GetClientSession("consumer"));
    }

    [Fact]
    public async Task Subscribe_ShouldNotAffectSession_WhenSessionWasTakenOverByAnotherClient()
    {
        using InMemoryMqttBroker broker = new();
        MockedMqttClient publisher = await CreateConnectedClientAsync(broker);
        MqttClientOptions options = CreateMqtt5ClientOptions("consumer", false, uint.MaxValue);
        MockedMqttClient oldClient = await CreateManuallyAcknowledgingMqtt5ClientAsync(
            broker,
            options,
            new ConcurrentQueue<MqttApplicationMessageReceivedEventArgs>(),
            false);
        await CreateManuallyAcknowledgingMqtt5ClientAsync(
            broker,
            options,
            new ConcurrentQueue<MqttApplicationMessageReceivedEventArgs>(),
            false);

        await SubscribeAsync(oldClient, "topic", MqttQualityOfServiceLevel.AtLeastOnce);
        await publisher.PublishAsync(CreateMessage("topic", "1", MqttQualityOfServiceLevel.AtLeastOnce));

        // The messages are counted while publishing and the new client never acknowledges them, so a subscription would be visible
        broker.GetClientSession("consumer").GetPendingMessagesCount().ShouldBe(0);
    }

    [Fact]
    public async Task Unsubscribe_ShouldNotCreateSession_WhenClientSessionEnded()
    {
        using InMemoryMqttBroker broker = new();
        MockedMqttClient client = await CreateClientAsync(broker, "consumer");
        await client.DisconnectAsync();

        await client.UnsubscribeAsync(
            new MqttClientUnsubscribeOptionsBuilder()
                .WithTopicFilter("topic")
                .Build());

        Should.Throw<InvalidOperationException>(() => broker.GetClientSession("consumer"));
    }

    [Fact]
    public async Task Unsubscribe_ShouldNotAffectSession_WhenSessionWasTakenOverByAnotherClient()
    {
        using InMemoryMqttBroker broker = new();
        MockedMqttClient publisher = await CreateConnectedClientAsync(broker);
        ConcurrentQueue<MqttApplicationMessageReceivedEventArgs> newReceived = new();
        MqttClientOptions options = CreateMqtt5ClientOptions("consumer", false, uint.MaxValue);
        MockedMqttClient oldClient = await CreateManuallyAcknowledgingMqtt5ClientAsync(
            broker,
            options,
            new ConcurrentQueue<MqttApplicationMessageReceivedEventArgs>());
        await CreateManuallyAcknowledgingMqtt5ClientAsync(broker, options, newReceived, false);

        await oldClient.UnsubscribeAsync(
            new MqttClientUnsubscribeOptionsBuilder()
                .WithTopicFilter("topic")
                .Build());
        await publisher.PublishAsync(CreateMessage("topic", "1", MqttQualityOfServiceLevel.AtLeastOnce));
        await AsyncTestingUtil.WaitAsync(() => !newReceived.IsEmpty);

        GetPayloads(newReceived).ShouldBe(["1"]);
    }

    [Fact]
    public async Task WaitUntilAllMessagesAreConsumedAsync_ShouldReturnWithoutThrowing_WhenTokenIsAlreadyCanceled()
    {
        using InMemoryMqttBroker broker = new();
        MockedMqttClient publisher = await CreateConnectedClientAsync(broker);
        await CreateManuallyAcknowledgingClientAsync(
            broker,
            "consumer",
            true,
            new ConcurrentQueue<MqttApplicationMessageReceivedEventArgs>());
        await publisher.PublishAsync(CreateMessage("topic", "1", MqttQualityOfServiceLevel.AtLeastOnce));

        Task waitTask = broker.WaitUntilAllMessagesAreConsumedAsync([], new CancellationToken(true));

        await Should.NotThrowAsync(waitTask.WaitAsync(TimeSpan.FromSeconds(5)));
        broker.GetClientSession("consumer").GetPendingMessagesCount().ShouldBe(1);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The broker invoking it is disposed first")]
    public async Task WaitUntilAllMessagesAreConsumedAsync_ShouldThrow_WhenTokenIsCanceledRightAfterPollingDelay()
    {
        using CancellationTokenSource cancellationTokenSource = new();
        int delays = 0;

        // The token is canceled right after the first delay elapsed, before checking the messages again
        using InMemoryMqttBroker broker = new(cancellationToken =>
        {
            if (Interlocked.Increment(ref delays) > 1)
                return Task.Delay(10, cancellationToken);

            cancellationTokenSource.Cancel();

            return Task.CompletedTask;
        });
        MockedMqttClient publisher = await CreateConnectedClientAsync(broker);
        await CreateManuallyAcknowledgingClientAsync(
            broker,
            "consumer",
            true,
            new ConcurrentQueue<MqttApplicationMessageReceivedEventArgs>());
        await publisher.PublishAsync(CreateMessage("topic", "1", MqttQualityOfServiceLevel.AtLeastOnce));

        Task waitTask = broker.WaitUntilAllMessagesAreConsumedAsync([], cancellationTokenSource.Token);

        await Should.ThrowAsync<OperationCanceledException>(waitTask.WaitAsync(TimeSpan.FromSeconds(5)));
        broker.GetClientSession("consumer").GetPendingMessagesCount().ShouldBe(1);
    }

    [Fact]
    public async Task OutOfOrderAcknowledgments_ShouldReturnAcknowledgmentsSentBeforePreviousOnes()
    {
        using InMemoryMqttBroker broker = new();
        ConcurrentQueue<MqttApplicationMessageReceivedEventArgs> received = new();
        await CreateManuallyAcknowledgingClientAsync(broker, "consumer", false, received);
        await PublishSequenceAsync(broker, received, 4, MqttQualityOfServiceLevel.AtLeastOnce);

        await received.ElementAt(0).AcknowledgeAsync(CancellationToken.None);
        broker.OutOfOrderAcknowledgments.ShouldBeEmpty();

        await received.ElementAt(2).AcknowledgeAsync(CancellationToken.None);
        await received.ElementAt(1).AcknowledgeAsync(CancellationToken.None);
        await received.ElementAt(3).AcknowledgeAsync(CancellationToken.None);

        broker.OutOfOrderAcknowledgments.ShouldBe(["The message 3 from topic was acknowledged by consumer before the message 2 from topic."]);
        broker.GetClientSession("consumer").GetPendingMessagesCount().ShouldBe(0);
    }

    [Fact]
    public async Task OutOfOrderAcknowledgments_ShouldBeEmpty_WhenQualityOfServiceIsAtMostOnce()
    {
        using InMemoryMqttBroker broker = new();
        ConcurrentQueue<MqttApplicationMessageReceivedEventArgs> received = new();
        await CreateManuallyAcknowledgingClientAsync(broker, "consumer", false, received);
        await PublishSequenceAsync(broker, received, 2, MqttQualityOfServiceLevel.AtMostOnce);

        await received.ElementAt(1).AcknowledgeAsync(CancellationToken.None);

        broker.OutOfOrderAcknowledgments.ShouldBeEmpty();
    }

    [Fact]
    public async Task OutOfOrderAcknowledgments_ShouldBeEmpty_WhenPreviousMessageRequiresNoAcknowledgment()
    {
        using InMemoryMqttBroker broker = new();
        ConcurrentQueue<MqttApplicationMessageReceivedEventArgs> received = new();
        await CreateManuallyAcknowledgingClientAsync(broker, "consumer", false, received);
        await PublishSequenceAsync(broker, received, 1, MqttQualityOfServiceLevel.AtMostOnce);
        await PublishSequenceAsync(broker, received, 1, MqttQualityOfServiceLevel.AtLeastOnce);

        await received.ElementAt(1).AcknowledgeAsync(CancellationToken.None);

        broker.OutOfOrderAcknowledgments.ShouldBeEmpty();
    }

    [Fact]
    public async Task OutOfOrderAcknowledgments_ShouldIgnoreMessagesOfPreviousConnection()
    {
        using InMemoryMqttBroker broker = new();
        ConcurrentQueue<MqttApplicationMessageReceivedEventArgs> received = new();
        MockedMqttClient consumer = await CreateManuallyAcknowledgingClientAsync(broker, "consumer", false, received);
        await PublishSequenceAsync(broker, received, 2, MqttQualityOfServiceLevel.AtLeastOnce);
        MqttClientOptions options = consumer.Options!;
        await consumer.DisconnectAsync();

        // Ignored by the broker, which delivers the message again
        await received.ElementAt(1).AcknowledgeAsync(CancellationToken.None);
        await consumer.ConnectAsync(options);
        await AsyncTestingUtil.WaitAsync(() => received.Count == 4);
        await received.ElementAt(2).AcknowledgeAsync(CancellationToken.None);
        await received.ElementAt(3).AcknowledgeAsync(CancellationToken.None);

        broker.OutOfOrderAcknowledgments.ShouldBeEmpty();
        broker.GetClientSession("consumer").GetPendingMessagesCount().ShouldBe(0);
    }

    private static MqttClientOptions CreateMqtt5ClientOptions(string clientId, bool cleanStart, uint sessionExpiryInterval) =>
        new MqttClientOptionsBuilder()
            .WithClientId(clientId)
            .WithTcpServer("server")
            .WithProtocolVersion(MqttProtocolVersion.V500)
            .WithCleanStart(cleanStart)
            .WithSessionExpiryInterval(sessionExpiryInterval)
            .Build();

    private static async Task PublishSequenceAsync(
        InMemoryMqttBroker broker,
        ConcurrentQueue<MqttApplicationMessageReceivedEventArgs> received,
        int count,
        MqttQualityOfServiceLevel qualityOfServiceLevel)
    {
        int expectedCount = received.Count + count;
        MockedMqttClient publisher = await CreateConnectedClientAsync(broker);

        for (int i = 1; i <= count; i++)
        {
            await publisher.PublishAsync(CreateMessage("topic", $"{i}", qualityOfServiceLevel));
        }

        await AsyncTestingUtil.WaitAsync(() => received.Count == expectedCount);
    }

    private static async Task<MockedMqttClient> CreateManuallyAcknowledgingMqtt5ClientAsync(
        InMemoryMqttBroker broker,
        MqttClientOptions options,
        ConcurrentQueue<MqttApplicationMessageReceivedEventArgs> received,
        bool subscribe = true)
    {
        IMockedMqttOptions mockOptions = Substitute.For<IMockedMqttOptions>();
        mockOptions.ConnectionDelay.Returns(TimeSpan.Zero);

        MockedMqttClient client = new(broker, mockOptions);
        client.ApplicationMessageReceivedAsync += args =>
        {
            args.AutoAcknowledge = false;
            received.Enqueue(args);
            return Task.CompletedTask;
        };

        await client.ConnectAsync(options);

        if (subscribe)
            await SubscribeAsync(client, "topic", MqttQualityOfServiceLevel.AtLeastOnce);

        return client;
    }

    private static string[] GetPayloads(IEnumerable<MqttApplicationMessageReceivedEventArgs> received) =>
        [.. received.Select(eventArgs => eventArgs.ApplicationMessage.ConvertPayloadToString())];

    private static async Task<MockedMqttClient> CreateManuallyAcknowledgingClientAsync(
        InMemoryMqttBroker broker,
        string clientId,
        bool cleanSession,
        ConcurrentQueue<MqttApplicationMessageReceivedEventArgs> received,
        MqttQualityOfServiceLevel qualityOfServiceLevel = MqttQualityOfServiceLevel.AtLeastOnce,
        string topicFilter = "topic")
    {
        MockedMqttClient client = await CreateClientAsync(broker, clientId, cleanSession);

        client.ApplicationMessageReceivedAsync += args =>
        {
            args.AutoAcknowledge = false;
            received.Enqueue(args);
            return Task.CompletedTask;
        };

        await SubscribeAsync(client, topicFilter, qualityOfServiceLevel);

        return client;
    }

    private static Task SubscribeAsync(MockedMqttClient client, string topicFilter, MqttQualityOfServiceLevel qualityOfServiceLevel) =>
        client.SubscribeAsync(
            new MqttClientSubscribeOptionsBuilder()
                .WithTopicFilter(topicFilter, qualityOfServiceLevel)
                .Build());

    private static async Task WaitUntilAllMessagesAreConsumedAsync(InMemoryMqttBroker broker)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
        await broker.WaitUntilAllMessagesAreConsumedAsync([], timeout.Token);
    }

    private static Task<MockedMqttClient> CreateConnectedClientAsync(InMemoryMqttBroker broker) => CreateClientAsync(broker, "client");

    private static async Task<MockedMqttClient> CreateClientAsync(
        InMemoryMqttBroker broker,
        string clientId,
        bool cleanSession = true,
        string server = "server")
    {
        IMockedMqttOptions mockOptions = Substitute.For<IMockedMqttOptions>();
        mockOptions.ConnectionDelay.Returns(TimeSpan.Zero);

        MockedMqttClient client = new(broker, mockOptions);
        await client.ConnectAsync(
            new MqttClientOptionsBuilder()
                .WithClientId(clientId)
                .WithTcpServer(server)
                .WithCleanSession(cleanSession)
                .WithSessionExpiryInterval(cleanSession ? 0 : uint.MaxValue)
                .Build());

        return client;
    }

    private static Task<MockedMqttClient> CreateSubscribedClientAsync(
        InMemoryMqttBroker broker,
        string clientId,
        ConcurrentQueue<string> received,
        params string[] topicFilters) =>
        CreateSubscribedClientAsync(broker, clientId, received, topicFilters, true);

    private static async Task<MockedMqttClient> CreateSubscribedClientAsync(
        InMemoryMqttBroker broker,
        string clientId,
        ConcurrentQueue<string> received,
        string[] topicFilters,
        bool cleanSession,
        string server = "server")
    {
        MockedMqttClient client = await CreateClientAsync(broker, clientId, cleanSession, server);

        client.ApplicationMessageReceivedAsync += args =>
        {
            received.Enqueue(args.ApplicationMessage.ConvertPayloadToString());
            return Task.CompletedTask;
        };

        MqttClientSubscribeOptionsBuilder optionsBuilder = new();

        foreach (string topicFilter in topicFilters)
        {
            optionsBuilder.WithTopicFilter(topicFilter);
        }

        await client.SubscribeAsync(optionsBuilder.Build());

        return client;
    }

    private static MqttApplicationMessage CreateMessage(
        string topic,
        string payload = "payload",
        MqttQualityOfServiceLevel qualityOfServiceLevel = MqttQualityOfServiceLevel.AtMostOnce) =>
        new MqttApplicationMessageBuilder()
            .WithTopic(topic)
            .WithPayload(payload)
            .WithQualityOfServiceLevel(qualityOfServiceLevel)
            .Build();
}
