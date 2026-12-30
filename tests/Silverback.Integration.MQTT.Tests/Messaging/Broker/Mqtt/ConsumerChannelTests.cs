// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using MQTTnet;
using MQTTnet.Packets;
using NSubstitute;
using Shouldly;
using Silverback.Configuration;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Broker.Mqtt;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Consuming.Transaction;
using Silverback.Messaging.Sequences.Chunking;
using Silverback.Tests.Logging;
using Silverback.Tests.Types;
using Xunit;

namespace Silverback.Tests.Integration.Mqtt.Messaging.Broker.Mqtt;

public class ConsumerChannelTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task TryTakeReplayedCore_ShouldReturnPreparedMessagesInOrder()
    {
        using ConsumerChannel channel = CreateStartedChannel();
        ConsumedApplicationMessage[] messages = await WriteMessagesAsync(channel, 3);

        channel.PrepareReplayCore([messages[0], messages[2]]);

        // They can't be resolved until they are taken
        messages.Select(message => message.IsReplayPending).ShouldBe([true, false, true]);
        channel.TryTakeReplayedCore(out ConsumedApplicationMessage? message1).ShouldBeTrue();
        message1.ShouldBeSameAs(messages[0]);
        messages.Select(message => message.IsReplayPending).ShouldBe([false, false, true]);
        channel.TryTakeReplayedCore(out ConsumedApplicationMessage? message2).ShouldBeTrue();
        message2.ShouldBeSameAs(messages[2]);
        messages.ShouldAllBe(message => !message.IsReplayPending);
        channel.TryTakeReplayedCore(out ConsumedApplicationMessage? message3).ShouldBeFalse();
        message3.ShouldBeNull();
    }

    // Started again before all the messages were replayed
    [Fact]
    public async Task PrepareReplayCore_ShouldReplaceMessagesToBeReplayed()
    {
        using ConsumerChannel channel = CreateStartedChannel();
        ConsumedApplicationMessage[] messages = await WriteMessagesAsync(channel, 2);
        channel.PrepareReplayCore(messages);

        channel.PrepareReplayCore([messages[1]]);

        channel.TryTakeReplayedCore(out ConsumedApplicationMessage? message).ShouldBeTrue();
        message.ShouldBeSameAs(messages[1]);
        channel.TryTakeReplayedCore(out _).ShouldBeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ThrowIfStopping_ShouldThrow_WhenReadingIsStopping(bool isStopRequested)
    {
        using ConsumerChannel channel = CreateStartedChannel();
        Should.NotThrow(channel.ThrowIfStopping);

        if (isStopRequested)
            channel.Incarnation.ShouldNotBeNull().RequestStop();
        else
            channel.CancelReading();

        Should.Throw<OperationCanceledException>(channel.ThrowIfStopping);
    }

    [Fact]
    public async Task ReadAsync_ShouldNotSkipIncompleteMessage_WhenTimeoutElapsesWhileStopIsRequested()
    {
        FakeTimeProvider timeProvider = new();
        using ConsumerChannel channel = CreateStartedChannel();
        ChannelIncarnation incarnation = channel.Incarnation.ShouldNotBeNull();
        ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(
            serviceProvider: ServiceProviderHelper.GetScopedServiceProvider(services => services
                .AddSingleton<TimeProvider>(timeProvider)
                .AddFakeLogger()
                .AddSilverback()
                .WithConnectionToMessageBroker(options => options.AddMqtt())),
            transactionManager: Substitute.For<IConsumerTransactionManager>());
        BufferedChunkedMessage chunkedMessage = new(
            new ChunkedMessageKey("some-topic", "key"),
            2,
            context,
            Substitute.For<ISilverbackLogger>());
        incarnation.ChunkedMessages.Add(chunkedMessage);

        Task<ConsumedApplicationMessage> readTask = channel.ReadAsync().AsTask();
        incarnation.RequestStop();
        timeProvider.Advance(TimeSpan.FromHours(1));

        // The incomplete message is consumed again by the next incarnation
        await Should.ThrowAsync<OperationCanceledException>(() => readTask.WaitAsync(Timeout));
        context.TransactionManager.ReceivedCalls().ShouldBeEmpty();
        incarnation.ChunkedMessages.Find(chunkedMessage.Key).ShouldBeSameAs(chunkedMessage);
    }

    [Fact]
    public async Task Reset_ShouldDiscardBufferedAndReplayedMessages()
    {
        using ConsumerChannel channel = CreateStartedChannel();
        ConsumedApplicationMessage[] messages = await WriteMessagesAsync(channel, 3);
        (await channel.ReadAsync().AsTask().WaitAsync(Timeout)).ShouldBeSameAs(messages[0]);
        channel.PrepareReplayCore([messages[0]]);

        channel.Reset();

        channel.TryTakeReplayedCore(out _).ShouldBeFalse();
        ConsumedApplicationMessage newMessage = await WriteMessageAsync(channel, 4);
        (await channel.ReadAsync().AsTask().WaitAsync(Timeout)).ShouldBeSameAs(newMessage);
    }

    private static ConsumerChannel CreateChannel() => new(10, 0, Substitute.For<ISilverbackLogger>());

    private static ConsumerChannel CreateStartedChannel()
    {
        ConsumerChannel channel = CreateChannel();
        channel.StartReading(new ChannelIncarnation(RequestHandlingConsumer.CreateSubstitute()));

        return channel;
    }

    private static async Task<ConsumedApplicationMessage> WriteMessageAsync(ConsumerChannel channel, long position)
    {
        ConsumedApplicationMessage message = new(
            new MqttApplicationMessageReceivedEventArgs(
                "client1",
                new MqttApplicationMessage
                {
                    Topic = "some-topic"
                },
                new MqttPublishPacket(),
                (_, _) => Task.CompletedTask),
            channel,
            position);

        await channel.WriteAsync(message);

        return message;
    }

    private static async Task<ConsumedApplicationMessage[]> WriteMessagesAsync(ConsumerChannel channel, int count)
    {
        ConsumedApplicationMessage[] messages = new ConsumedApplicationMessage[count];

        for (int i = 0; i < count; i++)
        {
            messages[i] = await WriteMessageAsync(channel, i + 1);
        }

        return messages;
    }
}
