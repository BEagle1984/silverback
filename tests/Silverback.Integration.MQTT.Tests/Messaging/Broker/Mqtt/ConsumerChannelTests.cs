// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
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
    public async Task ReadNextAsync_ShouldReturnBufferedMessagesInOrder()
    {
        using ConsumerChannel channel = CreateStartedChannel();
        ConsumedApplicationMessage[] messages = await WriteMessagesAsync(channel, 3);

        ConsumedApplicationMessage[] readMessages = await ReadMessagesAsync(channel, 3);

        readMessages.ShouldBe(messages);
        messages.ShouldAllBe(message => channel.IsPending(message) && !message.IsReplayPending);
    }

    [Fact]
    public async Task ReadNextAsync_ShouldReplayUnresolvedMessagesBeforeBufferedMessages_WhenStartedAgain()
    {
        using ConsumerChannel channel = CreateStartedChannel();
        ConsumedApplicationMessage[] messages = await WriteMessagesAsync(channel, 5);
        await ReadMessagesAsync(channel, 4);
        channel.Defer(messages[0]);
        channel.MarkTracked(messages[2]);
        Acknowledge(channel, messages[1]);

        StartAgain(channel);

        // Whatever their state was. The last one wasn't read yet.
        (await ReadMessagesAsync(channel, 4)).ShouldBe([messages[0], messages[2], messages[3], messages[4]]);
    }

    [Fact]
    public async Task ReadNextAsync_ShouldReplayEachMessageOnce_WhenStartedAgainBeforeReplayingAllMessages()
    {
        using ConsumerChannel channel = CreateStartedChannel();
        ConsumedApplicationMessage[] messages = await WriteMessagesAsync(channel, 4);
        await ReadMessagesAsync(channel, 3);

        StartAgain(channel);
        (await ReadNextAsync(channel)).ShouldBeSameAs(messages[0]);

        StartAgain(channel);

        (await ReadMessagesAsync(channel, 4)).ShouldBe(messages);
        channel.ReadNextAsync().AsTask().IsCompleted.ShouldBeFalse();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ReadNextAsync_ShouldThrowAndKeepMessages_WhenReadingIsStopping(bool isStopRequested, bool isReplay)
    {
        using ConsumerChannel channel = CreateStartedChannel();
        ConsumedApplicationMessage[] messages = await WriteMessagesAsync(channel, 2);

        if (isReplay)
        {
            await ReadMessagesAsync(channel, 2);
            StartAgain(channel);
        }

        if (isStopRequested)
            channel.Incarnation.ShouldNotBeNull().RequestStop();
        else
            channel.CancelReading();

        await Should.ThrowAsync<OperationCanceledException>(ReadNextAsync(channel));
        await Should.ThrowAsync<OperationCanceledException>(ReadNextAsync(channel));

        StartAgain(channel);

        (await ReadMessagesAsync(channel, 2)).ShouldBe(messages);
    }

    [Fact]
    public async Task ReadNextAsync_ShouldThrowAndKeepReadMessage_WhenStopIsRequestedWhileWaiting()
    {
        using ConsumerChannel channel = CreateStartedChannel();
        Task<ConsumedApplicationMessage> readTask = channel.ReadNextAsync().AsTask();
        readTask.IsCompleted.ShouldBeFalse();

        // The reading is canceled only later
        channel.Incarnation.ShouldNotBeNull().RequestStop();
        ConsumedApplicationMessage message1 = await WriteMessageAsync(channel, 1);

        await Should.ThrowAsync<OperationCanceledException>(readTask.WaitAsync(Timeout));
        channel.IsPending(message1).ShouldBeTrue();

        StartAgain(channel);
        ConsumedApplicationMessage message2 = await WriteMessageAsync(channel, 2);

        (await ReadMessagesAsync(channel, 2)).ShouldBe([message1, message2]);
    }

    [Fact]
    public async Task ReadNextAsync_ShouldNotSkipIncompleteMessage_WhenTimeoutElapsesWhileStopIsRequested()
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

        Task<ConsumedApplicationMessage> readTask = channel.ReadNextAsync().AsTask();
        incarnation.RequestStop();
        timeProvider.Advance(TimeSpan.FromHours(1));

        // The incomplete message is consumed again by the next incarnation
        await Should.ThrowAsync<OperationCanceledException>(() => readTask.WaitAsync(Timeout));
        context.TransactionManager.ReceivedCalls().ShouldBeEmpty();
        incarnation.ChunkedMessages.Find(chunkedMessage.Key).ShouldBeSameAs(chunkedMessage);
    }

    [Fact]
    public async Task ReadNextAsync_ShouldResetMessage_WhenMessageIsReplayed()
    {
        using ConsumerChannel channel = CreateStartedChannel();
        ConsumedApplicationMessage message = await WriteMessageAsync(channel, 1);
        await ReadNextAsync(channel);
        channel.MarkTracked(message);
        channel.Defer(message).ShouldBe(ConsumerChannel.PendingState.Tracked);
        TaskCompletionSource<bool> rolledBackTaskCompletionSource = message.TaskCompletionSource;
        channel.MarkForReplay([message]);

        StartAgain(channel);
        ConsumedApplicationMessage readMessage = await ReadNextAsync(channel);

        readMessage.ShouldBeSameAs(message);
        message.IsReplayPending.ShouldBeFalse();
        message.IsDeferred.ShouldBeFalse();
        message.IsTracked.ShouldBeFalse();
        message.TaskCompletionSource.ShouldNotBeSameAs(rolledBackTaskCompletionSource);
        message.TaskCompletionSource.Task.IsCompleted.ShouldBeFalse();
        message.TaskCompletionSource.Task.CreationOptions.ShouldBe(TaskCreationOptions.RunContinuationsAsynchronously);
        rolledBackTaskCompletionSource.Task.CreationOptions.ShouldBe(TaskCreationOptions.RunContinuationsAsynchronously);
        (await rolledBackTaskCompletionSource.Task.WaitAsync(Timeout)).ShouldBeFalse();
    }

    [Fact]
    public async Task PrepareReplay_ShouldIgnoreMessagesBeingAcknowledged()
    {
        using ConsumerChannel channel = CreateStartedChannel();
        ConsumedApplicationMessage[] messages = await WriteMessagesAsync(channel, 3);
        await ReadMessagesAsync(channel, 3);

        // The acknowledgment of the second one failed: only a new connection can replay it
        channel.BeginAcknowledgment(messages[0]).ShouldBeTrue();
        channel.BeginAcknowledgment(messages[1]).ShouldBeTrue();
        channel.FailAcknowledgment(messages[1], new InvalidOperationException("test"));

        StartAgain(channel);

        messages.Select(message => message.IsReplayPending).ShouldBe([false, false, true]);
        (await ReadNextAsync(channel)).ShouldBeSameAs(messages[2]);
        channel.ReadNextAsync().AsTask().IsCompleted.ShouldBeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Defer_ShouldReturnWhetherMessageIsTracked_WhenMessageIsPending(bool isTracked)
    {
        using ConsumerChannel channel = CreateStartedChannel();
        ConsumedApplicationMessage message = await WriteMessageAsync(channel, 1);
        await ReadNextAsync(channel);

        if (isTracked)
            channel.MarkTracked(message);

        ConsumerChannel.PendingState state = channel.Defer(message);

        state.ShouldBe(isTracked ? ConsumerChannel.PendingState.Tracked : ConsumerChannel.PendingState.Untracked);
        message.IsDeferred.ShouldBeTrue();
    }

    [Theory]
    [InlineData("acknowledged")]
    [InlineData("acknowledgment failed")]
    [InlineData("rolled back")]
    public async Task Defer_ShouldReturnResolved_WhenMessageIsNotPending(string scenario)
    {
        using ConsumerChannel channel = CreateStartedChannel();
        ConsumedApplicationMessage message = await WriteMessageAsync(channel, 1);
        await ReadNextAsync(channel);
        channel.MarkTracked(message);
        Resolve(channel, message, scenario);

        ConsumerChannel.PendingState state = channel.Defer(message);

        state.ShouldBe(ConsumerChannel.PendingState.Resolved);
        message.IsDeferred.ShouldBeFalse();
    }

    [Fact]
    public async Task Acknowledged_ShouldRemoveMessageAndCompleteTaskWithTrue()
    {
        using ConsumerChannel channel = CreateStartedChannel();
        ConsumedApplicationMessage[] messages = await WriteMessagesAsync(channel, 2);
        await ReadNextAsync(channel);
        Task<bool> task = messages[0].TaskCompletionSource.Task;

        channel.Acknowledged(messages[0]);

        (await task.WaitAsync(Timeout)).ShouldBeTrue();
        messages[0].PendingNode.ShouldBeNull();
        StartAgain(channel);
        (await ReadNextAsync(channel)).ShouldBeSameAs(messages[1]);
    }

    [Fact]
    public async Task Acknowledged_ShouldCompleteTaskAndKeepPendingMessages_WhenMessageWasDiscardedByReset()
    {
        using ConsumerChannel channel = CreateStartedChannel();
        ConsumedApplicationMessage staleMessage = await WriteMessageAsync(channel, 1);
        await ReadNextAsync(channel);
        channel.Reset();
        ConsumedApplicationMessage message = await WriteMessageAsync(channel, 2);
        await ReadNextAsync(channel);

        // A delivery of the disconnected session, committed with its sequence (it isn't acknowledged on the new connection)
        channel.Acknowledged(staleMessage);

        (await staleMessage.TaskCompletionSource.Task.WaitAsync(Timeout)).ShouldBeTrue();
        channel.IsPending(message).ShouldBeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailAcknowledgment_ShouldFaultTaskAndReturnTrue_WhenReaderIsProcessingMessage(bool isReplayed)
    {
        using ConsumerChannel channel = CreateStartedChannel();
        ConsumedApplicationMessage message = await WriteMessageAsync(channel, 1);
        await ReadNextAsync(channel);

        if (isReplayed)
        {
            channel.Defer(message);
            StartAgain(channel);
            await ReadNextAsync(channel);
        }

        await AssertFailAcknowledgmentAsync(channel, message, true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailAcknowledgment_ShouldFaultTaskAndReturnFalse_WhenReaderMovedOn(bool isStartedAgain)
    {
        using ConsumerChannel channel = CreateStartedChannel();
        ConsumedApplicationMessage[] messages = await WriteMessagesAsync(channel, 2);
        await ReadNextAsync(channel);

        if (isStartedAgain)
        {
            // The reader was still processing the message
            channel.BeginAcknowledgment(messages[0]).ShouldBeTrue();
            StartAgain(channel);
        }
        else
        {
            channel.Defer(messages[0]);
        }

        await AssertFailAcknowledgmentAsync(channel, messages[0], false);
    }

    [Fact]
    public async Task MarkForReplay_ShouldMarkRolledBackAndLaterPendingMessages()
    {
        using ConsumerChannel channel = CreateStartedChannel();
        ConsumedApplicationMessage[] messages = await WriteMessagesAsync(channel, 5);
        await ReadMessagesAsync(channel, 4);
        Task<bool>[] tasks = [.. messages.Select(message => message.TaskCompletionSource.Task)];

        channel.MarkForReplay([messages[2], messages[1]]);

        // The first one can still be committed (e.g. with the previous batch) and the last one wasn't read yet
        messages.Select(message => message.IsReplayPending).ShouldBe([false, true, true, true, false]);
        tasks[0].IsCompleted.ShouldBeFalse();
        (await tasks[1].WaitAsync(Timeout)).ShouldBeFalse();
        (await tasks[2].WaitAsync(Timeout)).ShouldBeFalse();
        (await tasks[3].WaitAsync(Timeout)).ShouldBeFalse();
        tasks[4].IsCompleted.ShouldBeFalse();

        channel.BeginAcknowledgment(messages[0]).ShouldBeTrue();
        channel.BeginAcknowledgment(messages[3]).ShouldBeFalse();
    }

    [Fact]
    public async Task MarkForReplay_ShouldIgnoreMessagesBeingAcknowledged()
    {
        using ConsumerChannel channel = CreateStartedChannel();
        ConsumedApplicationMessage[] messages = await WriteMessagesAsync(channel, 3);
        await ReadMessagesAsync(channel, 3);

        // The second message was committed with another sequence and is being acknowledged when the first one is rolled back
        channel.BeginAcknowledgment(messages[1]).ShouldBeTrue();
        Task<bool> acknowledgingTask = messages[1].TaskCompletionSource.Task;

        channel.MarkForReplay([messages[0]]);

        messages.Select(message => message.IsReplayPending).ShouldBe([true, false, true]);
        acknowledgingTask.IsCompleted.ShouldBeFalse();
        channel.Acknowledged(messages[1]);
        (await acknowledgingTask.WaitAsync(Timeout)).ShouldBeTrue();
    }

    [Fact]
    public async Task MarkForReplay_ShouldMarkMessagesFromTheirFirstChunk()
    {
        using ConsumerChannel channel = CreateStartedChannel();
        ConsumedApplicationMessage[] messages = await WriteMessagesAsync(channel, 7);
        await ReadMessagesAsync(channel, 7);
        channel.SetChunks([messages[1], messages[3]]);
        channel.SetChunks([messages[2], messages[5]]);

        channel.MarkForReplay([messages[4]]);

        // The last chunk of the second message is replayed, therefore also its first one and then the first message
        messages.Select(message => message.IsReplayPending).ShouldBe([false, true, true, true, true, true, true]);
    }

    [Fact]
    public async Task MarkForReplay_ShouldIgnoreChunksBeingAcknowledged()
    {
        using ConsumerChannel channel = CreateStartedChannel();
        ConsumedApplicationMessage[] messages = await WriteMessagesAsync(channel, 3);
        await ReadMessagesAsync(channel, 3);
        channel.SetChunks([messages[0], messages[2]]);
        channel.BeginAcknowledgment(messages[0]).ShouldBeTrue();

        channel.MarkForReplay([messages[1]]);

        messages.Select(message => message.IsReplayPending).ShouldBe([false, true, false]);
    }

    [Fact]
    public async Task BeginAcknowledgment_ShouldReturnTrue_WhenMessageWasReplayed()
    {
        using ConsumerChannel channel = CreateStartedChannel();
        ConsumedApplicationMessage message = await WriteMessageAsync(channel, 1);
        await ReadNextAsync(channel);
        channel.MarkForReplay([message]);
        channel.BeginAcknowledgment(message).ShouldBeFalse();
        message.IsAcknowledging.ShouldBeFalse();

        StartAgain(channel);
        await ReadNextAsync(channel);

        channel.BeginAcknowledgment(message).ShouldBeTrue();
        message.IsAcknowledging.ShouldBeTrue();
    }

    [Fact]
    public async Task BeginAcknowledgment_ShouldMarkAllChunks()
    {
        using ConsumerChannel channel = CreateStartedChannel();
        ConsumedApplicationMessage[] messages = await WriteMessagesAsync(channel, 3);
        await ReadMessagesAsync(channel, 3);
        channel.SetChunks([messages[0], messages[2]]);

        channel.BeginAcknowledgment(messages[0]).ShouldBeTrue();
        channel.BeginAcknowledgment(messages[2]).ShouldBeTrue();

        messages.Select(message => message.IsAcknowledging).ShouldBe([true, false, true]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task BeginAcknowledgment_ShouldReturnFalseForAllChunks_WhenAnotherMessageWasRolledBack(int chunkIndex)
    {
        using ConsumerChannel channel = CreateStartedChannel();
        ConsumedApplicationMessage[] messages = await WriteMessagesAsync(channel, 3);
        await ReadMessagesAsync(channel, 3);
        channel.SetChunks([messages[0], messages[2]]);

        // The later messages are replayed as well, hence the last chunk
        channel.MarkForReplay([messages[1]]);

        channel.BeginAcknowledgment(messages[chunkIndex]).ShouldBeFalse();
        messages.ShouldAllBe(message => !message.IsAcknowledging && message.IsReplayPending);
    }

    [Fact]
    public async Task GetReplayedDeliveries_ShouldReturnReadMessagesReplayedByPrepareReplay()
    {
        using ConsumerChannel channel = CreateStartedChannel();
        ConsumedApplicationMessage[] messages = await WriteMessagesAsync(channel, 6);

        foreach (ConsumedApplicationMessage message in await ReadMessagesAsync(channel, 5))
        {
            message.Delivery = new Delivery(new BrokerMessage(new MqttMessageIdentifier("client1", message.Id)));
        }

        Acknowledge(channel, messages[0]);
        channel.BeginAcknowledgment(messages[1]).ShouldBeTrue();
        channel.BeginAcknowledgment(messages[2]).ShouldBeTrue();
        channel.FailAcknowledgment(messages[2], new InvalidOperationException("test"));
        channel.MarkForReplay([messages[3]]);

        IReadOnlyCollection<Delivery> replayedDeliveries = channel.GetReplayedDeliveries();

        // The last message is still in the buffer
        replayedDeliveries.ShouldBe([messages[3].Delivery!, messages[4].Delivery!]);

        StartAgain(channel);

        messages.Where(message => message.IsReplayPending && message.Delivery != null)
            .Select(message => message.Delivery)
            .ShouldBe(replayedDeliveries);
    }

    [Fact]
    public async Task GetReplayedDeliveries_ShouldReturnNothing_WhenChannelIsReset()
    {
        using ConsumerChannel channel = CreateStartedChannel();
        ConsumedApplicationMessage message = await WriteMessageAsync(channel, 1);
        await ReadNextAsync(channel);
        message.Delivery = new Delivery(new BrokerMessage(new MqttMessageIdentifier("client1", message.Id)));
        channel.GetReplayedDeliveries().ShouldBe([message.Delivery]);

        channel.Reset();

        channel.GetReplayedDeliveries().ShouldBeEmpty();
    }

    [Fact]
    public async Task IsPending_ShouldReturnFalse_WhenChannelIsResetOrMessageIsAcknowledged()
    {
        using ConsumerChannel channel = CreateStartedChannel();
        ConsumedApplicationMessage[] messages = await WriteMessagesAsync(channel, 2);
        await ReadMessagesAsync(channel, 2);

        channel.IsPending(messages[0]).ShouldBeTrue();
        channel.Acknowledged(messages[0]);
        channel.IsPending(messages[0]).ShouldBeFalse();

        channel.IsPending(messages[1]).ShouldBeTrue();
        channel.Reset();
        channel.IsPending(messages[1]).ShouldBeFalse();
    }

    [Fact]
    public async Task SetChunks_ShouldGroupChunksUntilReplayed()
    {
        using ConsumerChannel channel = CreateStartedChannel();
        ConsumedApplicationMessage[] messages = await WriteMessagesAsync(channel, 3);
        await ReadMessagesAsync(channel, 3);
        channel.GetChunks(messages[0]).ShouldBe([messages[0]]);

        channel.SetChunks([messages[0], messages[2]]);

        channel.GetChunks(messages[0]).ShouldBe([messages[0], messages[2]]);
        channel.GetChunks(messages[1]).ShouldBe([messages[1]]);
        channel.GetChunks(messages[2]).ShouldBe([messages[0], messages[2]]);

        StartAgain(channel);
        await ReadMessagesAsync(channel, 3);

        channel.GetChunks(messages[0]).ShouldBe([messages[0]]);
        channel.GetChunks(messages[2]).ShouldBe([messages[2]]);
    }

    [Fact]
    public async Task MarkTracked_ShouldMarkAllChunks()
    {
        using ConsumerChannel channel = CreateStartedChannel();
        ConsumedApplicationMessage[] messages = await WriteMessagesAsync(channel, 3);
        await ReadMessagesAsync(channel, 3);
        channel.SetChunks([messages[0], messages[2]]);

        channel.MarkTracked(messages[0]);

        messages.Select(message => message.IsTracked).ShouldBe([true, false, true]);
    }

    [Fact]
    public async Task Reset_ShouldDiscardPendingBufferedAndReplayedMessages()
    {
        using ConsumerChannel channel = CreateStartedChannel();
        ConsumedApplicationMessage[] messages = await WriteMessagesAsync(channel, 4);
        await ReadMessagesAsync(channel, 3);
        StartAgain(channel);
        await ReadNextAsync(channel);

        channel.Reset();

        messages.ShouldAllBe(message => message.PendingNode == null);
        ConsumedApplicationMessage newMessage = await WriteMessageAsync(channel, 5);
        (await ReadNextAsync(channel)).ShouldBeSameAs(newMessage);

        StartAgain(channel);

        (await ReadNextAsync(channel)).ShouldBeSameAs(newMessage);
        channel.ReadNextAsync().AsTask().IsCompleted.ShouldBeFalse();
    }

    private static ConsumerChannel CreateChannel() => new(10, 0, Substitute.For<ISilverbackLogger>());

    private static ConsumerChannel CreateStartedChannel()
    {
        ConsumerChannel channel = CreateChannel();
        channel.StartReading(new ChannelIncarnation(RequestHandlingConsumer.CreateSubstitute()));

        return channel;
    }

    // As done by the manager, once the current incarnation is dead
    private static void StartAgain(ConsumerChannel channel)
    {
        channel.CancelReading();
        channel.PrepareReplay();
        channel.StartReading(new ChannelIncarnation(RequestHandlingConsumer.CreateSubstitute()));
    }

    private static void Acknowledge(ConsumerChannel channel, ConsumedApplicationMessage message)
    {
        channel.BeginAcknowledgment(message).ShouldBeTrue();
        channel.Acknowledged(message);
    }

    private static void Resolve(ConsumerChannel channel, ConsumedApplicationMessage message, string outcome)
    {
        switch (outcome)
        {
            case "acknowledged":
                Acknowledge(channel, message);
                break;
            case "acknowledgment failed":
                channel.BeginAcknowledgment(message).ShouldBeTrue();
                channel.FailAcknowledgment(message, new InvalidOperationException("test"));
                break;
            case "rolled back":
                channel.MarkForReplay([message]);
                break;
        }
    }

    private static async Task AssertFailAcknowledgmentAsync(
        ConsumerChannel channel,
        ConsumedApplicationMessage message,
        bool expectedIsObservedByReader)
    {
        InvalidOperationException exception = new("test");

        bool isObservedByReader = channel.FailAcknowledgment(message, exception);

        isObservedByReader.ShouldBe(expectedIsObservedByReader);
        InvalidOperationException thrownException =
            await Should.ThrowAsync<InvalidOperationException>(message.TaskCompletionSource.Task.WaitAsync(Timeout));
        thrownException.ShouldBeSameAs(exception);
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

    private static Task<ConsumedApplicationMessage> ReadNextAsync(ConsumerChannel channel) =>
        channel.ReadNextAsync().AsTask().WaitAsync(Timeout);

    private static async Task<ConsumedApplicationMessage[]> ReadMessagesAsync(ConsumerChannel channel, int count)
    {
        ConsumedApplicationMessage[] messages = new ConsumedApplicationMessage[count];

        for (int i = 0; i < count; i++)
        {
            messages[i] = await ReadNextAsync(channel);
        }

        return messages;
    }
}
