// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MQTTnet.Exceptions;
using MQTTnet.Formatter;
using MQTTnet.Packets;
using MQTTnet.Protocol;
using NSubstitute;
using Shouldly;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Messaging.Broker.Mqtt;
using Silverback.Messaging.Configuration.Mqtt;
using Silverback.Messaging.Headers;
using Silverback.Messaging.Messages;
using Silverback.Tests.Integration.Mqtt.TestTypes;
using Silverback.Tests.Types.Domain;
using Silverback.Util;
using Xunit;
using MqttUserProperty = MQTTnet.Packets.MqttUserProperty;

namespace Silverback.Tests.Integration.Mqtt.Messaging.Broker.Mqtt;

public class ConsumerChannelsManagerTests
{
    private const string RestartSkippedMessage = "Skipping rollback restart of channel 0";

    private const string ReaderExitedMessage = "Exited processing loop of channel 0";

    private const string ReaderStartingMessage = "Starting processing loop of channel 0";

    private const string ReadingMessage = "Reading channel 0";

    private const string RestartPlannedMessage = "Stopping processing loop of channel 0";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task OnMessageReceived_ShouldWriteAllChunksToSameChannel_WhenChunkMessageIdIsSet()
    {
        await using ConsumerHarness harness = new(degreeOfParallelism: 3);
        await harness.ConnectAsync();

        for (byte number = 0; number < 4; number++)
        {
            await harness.DeliverAsync(number, chunkMessageId: "chunked-message");
        }

        await harness.WaitUntilAcknowledgedAsync(4);

        harness.Behavior.ChannelIds.Values.Distinct().Count().ShouldBe(1);
    }

    [Theory]
    [InlineData(MqttProtocolVersion.V500, false)]
    [InlineData(MqttProtocolVersion.V500, true)]
    [InlineData(MqttProtocolVersion.V311, true)]
    public async Task OnMessageReceived_ShouldWriteToChannelsInTurn_WhenChunkMessageIdIsNotRead(
        MqttProtocolVersion protocolVersion,
        bool hasOtherUserProperty)
    {
        await using ConsumerHarness harness = new(degreeOfParallelism: 3, protocolVersion: protocolVersion);
        await harness.ConnectAsync();

        // The chunk message id is a header, ignored when the protocol version doesn't support the user properties
        for (byte number = 0; number < 4; number++)
        {
            await harness.DeliverAsync(
                number,
                chunkMessageId: protocolVersion == MqttProtocolVersion.V311 ? "chunked-message" : null,
                otherUserProperty: hasOtherUserProperty);
        }

        await harness.WaitUntilAcknowledgedAsync(4);

        harness.Behavior.ChannelIds.OrderBy(pair => pair.Key).Select(pair => pair.Value).ShouldBe(["0", "1", "2", "0"]);
    }

    [Theory]
    [InlineData(false, DefaultMessageHeaders.ChunkIndex, DefaultMessageHeaders.MessageKey)]
    [InlineData(true, "custom-index", "custom-key")]
    [InlineData(true, DefaultMessageHeaders.ChunkIndex, DefaultMessageHeaders.MessageKey)]
    public async Task OnMessageReceived_ShouldWriteAllChunksToSameChannel_WhenOnlyMessageKeyIsSet(
        bool areHeadersRenamed,
        string indexHeaderName,
        string keyHeaderName)
    {
        CustomHeadersMappings mappings = new();

        if (areHeadersRenamed)
        {
            mappings.Add(DefaultMessageHeaders.ChunkIndex, "custom-index");
            mappings.Add(DefaultMessageHeaders.MessageKey, "custom-key");
        }

        await using ConsumerHarness harness = new(degreeOfParallelism: 3, customHeadersMappings: mappings);
        await harness.ConnectAsync();

        for (byte number = 0; number < 4; number++)
        {
            await harness.DeliverAsync(
                number,
                new Dictionary<string, string>
                {
                    [indexHeaderName] = $"{number}",
                    [keyHeaderName] = "message"
                });
        }

        await harness.WaitUntilAcknowledgedAsync(4);

        harness.Behavior.ChannelIds.Values.Distinct().Count().ShouldBe(1);
    }

    [Theory]
    [InlineData(DefaultMessageHeaders.MessageKey)]
    [InlineData(DefaultMessageHeaders.ChunkIndex)]
    public async Task OnMessageReceived_ShouldWriteToChannelsInTurn_WhenNotChunkedOrWithoutKey(string headerName)
    {
        await using ConsumerHarness harness = new(degreeOfParallelism: 3);
        await harness.ConnectAsync();

        for (byte number = 0; number < 4; number++)
        {
            await harness.DeliverAsync(number, new Dictionary<string, string> { [headerName] = "1" });
        }

        await harness.WaitUntilAcknowledgedAsync(4);

        harness.Behavior.ChannelIds.OrderBy(pair => pair.Key).Select(pair => pair.Value).ShouldBe(["0", "1", "2", "0"]);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Disposing the harness stops the consumer and clears the log callback first")]
    public async Task Read_ShouldNotProcessMessage_WhenStopIsRequestedWhileWaitingForIt()
    {
        await using ConsumerHarness harness = new();
        using ManualResetEventSlim releaseConsumerStop = new();
        await harness.ConnectAsync();
        ConsumerChannel channel = harness.Channels.Single();
        ChannelIncarnation incarnation = channel.Incarnation.ShouldNotBeNull();

        // The reader already checked whether the stop is requested
        await harness.Logger.WaitForAsync(record => record.Message.StartsWith(ReadingMessage, StringComparison.Ordinal));

        // The requested stop is held before it cancels the reading
        harness.Logger.OnLog = record =>
        {
            if (record.Message.StartsWith("Stopping consumer...", StringComparison.Ordinal))
                releaseConsumerStop.Wait(Timeout);
        };

        try
        {
            // E.g. a batch that failed after its max wait time
            incarnation.RequestStop();
            await harness.DeliverAsync(0);
            await incarnation.Dead.WaitAsync(Timeout);

            harness.Behavior.Processed.ShouldBeEmpty();
            harness.Acknowledged.ShouldBeEmpty();

            // Replayed if the consumer is started again on the same connection
            harness.PendingMessagesCount.ShouldBe(1);
        }
        finally
        {
            releaseConsumerStop.Set();
        }

        await AsyncTestingUtil.WaitAsync(() => harness.Client.Status == ClientStatus.Disconnected, Timeout);

        harness.Client.Status.ShouldBe(ClientStatus.Disconnected);
        harness.Behavior.Processed.ShouldBeEmpty();
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Disposing the harness stops the consumer and clears the log callback first")]
    public async Task ConnectionLost_ShouldReconnectAndStartConsumer_WhenStopIsRequestedWhileStopping()
    {
        await using ConsumerHarness harness = new();
        using ManualResetEventSlim releaseConsumerStop = new();
        await harness.ConnectAsync();
        CancellationToken processingToken = harness.Consumer.RequestHandler.ProcessingToken;

        // The stop caused by the lost connection is held, before it completes
        harness.Logger.OnLog = record =>
        {
            if (record.Message.StartsWith("Stopping consumer...", StringComparison.Ordinal))
                releaseConsumerStop.Wait(Timeout);
        };

        try
        {
            harness.LoseConnection();
            await harness.Logger.WaitForAsync(record => record.Message.StartsWith("Stopping consumer...", StringComparison.Ordinal));
            harness.Consumer.RequestHandler.RequestStop(null, processingToken);
        }
        finally
        {
            releaseConsumerStop.Set();
        }

        await harness.Reconnected.Task.WaitAsync(Timeout);
        await harness.DeliverAsync(0);
        await harness.WaitUntilAcknowledgedAsync(1);

        harness.Client.Status.ShouldBe(ClientStatus.Initialized);
        harness.Acknowledged.ShouldBe([0]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Disposing the harness stops the consumer, which awaits the processing and clears the log callback first")]
    public async Task Read_ShouldReplayMessageWhenStartedAgain_WhenConsumerIsStoppedWhileProcessing(bool isTracked)
    {
        await using ConsumerHarness harness = new();
        TaskCompletionSource<bool> stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Behavior.OnProcessing = async (context, _, attempt) =>
        {
            if (attempt > 0)
                return true;

            if (isTracked)
                AddToPendingSequence(context);

            await context.Consumer.StopAsync(false);
            stopped.TrySetResult(true);

            return false;
        };
        await harness.ConnectAsync();

        await harness.DeliverAsync(0);
        await stopped.Task.WaitAsync(Timeout);
        await harness.Logger.WaitForAsync(record => record.Message.StartsWith(ReaderExitedMessage, StringComparison.Ordinal));

        harness.Acknowledged.ShouldBeEmpty();

        await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);
        await harness.WaitUntilAcknowledgedAsync(1);

        harness.Behavior.Processed.ShouldBe([0, 0]);
        harness.Acknowledged.ShouldBe([0]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Disposing the harness stops the consumer, which awaits the processing and clears the log callback first")]
    public async Task Read_ShouldReplayFailedMessage_WhenProcessingFailsAfterConsumerWasStopped(bool isStartedBeforeFailure)
    {
        await using ConsumerHarness harness = new();
        TaskCompletionSource<bool> processing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> failProcessing = harness.CreateGate();

        // The failure isn't rolled back, as when a behavior preceding the transaction fails
        harness.Behavior.OnProcessing = async (_, number, attempt) =>
        {
            if (number != 0 || attempt > 0)
                return true;

            processing.TrySetResult(true);
            await failProcessing.Task.WaitAsync(Timeout);
            throw new InvalidOperationException("Processing failed.");
        };
        await harness.ConnectAsync();
        await harness.DeliverAsync(0);
        await processing.Task.WaitAsync(Timeout);
        await harness.Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);

        if (isStartedBeforeFailure)
            await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);

        failProcessing.SetResult(true);

        if (!isStartedBeforeFailure)
        {
            await harness.Logger.WaitForAsync(record => record.EventId == IntegrationLogEvents.ConsumerFatalError.EventId.Id);
            await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);
        }

        await harness.DeliverAsync(1);
        await harness.WaitUntilAcknowledgedAsync(2);

        // The client stays connected, so the broker wouldn't deliver the message again
        harness.Connections.ShouldBe(1);
        harness.Client.Status.ShouldBe(ClientStatus.Initialized);
        harness.Behavior.Processed.ShouldBe([0, 0, 1]);
        harness.Acknowledged.ShouldBe([0, 1]);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Disposing the harness stops the consumer, which awaits the processing and clears the log callback first")]
    public async Task Read_ShouldReplayMessage_WhenLaterMessageIsRolledBackWhileProcessing()
    {
        await using ConsumerHarness harness = new();
        ConcurrentDictionary<int, IBrokerMessageIdentifier> identifiers = new();
        harness.Behavior.OnProcessing = async (context, number, attempt) =>
        {
            IBrokerMessageIdentifier identifier = context.Envelope.BrokerMessageIdentifier;

            if (attempt == 0)
            {
                // Added to two sequences, which are rolled back later
                identifiers[number] = identifier;
                AddToPendingSequence(context);

                return false;
            }

            if (number != 0 || attempt > 1)
                return true;

            // The reader must restart, to replay the later message after this one
            await context.Consumer.RollbackAsync(identifiers[1]);

            return false;
        };
        await harness.ConnectAsync();
        await harness.DeliverAsync(0);
        await harness.DeliverAsync(1);
        await AsyncTestingUtil.WaitAsync(() => harness.Behavior.Processed.Count == 2, Timeout);

        await harness.Consumer.RollbackAsync(identifiers[0]).AsTask().WaitAsync(Timeout);
        await harness.WaitUntilAcknowledgedAsync(2);

        harness.Behavior.Processed.ShouldBe([0, 1, 0, 0, 1]);
        harness.Acknowledged.ShouldBe([0, 1]);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Disposing the harness stops the consumer, which awaits the processing and clears the log callback first")]
    public async Task Read_ShouldReplayEachMessageOnceInReceiveOrder_WhenStoppedAgainWhileReplaying()
    {
        await using ConsumerHarness harness = new();
        harness.Behavior.OnProcessing = async (context, number, attempt) =>
        {
            if (attempt == 0)
            {
                AddToPendingSequence(context);
                return false;
            }

            if (number != 1 || attempt > 1)
                return true;

            // The messages after this one are still to be replayed
            await context.Consumer.StopAsync(false);
            return false;
        };
        await harness.ConnectAsync();

        for (byte number = 0; number < 4; number++)
        {
            await harness.DeliverAsync(number);
        }

        await AsyncTestingUtil.WaitAsync(() => harness.Behavior.Processed.Count == 4, Timeout);
        await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);
        await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);
        await AsyncTestingUtil.WaitAsync(() => harness.Behavior.Processed.Count == 6, Timeout);
        await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);
        await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);
        await harness.WaitUntilAcknowledgedAsync(4);

        harness.Behavior.Processed.ShouldBe([0, 1, 2, 3, 0, 1, 1, 2, 3]);
        harness.Acknowledged.ShouldBe([0, 1, 2, 3]);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Disposing the harness stops the consumer, which awaits the processing and clears the log callback first")]
    public async Task Read_ShouldReplayMessagesInReceiveOrder_WhenLastOneWasReceivedAfterAnotherWasResolved()
    {
        await using ConsumerHarness harness = new();
        ConcurrentDictionary<int, ConsumedApplicationMessage> messages = new();
        harness.Behavior.OnProcessing = (context, number, attempt) =>
        {
            if (attempt > 0)
                return Task.FromResult(true);

            AddToPendingSequence(context);
            messages[number] = harness.GetConsumedMessage(context.Envelope.BrokerMessageIdentifier);

            return Task.FromResult(false);
        };
        await harness.ConnectAsync();

        for (byte number = 0; number < 3; number++)
        {
            await harness.DeliverAsync(number);
        }

        await AsyncTestingUtil.WaitAsync(() => messages.Count == 3, Timeout);
        harness.TryResolve(messages[0]).ShouldBeTrue();
        await harness.DeliverAsync(3);
        await AsyncTestingUtil.WaitAsync(() => messages.Count == 4, Timeout);

        harness.Rollback(messages[1]);
        await harness.WaitUntilAcknowledgedAsync(4);

        harness.Behavior.Processed.ShouldBe([0, 1, 2, 3, 1, 2, 3]);
        harness.Acknowledged.ShouldBe([0, 1, 2, 3]);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Disposing the harness stops the consumer, which awaits the processing and clears the log callback first")]
    public async Task Read_ShouldNotReplayMessage_WhenRolledBackAgainBeforeReadingIt()
    {
        await using ConsumerHarness harness = new();
        ConcurrentQueue<bool> endingIncarnations = new();
        ConsumedApplicationMessage message = await harness.DeliverTrackedMessageAsync(0);
        harness.Behavior.OnProcessing = (context, _, _) =>
        {
            endingIncarnations.Enqueue(context.Incarnation.IsEnding);
            return Task.FromResult(true);
        };

        // The next incarnation is held after checking whether the reading is stopping
        await AsyncTestingUtil.WaitAsync(() => harness.Logger.Count(ReadingMessage) == 2, Timeout);
        harness.Logger.Count(ReadingMessage).ShouldBe(2);
        using LogGate reading = harness.Logger.HoldNext(ReadingMessage);
        harness.Rollback(message);
        await reading.Reached.WaitAsync(Timeout);

        harness.Rollback(message);
        reading.Release();
        await harness.WaitUntilAcknowledgedAsync(1);

        endingIncarnations.ShouldBe([false]);
        harness.Behavior.Processed.ShouldBe([0, 0]);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Enumerated before the disposal")]
    public async Task Read_ShouldNotProcessMessage_WhenPreviousOneIsRolledBackMeanwhile()
    {
        await using ConsumerHarness harness = new();
        ConsumedApplicationMessage message = await harness.DeliverTrackedMessageAsync(0);
        await AsyncTestingUtil.WaitAsync(() => harness.Logger.Count(ReadingMessage) == 2, Timeout);
        harness.Logger.Count(ReadingMessage).ShouldBe(2);
        Task delivery = Task.CompletedTask;

        harness.ChannelsManager.Rollback(DeliverNextMessageAndGetIdentifiers());

        await delivery;
        await harness.WaitUntilAcknowledgedAsync(2);
        harness.Behavior.Processed.ShouldBe([0, 0, 1]);
        harness.Acknowledged.ShouldBe([0, 1]);

        // Enumerated under the lock: the reader gets the message from the queue and then waits for the rollback
        IEnumerable<IBrokerMessageIdentifier> DeliverNextMessageAndGetIdentifiers()
        {
            delivery = harness.DeliverAsync(1);
            yield return new MqttMessageIdentifier("channels-test", message.Id);
        }
    }

    // The previous ones can still be resolved (e.g. with the previous batch)
    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Disposing the harness stops the consumer, which awaits the processing and clears the log callback first")]
    public async Task Rollback_ShouldRefuseRolledBackAndLaterMessagesOfSameChannelOnly()
    {
        await using ConsumerHarness harness = new(degreeOfParallelism: 2);
        ConcurrentDictionary<int, ConsumedApplicationMessage> messages = new();
        TaskCompletionSource<bool> releaseTasks = harness.CreateGate();
        harness.Behavior.OnProcessing = (context, number, attempt) =>
        {
            if (attempt > 0)
                return Task.FromResult(true);

            AddToPendingSequence(context);
            messages[number] = harness.GetConsumedMessage(context.Envelope.BrokerMessageIdentifier);

            return Task.FromResult(false);
        };
        await harness.ConnectAsync();

        // The channels are filled in turn
        for (byte number = 0; number < 8; number++)
        {
            await harness.DeliverAsync(number);
        }

        await AsyncTestingUtil.WaitAsync(() => messages.Count == 8, Timeout);
        harness.Channels.ForEach(channel => channel.Incarnation.ShouldNotBeNull().RunAsync(() => releaseTasks.Task).FireAndForget());

        harness.Rollback(messages[4], messages[2]);

        messages.OrderBy(pair => pair.Key).Select(pair => harness.TryResolve(pair.Value))
            .ShouldBe([true, true, false, true, false, true, false, true]);
        releaseTasks.TrySetResult(true);
        await harness.WaitUntilAcknowledgedAsync(8);
        harness.Acknowledged.ShouldBe([0, 1, 2, 3, 4, 5, 6, 7]);
        harness.Behavior.Processed.Skip(8).ShouldBe([2, 4, 6]);
    }

    [Fact]
    public async Task Rollback_ShouldKeepReading_WhenMessageIsNotPending()
    {
        await using ConsumerHarness harness = new();
        ConsumerChannel channel = harness.Channels.Single();
        ConsumedApplicationMessage message = await harness.DeliverTrackedMessageAsync(0);
        ChannelIncarnation incarnation = channel.Incarnation.ShouldNotBeNull();
        await harness.Consumer.CommitAsync(new MqttMessageIdentifier("channels-test", message.Id)).AsTask().WaitAsync(Timeout);

        harness.Rollback(message);

        incarnation.IsEnding.ShouldBeFalse();
        await harness.DeliverAsync(1);
        await harness.WaitUntilAcknowledgedAsync(2);
        harness.Acknowledged.ShouldBe([0, 1]);
        harness.Behavior.Processed.ShouldBe([0, 1]);
        channel.Incarnation.ShouldBeSameAs(incarnation);
    }

    [Theory]
    [InlineData("rollback")]
    [InlineData("stop and start")]
    [InlineData("rollback, stop and start")]
    [InlineData("stop, rollback and start")]
    [InlineData("two rollbacks")]
    [InlineData("two stops and starts")]
    public async Task Restart_ShouldStartOneIncarnationOnlyOnceEveryTaskIsCompleted_WhenEnding(string scenario)
    {
        await using ConsumerHarness harness = new();
        ConsumerChannel channel = harness.Channels.Single();
        ConsumedApplicationMessage message = await harness.DeliverTrackedMessageAsync(0);
        ChannelIncarnation incarnation = channel.Incarnation.ShouldNotBeNull();
        TaskCompletionSource<bool> releaseTask = harness.CreateGate();

        // Like the subscriber of a sequence, which the reader doesn't wait for and ignores its cancellation
        incarnation.RunAsync(() => releaseTask.Task).FireAndForget();

        foreach (string step in scenario.Split([", ", " and "], StringSplitOptions.None))
        {
            switch (step)
            {
                case "rollback":
                    harness.Rollback(message);
                    break;
                case "two rollbacks":
                    harness.Rollback(message);
                    harness.Rollback(message);
                    break;
                case "stop":
                    await harness.Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);
                    break;
                case "start":
                    await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);
                    break;
                case "two stops":
                    await harness.Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);
                    await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);
                    await harness.Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);
                    break;
                case "starts":
                    await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);
                    break;
            }
        }

        // The messages are still received meanwhile
        await harness.DeliverAsync(1);
        await ShouldNotBeRestartedAsync(harness, incarnation);
        harness.Behavior.Processed.ShouldBe([0]);

        releaseTask.TrySetResult(true);
        await harness.WaitUntilAcknowledgedAsync(2);

        harness.Behavior.Processed.ShouldBe([0, 0, 1]);
        harness.Acknowledged.ShouldBe([0, 1]);
        harness.Logger.Count(ReaderStartingMessage).ShouldBe(2);
        channel.Incarnation.ShouldNotBeSameAs(incarnation);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Restart_ShouldBeSkippedAndLeftToNextStart_WhenConsumerIsStoppedAfterRollback(bool isRolledBackTwice)
    {
        await using ConsumerHarness harness = new();
        ConsumerChannel channel = harness.Channels.Single();
        ConsumedApplicationMessage message = await harness.DeliverTrackedMessageAsync(0);
        ConsumedApplicationMessage nextMessage = await harness.DeliverTrackedMessageAsync(1, connect: false);
        ChannelIncarnation incarnation = channel.Incarnation.ShouldNotBeNull();
        TaskCompletionSource<bool> releaseTask = harness.CreateGate();
        incarnation.RunAsync(() => releaseTask.Task).FireAndForget();

        if (isRolledBackTwice)
            harness.Rollback(nextMessage);

        harness.Rollback(message);
        await harness.Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);
        releaseTask.TrySetResult(true);
        await harness.Logger.WaitForAsync(record => record.Message.StartsWith(RestartSkippedMessage, StringComparison.Ordinal));

        channel.Incarnation.ShouldBeSameAs(incarnation);
        harness.Behavior.Processed.ShouldBe([0, 1]);

        await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);
        await harness.WaitUntilAcknowledgedAsync(2);
        harness.Behavior.Processed.ShouldBe([0, 1, 0, 1]);
    }

    [Theory]
    [InlineData("open sequence")]
    [InlineData("rolled back by stop")]
    [InlineData("rolled back while stopping")]
    [InlineData("rolled back before previous restart")]
    public async Task Restart_ShouldNotBeReportedAsSkipped_WhenEndedByStop(string scenario)
    {
        await using ConsumerHarness harness = new();
        ConsumerChannel channel = harness.Channels.Single();
        ConsumedApplicationMessage message = await harness.DeliverTrackedMessageAsync(0);

        if (scenario == "rolled back before previous restart")
        {
            harness.Rollback(message);
            await harness.WaitUntilAcknowledgedAsync(1);
        }

        ChannelIncarnation incarnation = channel.Incarnation.ShouldNotBeNull();
        TaskCompletionSource<bool> releaseTask = harness.CreateGate();
        incarnation.RunAsync(() => releaseTask.Task).FireAndForget();

        if (scenario == "rolled back while stopping")
        {
            // A reader that is still processing the message would see the request and end the incarnation by itself
            await AsyncTestingUtil.WaitAsync(() => harness.Logger.Count(ReadingMessage) == 2, Timeout);
            harness.Logger.Count(ReadingMessage).ShouldBe(2);

            // Held once the processing requested the stop (e.g. because it failed), before it ends the incarnation
            using LogGate consumerStop = harness.Logger.HoldNext("Stopping consumer...");
            incarnation.RequestStop();
            await consumerStop.Reached.WaitAsync(Timeout);
            incarnation.IsStopRequested.ShouldBeTrue();
            incarnation.IsEnding.ShouldBeFalse();

            harness.Rollback(message);
            consumerStop.Release();
        }

        await harness.Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);

        if (scenario == "rolled back by stop")
            harness.Rollback(message);

        releaseTask.TrySetResult(true);
        await incarnation.Dead.WaitAsync(Timeout);
        await Task.Delay(50);

        channel.Incarnation.ShouldBeSameAs(incarnation);
        harness.Logger.Count(RestartSkippedMessage).ShouldBe(0);
    }

    // The acknowledgments of the next start are sent together with the last ones, and would be waited for too
    [Fact]
    public async Task StopAsync_ShouldNotWaitForAcknowledgments_WhenAlreadyStopped()
    {
        await using ConsumerHarness harness = new();
        await harness.ConnectAsync();
        TaskCompletionSource<bool> processingStarted = harness.CreateGate();
        TaskCompletionSource<bool> releaseProcessing = harness.CreateGate();
        TaskCompletionSource<bool> releaseAcknowledgment = harness.BlockAcknowledgment(1);

        harness.Behavior.OnProcessing = async (_, _, _) =>
        {
            processingStarted.TrySetResult(true);
            await releaseProcessing.Task;

            return true;
        };

        await harness.DeliverAsync(1);
        await processingStarted.Task.WaitAsync(Timeout);

        await harness.Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);
        Task stopping = harness.Consumer.StopAsync().AsTask();
        stopping.IsCompleted.ShouldBeFalse();

        releaseProcessing.TrySetResult(true);
        await stopping.WaitAsync(Timeout);
        harness.Acknowledged.ShouldBeEmpty();

        releaseAcknowledgment.TrySetResult(true);
        await harness.WaitUntilAcknowledgedAsync(1);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The start is awaited before the harness is disposed")]
    public async Task Restart_ShouldBeLeftToStart_WhenPreviousIncarnationDiesWhileConsumerIsStarting()
    {
        await using ConsumerHarness harness = new();
        await harness.DeliverTrackedMessageAsync(0);
        ChannelIncarnation incarnation = harness.Channels.Single().Incarnation.ShouldNotBeNull();
        TaskCompletionSource<bool> releaseTask = harness.CreateGate();
        incarnation.RunAsync(() => releaseTask.Task).FireAndForget();
        await harness.Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);

        // Held before the consumer is ready to read
        using LogGate consumerStart = harness.Logger.HoldNext("Starting consumer");
        Task starting = Task.Run(() => harness.Consumer.StartAsync().AsTask());
        await consumerStart.Reached.WaitAsync(Timeout);

        releaseTask.TrySetResult(true);
        await incarnation.Dead.WaitAsync(Timeout);
        await ShouldNotBeRestartedAsync(harness, incarnation);

        consumerStart.Release();
        await starting.WaitAsync(Timeout);
        await harness.WaitUntilAcknowledgedAsync(1);
        harness.Behavior.Processed.ShouldBe([0, 0]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Restart_ShouldNotStartAnotherIncarnation_WhenConsumerIsStartedFirst(bool isRolledBack)
    {
        await using ConsumerHarness harness = new();
        ConsumerChannel channel = harness.Channels.Single();
        ConsumedApplicationMessage message = await harness.DeliverTrackedMessageAsync(0);
        using LogGate restart = harness.Logger.HoldNext(RestartPlannedMessage);

        if (isRolledBack)
            harness.Rollback(message);

        await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);
        await restart.Reached.WaitAsync(Timeout);
        await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);
        await harness.WaitUntilAcknowledgedAsync(1);
        ChannelIncarnation incarnation = channel.Incarnation.ShouldNotBeNull();

        // The plan of the first incarnation finds the second one
        restart.Release();
        await harness.DeliverAsync(1);
        await harness.WaitUntilAcknowledgedAsync(2);
        await Task.Delay(50);

        channel.Incarnation.ShouldBeSameAs(incarnation);
        harness.Logger.Count(ReaderStartingMessage).ShouldBe(2);
        harness.Logger.Count(RestartSkippedMessage).ShouldBe(0);
        harness.Behavior.Processed.ShouldBe([0, 0, 1]);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Disposing the harness stops the consumer, which awaits the processing and clears the log callback first")]
    public async Task Restart_ShouldNotBeExecutedAsPartOfCallingIncarnation()
    {
        await using ConsumerHarness harness = new();
        ConsumerChannel channel = harness.Channels.Single();
        ConsumedApplicationMessage message = await harness.DeliverTrackedMessageAsync(0);
        TaskCompletionSource<ChannelIncarnation?> restart = new(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Logger.OnLog = record =>
        {
            if (record.Message.StartsWith(RestartPlannedMessage, StringComparison.Ordinal))
                restart.TrySetResult(ChannelIncarnation.Current);
        };

        await channel.Incarnation.ShouldNotBeNull().RunAsync(() =>
        {
            harness.Rollback(message);

            return Task.CompletedTask;
        }).WaitAsync(Timeout);

        (await restart.Task.WaitAsync(Timeout)).ShouldBeNull();
        await harness.WaitUntilAcknowledgedAsync(1);
    }

    [Fact]
    public async Task Restart_ShouldBeSkipped_WhenReconnectIsRequestedWhileEnding()
    {
        await using ConsumerHarness harness = new();
        ConsumerChannel channel = harness.Channels.Single();
        ConsumedApplicationMessage message = await harness.DeliverTrackedMessageAsync(0);
        ChannelIncarnation incarnation = channel.Incarnation.ShouldNotBeNull();
        TaskCompletionSource<bool> releaseTask = harness.CreateGate();
        incarnation.RunAsync(() => releaseTask.Task).FireAndForget();

        // The requested reconnection is held before it stops the consumer
        using LogGate consumerStop = harness.Logger.HoldNext("Stopping consumer...");
        harness.Rollback(message);
        incarnation.RequestReconnect();
        releaseTask.TrySetResult(true);
        await harness.Logger.WaitForAsync(record => record.Message.StartsWith(RestartSkippedMessage, StringComparison.Ordinal));

        channel.Incarnation.ShouldBeSameAs(incarnation);
        harness.Behavior.Processed.ShouldBe([0]);

        consumerStop.Release();
        await harness.Reconnected.Task.WaitAsync(Timeout);
        await harness.DeliverAsync(1);
        await harness.WaitUntilAcknowledgedAsync(1);
        harness.Behavior.Processed.ShouldBe([0, 1]);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Disposing the harness stops the consumer, which awaits the processing and clears the log callback first")]
    public async Task Restart_ShouldLogErrorAndReconnectOnlyOnceProcessingIsCompleted_WhenItFails()
    {
        await using ConsumerHarness harness = new();
        ConsumerChannel channel = harness.Channels.Single();
        InvalidOperationException failure = new("The logger failed.");
        ConsumedApplicationMessage message = await harness.DeliverTrackedMessageAsync(0);
        ChannelIncarnation incarnation = channel.Incarnation.ShouldNotBeNull();
        TaskCompletionSource<bool> releaseTask = harness.CreateGate();
        TaskCompletionSource<bool> restartFailed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        incarnation.RunAsync(() => releaseTask.Task).FireAndForget();
        harness.Logger.OnLog = record =>
        {
            if (!record.Message.StartsWith(RestartPlannedMessage, StringComparison.Ordinal))
                return;

            harness.Logger.OnLog = null;
            restartFailed.TrySetResult(true);

            throw failure;
        };

        harness.Rollback(message);
        await restartFailed.Task.WaitAsync(Timeout);
        await ShouldNotBeRestartedAsync(harness, incarnation);
        harness.Logger.Count(IntegrationLogEvents.ConsumerStartError.EventId.Id).ShouldBe(0);

        releaseTask.TrySetResult(true);
        LogRecord startError = await harness.Logger.WaitForAsync(record => record.EventId == IntegrationLogEvents.ConsumerStartError.EventId.Id);
        await harness.Reconnected.Task.WaitAsync(Timeout);

        startError.Level.ShouldBe(LogLevel.Error);
        startError.Exception.ShouldBeSameAs(failure);
        harness.Connections.ShouldBe(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Disposing the harness stops the consumer, which awaits the processing and clears the log callback first")]
    public async Task Restart_ShouldNotReconnect_WhenItFailsAfterConsumerWasStopped(bool isRestarted)
    {
        await using ConsumerHarness harness = new();
        ConsumedApplicationMessage message = await harness.DeliverTrackedMessageAsync(0);
        using ManualResetEventSlim releaseRestart = new();
        TaskCompletionSource<bool> restartHeld = new(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Logger.OnLog = record =>
        {
            if (!record.Message.StartsWith(RestartPlannedMessage, StringComparison.Ordinal))
                return;

            harness.Logger.OnLog = null;
            restartHeld.TrySetResult(true);
            releaseRestart.Wait(Timeout);

            throw new InvalidOperationException("The logger failed.");
        };

        harness.Rollback(message);
        await restartHeld.Task.WaitAsync(Timeout);
        await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);

        if (isRestarted)
        {
            await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);
            await harness.WaitUntilAcknowledgedAsync(1);
        }

        releaseRestart.Set();
        await Task.Delay(100);

        harness.Logger.Count(IntegrationLogEvents.ConsumerStartError.EventId.Id).ShouldBe(0);
        harness.Connections.ShouldBe(1);
        harness.Client.Status.ShouldBe(ClientStatus.Initialized);
        harness.Behavior.Processed.ShouldBe(isRestarted ? [0, 0] : [0]);
    }

    [Fact]
    public async Task StartReading_ShouldStartEachChannelOnlyOncePreviousIncarnationIsDead()
    {
        await using ConsumerHarness harness = new(degreeOfParallelism: 2);
        await harness.ConnectAsync();
        ChannelIncarnation[] incarnations = [.. harness.Channels.Select(channel => channel.Incarnation.ShouldNotBeNull())];
        TaskCompletionSource<bool> releaseTask = harness.CreateGate();
        incarnations[0].RunAsync(() => releaseTask.Task).FireAndForget();
        await harness.Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);
        harness.ChannelsManager.Stopping.IsCompleted.ShouldBeFalse();
        await incarnations[1].Dead.WaitAsync(Timeout);

        await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);

        harness.Channels[0].Incarnation.ShouldBeSameAs(incarnations[0]);
        harness.Channels[1].Incarnation.ShouldNotBeSameAs(incarnations[1]);
        await harness.DeliverAsync(0);
        await harness.DeliverAsync(1);
        await harness.Behavior.WaitUntilProcessedAsync(1);
        harness.Behavior.Processed.ShouldBe([1]);

        releaseTask.TrySetResult(true);
        await harness.WaitUntilAcknowledgedAsync(2);
        harness.Behavior.Processed.ShouldBe([1, 0]);
        await harness.ChannelsManager.Stopping.WaitAsync(Timeout);
    }

    [Fact]
    public async Task StartReading_ShouldNotRestartChannel_WhenAlreadyReading()
    {
        await using ConsumerHarness harness = new();
        await harness.ConnectAsync();
        ChannelIncarnation incarnation = harness.Channels.Single().Incarnation.ShouldNotBeNull();

        harness.ChannelsManager.StartReading();

        harness.Channels.Single().Incarnation.ShouldBeSameAs(incarnation);
        incarnation.IsEnding.ShouldBeFalse();
    }

    [Theory]
    [InlineData("before stopping")]
    [InlineData("while ending")]
    [InlineData("once dead")]
    [InlineData("once opened")]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The calls complete before the disposal")]
    public async Task OpenSession_ShouldStartReadingWithNewMessagesOnly_WhenPreviousSessionEnded(string startedWhen)
    {
        await using ConsumerHarness harness = new();
        ConsumerChannel channel = harness.Channels.Single();
        ConsumedApplicationMessage message = await harness.DeliverTrackedMessageAsync(0);
        ChannelIncarnation incarnation = channel.Incarnation.ShouldNotBeNull();
        TaskCompletionSource<bool> releaseTask = harness.CreateGate();
        incarnation.RunAsync(() => releaseTask.Task).FireAndForget();
        bool isDiscarded = false;

        ConsumerSession session = harness.ChannelsManager.EndSession(1).ShouldNotBeNull();
        session.ProcessingToken.IsCancellationRequested.ShouldBeTrue();

        if (startedWhen == "before stopping")
            await RestartAsync();

        if (startedWhen == "while ending")
        {
            harness.ChannelsManager.StopReading();
            await RestartAsync();
        }

        session.Processing.IsCompleted.ShouldBeFalse();
        releaseTask.TrySetResult(true);
        await session.Processing.WaitAsync(Timeout);

        if (startedWhen == "once dead")
            await RestartAsync();

        // Give the restart the time to run: nothing is started until the next session is opened
        await ShouldNotBeRestartedAsync(harness, incarnation);
        harness.IsPending(message).ShouldBeTrue();
        await harness.ChannelsManager.DiscardSessionAsync(session, () => isDiscarded = true).WaitAsync(Timeout);
        isDiscarded.ShouldBeTrue();
        harness.IsPending(message).ShouldBeFalse();
        await ShouldNotBeRestartedAsync(harness, incarnation);

        // The messages received late from the lost connection are dropped, without waiting for room in the buffer
        await harness.DeliverMoreThanBufferedAsync();

        channel.Incarnation.ShouldBeSameAs(incarnation);
        harness.ChannelsManager.OpenSession(2);

        if (startedWhen == "once opened")
            await RestartAsync();

        await harness.DeliverAsync(2);
        await harness.WaitUntilAcknowledgedAsync(1);
        harness.Acknowledged.ShouldBe([2]);
        harness.Behavior.Processed.ShouldBe([0, 2]);
        harness.Logger.Count(ReaderStartingMessage).ShouldBe(2);

        async Task RestartAsync()
        {
            await harness.Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);
            await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);
        }
    }

    [Fact]
    public async Task OpenSession_ShouldKeepReading_WhenPreviousAttemptToConnectFailed()
    {
        await using ConsumerHarness harness = new();
        await harness.ConnectAsync();
        ChannelIncarnation incarnation = harness.Channels.Single().Incarnation.ShouldNotBeNull();

        harness.ChannelsManager.OpenSession(2);

        await ShouldNotBeRestartedAsync(harness, incarnation);
        await harness.DeliverAsync(0);
        await harness.WaitUntilAcknowledgedAsync(1);
        harness.ChannelsManager.EndSession(1).ShouldBeNull();
        harness.ChannelsManager.EndSession(2).ShouldNotBeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EndSession_ShouldReturnNull_WhenAnotherSessionWasOpenedMeanwhile(bool isMessageReceived)
    {
        await using ConsumerHarness harness = new();
        await harness.ConnectAsync();
        await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);
        await harness.ChannelsManager.CloseSessionAsync(() => { }).WaitAsync(Timeout);
        harness.ChannelsManager.OpenSession(2);
        await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);

        if (isMessageReceived)
            await harness.DeliverTrackedMessageAsync(0, false);

        harness.ChannelsManager.EndSession(1).ShouldBeNull();

        await harness.DeliverAsync(1);
        await harness.Behavior.WaitUntilProcessedAsync(1);
        harness.Channels.Single().IsEnding.ShouldBeFalse();
    }

    [Fact]
    public async Task EndSession_ShouldReturnNull_WhenNoSessionWasOpened()
    {
        await using ConsumerHarness harness = new();

        harness.ChannelsManager.EndSession(1).ShouldBeNull();
    }

    [Fact]
    public async Task EndSession_ShouldReturnSessionAgain_WhenAlreadyEnded()
    {
        await using ConsumerHarness harness = new();
        await harness.ConnectAsync();

        ConsumerSession session = harness.ChannelsManager.EndSession(1).ShouldNotBeNull();
        CancellationToken processingToken = session.ProcessingToken;

        // It ended already when an acknowledgment failed, and must still be discarded
        harness.ChannelsManager.EndSession(1).ShouldBeSameAs(session);
        session.ProcessingToken.ShouldBe(processingToken);
    }

    [Fact]
    public async Task ConnectionLost_ShouldBeIgnored_WhenClientWasConnectedAgainMeanwhile()
    {
        await using ConsumerHarness harness = new();
        await harness.ConnectAsync();
        await harness.Client.DisconnectAsync().AsTask().WaitAsync(Timeout);
        await harness.ConnectAsync();

        await harness.Client.ConnectionLost.InvokeAsync(1).AsTask().WaitAsync(Timeout);

        harness.Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Connected);
        await harness.DeliverAsync(1);
        await harness.WaitUntilAcknowledgedAsync(1);
    }

    [Fact]
    public async Task DiscardSessionAsync_ShouldKeepMessages_WhenNextSessionIsOpen()
    {
        await using ConsumerHarness harness = new();
        await harness.ConnectAsync();
        ConsumerSession session = harness.ChannelsManager.EndSession(1).ShouldNotBeNull();
        await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);
        harness.ChannelsManager.OpenSession(2);
        await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);
        ConsumedApplicationMessage message = await harness.DeliverTrackedMessageAsync(0, false);

        // The loss of the first connection is handled late
        await harness.ChannelsManager
            .DiscardSessionAsync(session, () => throw new InvalidOperationException("Not expected."))
            .WaitAsync(Timeout);

        harness.IsPending(message).ShouldBeTrue();
        harness.Channels.Single().IsEnding.ShouldBeFalse();
    }

    // The consumer is stopped, so nothing is being processed in the next session
    [Fact]
    public async Task DiscardSessionAsync_ShouldKeepMessagesOfNextSession_WhenConsumerIsStopped()
    {
        await using ConsumerHarness harness = new();
        await harness.DeliverTrackedMessageAsync(0);
        TaskCompletionSource<bool> releaseTask = harness.CreateGate();
        harness.Channels.Single().Incarnation.ShouldNotBeNull().RunAsync(() => releaseTask.Task).FireAndForget();
        ConsumerSession session = harness.ChannelsManager.EndSession(1).ShouldNotBeNull();
        bool isDiscarded = false;
        Task discarding = harness.ChannelsManager.DiscardSessionAsync(session, () => isDiscarded = true);
        await harness.Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);

        harness.ChannelsManager.OpenSession(2);
        await harness.DeliverAsync(5);
        releaseTask.TrySetResult(true);
        await discarding.WaitAsync(Timeout);

        isDiscarded.ShouldBeFalse();
        await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);
        await harness.Behavior.WaitUntilProcessedAsync(5);
    }

    [Fact]
    public async Task CloseSessionAsync_ShouldDiscardMessagesAndIgnoreTheOnesReceivedLater()
    {
        await using ConsumerHarness harness = new();
        ConsumedApplicationMessage message = await harness.DeliverTrackedMessageAsync(0);
        await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);
        bool isDiscarded = false;

        await harness.ChannelsManager.CloseSessionAsync(() => isDiscarded = true).WaitAsync(Timeout);

        isDiscarded.ShouldBeTrue();
        harness.IsPending(message).ShouldBeFalse();
        await harness.DeliverMoreThanBufferedAsync();
        harness.Received.Skip(1).ShouldAllBe(eventArgs => eventArgs.ProcessingFailed && !eventArgs.AutoAcknowledge);
        await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);
        harness.Channels.Single().IsEnding.ShouldBeTrue();

        harness.ChannelsManager.OpenSession(2);
        await harness.DeliverAsync(2);
        await harness.WaitUntilAcknowledgedAsync(1);
        harness.Behavior.Processed.ShouldBe([0, 2]);
    }

    [Fact]
    public async Task CloseSessionAsync_ShouldWaitForAcknowledgmentBeingSentAndSendNoOther()
    {
        await using ConsumerHarness harness = new();
        TaskCompletionSource<bool> releaseAcknowledgment = harness.BlockAcknowledgment(0);
        await harness.ConnectAsync();
        await harness.DeliverAsync(0);
        await harness.DeliverAsync(1);
        await harness.Behavior.WaitUntilProcessedAsync(1);
        await AsyncTestingUtil.WaitAsync(() => harness.PendingMessagesCount == 0, Timeout);

        Task closing = harness.ChannelsManager.CloseSessionAsync(() => { });
        await Task.Delay(50);
        closing.IsCompleted.ShouldBeFalse();

        releaseAcknowledgment.TrySetResult(true);
        await closing.WaitAsync(Timeout);

        harness.Acknowledged.ShouldBe([0]);
    }

    // The client can be disconnected while its consumer is being disposed
    [Fact]
    public async Task CloseSessionAsync_ShouldNeitherWaitForProcessingNorDiscardItsMessages()
    {
        await using ConsumerHarness harness = new();
        ConsumedApplicationMessage message = await harness.DeliverTrackedMessageAsync(0);
        TaskCompletionSource<bool> releaseTask = harness.CreateGate();
        ChannelIncarnation incarnation = harness.Channels.Single().Incarnation.ShouldNotBeNull();
        incarnation.RunAsync(() => releaseTask.Task).FireAndForget();
        bool isDiscarded = false;

        await harness.ChannelsManager.CloseSessionAsync(() => isDiscarded = true).WaitAsync(Timeout);

        incarnation.Dead.IsCompleted.ShouldBeFalse();
        isDiscarded.ShouldBeFalse();
        harness.IsPending(message).ShouldBeTrue();
        releaseTask.TrySetResult(true);
    }

    // The session ended before the processing (e.g. because an acknowledgment failed), and the client disconnects as soon as the consumer
    // stopped. Repeated because the tasks that wait for the same processing complete in any order.
    [Fact]
    public async Task CloseSessionAsync_ShouldDiscardMessages_WhenSessionEndedBeforeConsumerStopped()
    {
        for (int i = 0; i < 100; i++)
        {
            await using ConsumerHarness harness = new(degreeOfParallelism: 3);
            ConsumedApplicationMessage message = await harness.DeliverTrackedMessageAsync(0);
            TaskCompletionSource<bool> releaseTask = harness.CreateGate();
            harness.Channels.ForEach(channel => channel.Incarnation.ShouldNotBeNull().RunAsync(() => releaseTask.Task).FireAndForget());
            harness.ChannelsManager.EndSession(1).ShouldNotBeNull();
            harness.ChannelsManager.StopReading();
            bool isDiscarded = false;

            releaseTask.TrySetResult(true);
            await harness.ChannelsManager.Stopping.WaitAsync(Timeout);
            await harness.ChannelsManager.CloseSessionAsync(() => isDiscarded = true).WaitAsync(Timeout);

            isDiscarded.ShouldBeTrue();
            harness.IsPending(message).ShouldBeFalse();
        }
    }

    [Fact]
    public async Task CloseSessionAsync_ShouldDoNothing_WhenNoSessionWasOpened()
    {
        await using ConsumerHarness harness = new();
        bool isDiscarded = false;

        await harness.ChannelsManager.CloseSessionAsync(() => isDiscarded = true).WaitAsync(Timeout);

        isDiscarded.ShouldBeFalse();
    }

    [Fact]
    public async Task Resolve_ShouldAcknowledgeInReceiveOrderAcrossChannelsWithoutDelayingProcessing()
    {
        await using ConsumerHarness harness = new(degreeOfParallelism: 3);
        TaskCompletionSource<bool> releaseFirst = harness.CreateGate();
        harness.Behavior.OnProcessing = async (_, number, _) =>
        {
            if (number == 0)
                await releaseFirst.Task.WaitAsync(Timeout);

            return true;
        };
        await harness.ConnectAsync();

        // The channels are filled in turn: the slow message keeps only the first one busy
        for (byte number = 0; number < 6; number++)
        {
            await harness.DeliverAsync(number);
        }

        await AsyncTestingUtil.WaitAsync(() => harness.Behavior.Processed.Count == 5, Timeout);
        harness.Behavior.Processed.Order().ShouldBe([0, 1, 2, 4, 5]);
        await Task.Delay(50);
        harness.Acknowledged.ShouldBeEmpty();

        releaseFirst.TrySetResult(true);
        await harness.WaitUntilAcknowledgedAsync(6);

        harness.Acknowledged.ShouldBe([0, 1, 2, 3, 4, 5]);
    }

    [Fact]
    public async Task Resolve_ShouldHoldBackNextAcknowledgmentsUntilReplayIsResolved_WhenMessageIsRolledBack()
    {
        await using ConsumerHarness harness = new(degreeOfParallelism: 2);
        TaskCompletionSource<bool> releaseReplay = harness.CreateGate();
        harness.Behavior.OnProcessing = async (context, number, attempt) =>
        {
            if (number != 0)
                return true;

            if (attempt > 0)
            {
                await releaseReplay.Task.WaitAsync(Timeout);
                return true;
            }

            await context.Consumer.RollbackAsync(context.Envelope.BrokerMessageIdentifier);
            return false;
        };
        await harness.ConnectAsync();
        await harness.DeliverAsync(0);
        await harness.DeliverAsync(1);
        await AsyncTestingUtil.WaitAsync(() => harness.Behavior.Processed.Count == 3, Timeout);
        await Task.Delay(50);

        harness.Behavior.Processed.Order().ShouldBe([0, 0, 1]);
        harness.Acknowledged.ShouldBeEmpty();

        releaseReplay.TrySetResult(true);
        await harness.WaitUntilAcknowledgedAsync(2);
        harness.Acknowledged.ShouldBe([0, 1]);
    }

    // E.g. a batch whose first message is rolled back with the one of another endpoint
    [Fact]
    public async Task TryResolve_ShouldRefuseAllMessages_WhenAnyIsReplayed()
    {
        await using ConsumerHarness harness = new();
        ConsumedApplicationMessage message0 = await harness.DeliverTrackedMessageAsync(0);
        ConsumedApplicationMessage message1 = await harness.DeliverTrackedMessageAsync(1, false);
        TaskCompletionSource<bool> releaseTask = harness.CreateGate();
        harness.Channels.Single().Incarnation.ShouldNotBeNull().RunAsync(() => releaseTask.Task).FireAndForget();

        harness.Rollback(message1);

        harness.TryResolve(message0, message1).ShouldBeFalse();
        harness.IsPending(message0).ShouldBeTrue();
        await Task.Delay(50);
        harness.Acknowledged.ShouldBeEmpty();

        // The previous one can still be resolved
        harness.TryResolve(message0).ShouldBeTrue();
        await harness.WaitUntilAcknowledgedAsync(1);
        releaseTask.TrySetResult(true);
        await harness.WaitUntilAcknowledgedAsync(2);
        harness.Acknowledged.ShouldBe([0, 1]);
        harness.Behavior.Processed.ShouldBe([0, 1, 1]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TryResolve_ShouldForgetFailedAttempts_UnlessMessageIsReplayed(bool isReplayed)
    {
        await using ConsumerHarness harness = new();
        ConsumedApplicationMessage message = await harness.DeliverTrackedMessageAsync(0);
        TaskCompletionSource<bool> releaseTask = harness.CreateGate();
        harness.Channels.Single().Incarnation.ShouldNotBeNull().RunAsync(() => releaseTask.Task).FireAndForget();
        IInboundEnvelope envelope = Substitute.For<IInboundEnvelope>();
        envelope.BrokerMessageIdentifier.Returns(new MqttMessageIdentifier("channels-test", message.Id));
        envelope.Headers.Returns([]);
        harness.Consumer.IncrementFailedAttempts(envelope).ShouldBe(1);

        if (isReplayed)
            harness.Rollback(message);

        harness.TryResolve(message).ShouldBe(!isReplayed);

        harness.Consumer.IncrementFailedAttempts(envelope).ShouldBe(isReplayed ? 2 : 1);
    }

    // They are delivered again, but the processing that is still running completed them
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TryResolve_ShouldReturnTrueWithoutAcknowledging_WhenSessionEnded(bool isDiscarded)
    {
        await using ConsumerHarness harness = new();
        ConsumedApplicationMessage message = await harness.DeliverTrackedMessageAsync(0);
        ConsumerSession session = harness.ChannelsManager.EndSession(1).ShouldNotBeNull();

        if (isDiscarded)
            await harness.ChannelsManager.DiscardSessionAsync(session, () => { }).WaitAsync(Timeout);

        harness.TryResolve(message).ShouldBeTrue();

        await Task.Delay(50);
        harness.IsPending(message).ShouldBeFalse();
        harness.Acknowledged.ShouldBeEmpty();
    }

    [Fact]
    public async Task Resolve_ShouldNotHoldBackQoS0Messages()
    {
        await using ConsumerHarness harness = new(qualityOfServiceLevel: MqttQualityOfServiceLevel.AtMostOnce);
        ConsumedApplicationMessage message = await harness.DeliverTrackedMessageAsync(0);

        // The native client is notified as soon as each message is handled
        await harness.DeliverAsync(1);
        await harness.WaitUntilAcknowledgedAsync(1);
        harness.TryResolve(message).ShouldBeTrue();
        await harness.WaitUntilAcknowledgedAsync(2);

        harness.Acknowledged.ShouldBe([1, 0]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnMessageReceived_ShouldIgnoreMessageSentAgain_WhenNotAcknowledgedYet(bool isResolved)
    {
        await using ConsumerHarness harness = new();

        // Holds back the acknowledgment of the next message
        ConsumedApplicationMessage firstMessage = await harness.DeliverTrackedMessageAsync(0);
        ConsumedApplicationMessage message = await harness.DeliverTrackedMessageAsync(1, false);

        if (isResolved)
            harness.TryResolve(message).ShouldBeTrue();

        await harness.DeliverAsync(1, new Dictionary<string, string>(), message.PacketIdentifier, true);
        MqttApplicationMessageReceivedEventArgs resentEventArgs = harness.Received.Last();
        resentEventArgs.AutoAcknowledge.ShouldBeFalse();
        resentEventArgs.ProcessingFailed.ShouldBeFalse();

        if (!isResolved)
            harness.TryResolve(message).ShouldBeTrue();

        harness.TryResolve(firstMessage).ShouldBeTrue();
        await harness.DeliverAsync(2);
        await harness.WaitUntilAcknowledgedAsync(3);
        harness.Behavior.Processed.ShouldBe([0, 1, 2]);
        harness.Acknowledged.ShouldBe([0, 1, 2]);
    }

    [Fact]
    public async Task OnMessageReceived_ShouldProcessMessageAsNewAndNotAcknowledgeOlderOne_WhenPacketIdentifierIsReused()
    {
        await using ConsumerHarness harness = new();
        ConsumedApplicationMessage olderMessage = await harness.DeliverTrackedMessageAsync(0);

        await harness.DeliverAsync(1, new Dictionary<string, string>(), olderMessage.PacketIdentifier);
        await harness.WaitUntilAcknowledgedAsync(1);
        harness.TryResolve(olderMessage).ShouldBeTrue();
        await Task.Delay(50);

        harness.Behavior.Processed.ShouldBe([0, 1]);
        harness.Acknowledged.ShouldBe([1]);
    }

    [Fact]
    public async Task Read_ShouldDisconnectWithoutAcknowledging_WhenProcessingFails()
    {
        await using ConsumerHarness harness = new();
        harness.Behavior.OnProcessing = (_, number, _) =>
            number == 1 ? throw new InvalidOperationException("Not handled by any policy.") : Task.FromResult(true);
        await harness.ConnectAsync();

        await harness.DeliverAsync(1);
        await harness.DeliverAsync(2);
        await AsyncTestingUtil.WaitAsync(() => harness.Client.Status == ClientStatus.Disconnected, Timeout);

        harness.Client.Status.ShouldBe(ClientStatus.Disconnected);
        harness.Behavior.Processed.ShouldBe([1]);
        harness.Acknowledged.ShouldBeEmpty();
    }

    // E.g. a custom behavior that doesn't pass on some of the messages
    [Fact]
    public async Task Read_ShouldSkipMessage_WhenDroppedByBehavior()
    {
        await using ConsumerHarness harness = new();
        string messageId = "";
        harness.Behavior.OnProcessing = (context, number, _) =>
        {
            if (number == 0)
                messageId = context.Envelope.BrokerMessageIdentifier.ToLogString();

            return Task.FromResult(number != 0);
        };
        await harness.ConnectAsync();

        await harness.DeliverAsync(0);
        await harness.DeliverAsync(1);
        await harness.WaitUntilAcknowledgedAsync(2);

        harness.Acknowledged.ShouldBe([0, 1]);
        harness.Logger.GetMessages(IntegrationLogEvents.DroppedMessageSkipped.EventId.Id).ShouldHaveSingleItem().ShouldContain(messageId);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Disposing the harness stops the consumer, which awaits the processing")]
    public async Task Read_ShouldReplayMessageInsteadOfSkippingIt_WhenProcessingIsInterruptedByStop()
    {
        await using ConsumerHarness harness = new();
        TaskCompletionSource<bool> stopped = harness.CreateGate();
        harness.Behavior.OnProcessing = async (context, _, attempt) =>
        {
            if (attempt > 0)
                return true;

            await context.Consumer.StopAsync(false);
            stopped.TrySetResult(true);

            return false;
        };
        await harness.ConnectAsync();
        await harness.DeliverAsync(0);
        await stopped.Task.WaitAsync(Timeout);
        await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);

        harness.Acknowledged.ShouldBeEmpty();
        harness.Logger.Count(IntegrationLogEvents.DroppedMessageSkipped.EventId.Id).ShouldBe(0);

        await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);
        await harness.WaitUntilAcknowledgedAsync(1);
        harness.Behavior.Processed.ShouldBe([0, 0]);
    }

    // The processing that is still running commits it, e.g. a batch
    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Awaited by the consumer, which the harness stops when it's disposed")]
    public async Task StartReading_ShouldNotReplayMessage_WhenResolvedAfterConsumerWasStopped()
    {
        await using ConsumerHarness harness = new();
        ConsumedApplicationMessage message = await harness.DeliverTrackedMessageAsync(0);
        TaskCompletionSource<bool> releaseTask = harness.CreateGate();
        harness.Channels.Single().Incarnation.ShouldNotBeNull().RunAsync(async () =>
        {
            await releaseTask.Task;
            harness.TryResolve(message).ShouldBeTrue();
        }).FireAndForget();

        await harness.Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);
        await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);
        await harness.DeliverAsync(1);
        releaseTask.TrySetResult(true);
        await harness.WaitUntilAcknowledgedAsync(2);

        harness.Acknowledged.ShouldBe([0, 1]);
        harness.Behavior.Processed.ShouldBe([0, 1]);
    }

    [Fact]
    public async Task OnMessageReceived_ShouldRefuseMessage_WhenAcknowledgmentFailedAndConnectionIsNotClosedYet()
    {
        await using ConsumerHarness harness = new();
        harness.FailAcknowledgment(0, new InvalidOperationException("Broken pipe."));
        using LogGate failure = harness.Logger.HoldNext("Failed to acknowledge");
        await harness.ConnectAsync();
        await harness.DeliverAsync(0);
        await failure.Reached.WaitAsync(Timeout);

        harness.Client.IsConnected.ShouldBeTrue();
        await harness.DeliverAsync(1);
        harness.Received.Last().ProcessingFailed.ShouldBeTrue();

        failure.Release();
        await harness.Reconnected.Task.WaitAsync(Timeout);
        await harness.DeliverAsync(2);
        await harness.WaitUntilAcknowledgedAsync(1);

        harness.Behavior.Processed.ShouldBe([0, 2]);
        harness.Acknowledged.ShouldBe([2]);
    }

    [Fact]
    public async Task ConnectionLost_ShouldNotLogFailedAcknowledgment_WhenSessionEndedAlready()
    {
        await using ConsumerHarness harness = new();
        TaskCompletionSource<bool> releaseAcknowledgment = harness.BlockAcknowledgment(0);
        harness.FailAcknowledgment(0, new InvalidOperationException("Failed because of the lost connection."));
        await harness.ConnectAsync();
        await harness.DeliverAsync(0);
        await harness.Behavior.WaitUntilProcessedAsync(0);

        harness.LoseConnection();
        await AsyncTestingUtil.WaitAsync(() => harness.Channels.Single().IsEnding, Timeout);
        releaseAcknowledgment.TrySetResult(true);
        await harness.Reconnected.Task.WaitAsync(Timeout);

        harness.Logger.Count("Failed to acknowledge").ShouldBe(0);
        harness.Connections.ShouldBe(2);
    }

    // The loss of the connection is logged anyway
    [Fact]
    public async Task ConnectionLost_ShouldNotLogFailedAcknowledgment_WhenClientIsNotConnected()
    {
        await using ConsumerHarness harness = new();
        harness.FailAcknowledgment(0, new MqttClientNotConnectedException());
        await harness.ConnectAsync();
        await harness.DeliverAsync(0);
        await AsyncTestingUtil.WaitAsync(() => harness.Channels.Single().IsEnding, Timeout);
        await harness.DeliverAsync(1);

        harness.Received.Last().ProcessingFailed.ShouldBeTrue();
        await harness.Reconnected.Task.WaitAsync(Timeout);
        harness.Logger.Count("Failed to acknowledge").ShouldBe(0);
        harness.Connections.ShouldBe(2);
    }

    [Fact]
    public async Task ConnectionLost_ShouldForgetUnresolvedMessages()
    {
        await using ConsumerHarness harness = new();
        await harness.DeliverTrackedMessageAsync(0);
        harness.PendingMessagesCount.ShouldBe(1);

        harness.LoseConnection();
        await harness.Reconnected.Task.WaitAsync(Timeout);

        harness.PendingMessagesCount.ShouldBe(0);
    }

    [Fact]
    public async Task ConnectionLost_ShouldSendNoOtherAcknowledgmentOfPreviousSession()
    {
        await using ConsumerHarness harness = new();
        TaskCompletionSource<bool> releaseAcknowledgment = harness.BlockAcknowledgment(0);
        await harness.ConnectAsync();
        await harness.DeliverAsync(0);
        await harness.DeliverAsync(1);
        await AsyncTestingUtil.WaitAsync(
            () => harness.Behavior.Processed.Count == 2 && harness.PendingMessagesCount == 0,
            Timeout);

        // The client connects again only once the acknowledgment being sent is completed
        harness.LoseConnection();
        await AsyncTestingUtil.WaitAsync(() => harness.Channels.Single().IsEnding, Timeout);
        await Task.Delay(700);
        harness.Connections.ShouldBe(1);

        releaseAcknowledgment.TrySetResult(true);
        await harness.Reconnected.Task.WaitAsync(Timeout);
        await harness.DeliverAsync(2);
        await harness.WaitUntilAcknowledgedAsync(2);

        harness.Acknowledged.ShouldBe([0, 2]);
    }

    // The first channel could be started right away, since only the other one is still processing
    [Fact]
    public async Task ConnectionLost_ShouldNotReplayMessagesOfEndedSession_WhenConsumerIsStartedMeanwhile()
    {
        await using ConsumerHarness harness = new(degreeOfParallelism: 2);
        await harness.DeliverTrackedMessageAsync(0);
        TaskCompletionSource<bool> releaseTask = harness.CreateGate();
        harness.Channels[1].Incarnation.ShouldNotBeNull().RunAsync(() => releaseTask.Task).FireAndForget();

        harness.LoseConnection();
        await AsyncTestingUtil.WaitAsync(() => harness.Channels.All(channel => channel.IsEnding), Timeout);
        await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);

        // Leaves a channel started too early the time to run
        await Task.Delay(100);
        harness.Behavior.Processed.ShouldBe([0]);

        releaseTask.TrySetResult(true);
        await harness.Reconnected.Task.WaitAsync(Timeout);
        await harness.DeliverAsync(1);
        await harness.WaitUntilAcknowledgedAsync(1);
        await harness.DeliverAsync(2);
        await harness.WaitUntilAcknowledgedAsync(2);
        harness.Behavior.Processed.ShouldBe([0, 1, 2]);
    }

    // The connection is lost while a handler of the disconnection is still running
    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The client is disconnected before the harness is disposed")]
    public async Task DisconnectAsync_ShouldReleaseReceivedMessagesWithoutConnectingAgain_WhenConnectionIsLostMeanwhile()
    {
        await using ConsumerHarness harness = new();
        TaskCompletionSource<bool> releaseDisconnection = harness.CreateGate();
        harness.Client.Disconnecting.AddHandler(async _ => await releaseDisconnection.Task);
        await harness.ConnectAsync();

        Task disconnecting = harness.Client.DisconnectAsync().AsTask();
        harness.Client.Status.ShouldBe(ClientStatus.Disconnecting);
        harness.LoseConnection();

        // More than the buffer can hold, and nobody reads them anymore
        Task receiving = Task.WhenAll(Enumerable.Range(0, 4).Select(number => harness.DeliverAsync((byte)number)));
        receiving.IsCompleted.ShouldBeFalse();
        harness.PendingReceive = receiving;

        // Longer than the interval of the connection checks
        await Task.Delay(700);
        harness.Connections.ShouldBe(1);

        releaseDisconnection.SetResult(true);
        await disconnecting.WaitAsync(Timeout);
        await receiving.WaitAsync(Timeout);
        harness.Behavior.Processed.ShouldBeEmpty();

        await harness.ConnectAsync();
        await harness.DeliverAsync(4);
        await harness.WaitUntilAcknowledgedAsync(1);
        harness.Behavior.Processed.ShouldBe([4]);
    }

    // The client stays connected and can be used by the producers
    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Enumerated right away")]
    public async Task Dispose_ShouldReleaseReceivedMessages_WhenClientIsConnected()
    {
        await using ConsumerHarness harness = new();
        await harness.ConnectAsync();
        await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);
        Task receiving = Task.WhenAll(Enumerable.Range(0, 4).Select(number => harness.DeliverAsync((byte)number)));
        receiving.IsCompleted.ShouldBeFalse();

        await Task.Run(harness.Consumer.Dispose).WaitAsync(Timeout);

        await receiving.WaitAsync(Timeout);
        harness.Received.Last().ProcessingFailed.ShouldBeTrue();
        harness.Client.IsConnected.ShouldBeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The client is disconnected before the harness is disposed")]
    public async Task DisconnectAsync_ShouldReleaseReceivedMessages_WhenConsumerIsDisposed(bool isDisconnecting)
    {
        await using ConsumerHarness harness = new();
        TaskCompletionSource<bool> releaseDisconnection = harness.CreateGate();
        harness.Client.Disconnecting.AddHandler(async _ => await releaseDisconnection.Task);
        await harness.ConnectAsync();

        Task disconnecting = isDisconnecting ? harness.Client.DisconnectAsync().AsTask() : Task.CompletedTask;

        if (!isDisconnecting)
            await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);

        // More than the buffer can hold, and nobody reads them anymore
        Task receiving = Task.WhenAll(Enumerable.Range(0, 4).Select(number => harness.DeliverAsync((byte)number)));
        receiving.IsCompleted.ShouldBeFalse();
        harness.PendingReceive = receiving;

        await Task.Run(harness.Consumer.Dispose).WaitAsync(Timeout);
        releaseDisconnection.SetResult(true);
        await (isDisconnecting ? disconnecting : harness.Client.DisconnectAsync().AsTask()).WaitAsync(Timeout);

        receiving.IsCompleted.ShouldBeTrue();
        harness.Client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    // The client can still be used by the producers
    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The client is connected again before the harness is disposed")]
    public async Task ConnectionLost_ShouldConnectAgainAndPublish_WhenConsumerIsDisposed()
    {
        await using ConsumerHarness harness = new();
        await harness.ConnectAsync();
        await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);

        // More than the buffer can hold. Like MQTTnet, the native client waits for them before it connects again.
        Task receiving = harness.DeliverMoreThanBufferedAsync();
        receiving.IsCompleted.ShouldBeFalse();
        TaskCompletionSource connecting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.OnConnecting = () =>
        {
            connecting.TrySetResult();

            return receiving;
        };

        await Task.Run(harness.Consumer.Dispose).WaitAsync(Timeout);
        harness.LoseConnection();

        // Producing fails while the loss is being handled
        await connecting.Task.WaitAsync(Timeout);
        TaskCompletionSource published = new(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Produce(_ => published.TrySetResult(), exception => published.TrySetException(exception));

        await harness.Reconnected.Task.WaitAsync(Timeout);
        await published.Task.WaitAsync(Timeout);
        harness.Client.IsConnected.ShouldBeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The client is disconnected before the harness is disposed")]
    public async Task DisconnectAsync_ShouldNotFail_WhenConsumerIsDisposedByAnotherThread(bool isDisposedFirst)
    {
        await using ConsumerHarness harness = new();
        TaskCompletionSource<bool> releaseProcessing = harness.CreateGate();
        TaskCompletionSource processingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Behavior.OnProcessing = async (_, _, _) =>
        {
            processingStarted.TrySetResult();

            return await releaseProcessing.Task;
        };
        await harness.ConnectAsync();
        await harness.DeliverAsync(1);
        await processingStarted.Task.WaitAsync(Timeout);

        Task disposing = Task.CompletedTask;

        if (isDisposedFirst)
        {
            disposing = Task.Run(harness.Consumer.Dispose);
            await Task.Delay(50);
        }

        Task disconnecting = harness.Client.DisconnectAsync().AsTask();
        await Task.Delay(50);

        if (!isDisposedFirst)
        {
            disposing = Task.Run(harness.Consumer.Dispose);
            await Task.Delay(50);
        }

        releaseProcessing.SetResult(true);

        await disconnecting.WaitAsync(Timeout);
        await disposing.WaitAsync(Timeout);
        harness.Client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Fact]
    public async Task DisconnectAsync_ShouldLeaveConsumerAndClientDisconnected_WhenNativeDisconnectionFails()
    {
        await using ConsumerHarness harness = new();
        await harness.ConnectAsync();
        harness.PendingReceive = Task.FromException(new InvalidOperationException("Disconnection failed."));

        Exception exception = await Should.ThrowAsync<InvalidOperationException>(() => harness.Client.DisconnectAsync().AsTask().WaitAsync(Timeout));
        harness.PendingReceive = Task.CompletedTask;

        exception.Message.ShouldBe("Disconnection failed.");
        harness.Client.Status.ShouldBe(ClientStatus.Disconnected);

        await Should.ThrowAsync<InvalidOperationException>(() => harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout));
        await harness.Client.ReconnectAsync().AsTask().WaitAsync(Timeout);

        harness.Client.Status.ShouldBe(ClientStatus.Disconnected);
        harness.Connections.ShouldBe(1);

        await harness.ConnectAsync();
        await harness.DeliverAsync(1);
        await harness.WaitUntilAcknowledgedAsync(1);
    }

    // The handlers and the native client fail every time
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("ReSharper", "AccessToModifiedClosure", Justification = "Modified on purpose, between the calls")]
    public async Task Client_ShouldNotBeInitializedWithoutConnection_WhenDisconnectionAlwaysFails(bool isDisconnectingHandlerFailing)
    {
        await using ConsumerHarness harness = new();
        await harness.ConnectAsync();
        bool isFailing = true;
        harness.PendingReceive = Task.FromException(new InvalidOperationException("Disconnection failed."));
        harness.Client.Disconnected.AddHandler(_ => FailAsync());

        if (isDisconnectingHandlerFailing)
            harness.Client.Disconnecting.AddHandler(_ => FailAsync());

        harness.LoseConnection();
        await harness.Reconnected.Task.WaitAsync(Timeout);
        await harness.Client.ReconnectAsync().AsTask().WaitAsync(Timeout);
        await AsyncTestingUtil.WaitAsync(() => harness.Client.IsConnected, Timeout);

        harness.Client.Status.ShouldBe(ClientStatus.Initialized);
        harness.Client.IsConnected.ShouldBeTrue();
        harness.Connections.ShouldBe(3);

        await harness.DeliverAsync(1);
        await harness.WaitUntilAcknowledgedAsync(1);
        AggregateException exception =
            await Should.ThrowAsync<AggregateException>(() => harness.Client.DisconnectAsync().AsTask().WaitAsync(Timeout));

        exception.InnerExceptions.Count.ShouldBe(isDisconnectingHandlerFailing ? 3 : 2);
        harness.Client.Status.ShouldBe(ClientStatus.Disconnected);

        isFailing = false;
        harness.PendingReceive = Task.CompletedTask;

        ValueTask FailAsync() =>
            isFailing ? ValueTask.FromException(new InvalidOperationException("Handler failed.")) : ValueTask.CompletedTask;
    }

    // The broker delivers the messages of a persistent session as soon as the client connects
    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The client is connected again before the harness is disposed")]
    public async Task ConnectionLost_ShouldKeepMessagesReceivedBeforeConsumerIsStarted()
    {
        await using ConsumerHarness harness = new();
        await harness.ConnectAsync();
        harness.OnConnecting = () => harness.DeliverAsync(0);

        harness.LoseConnection();

        await harness.WaitUntilAcknowledgedAsync(1);
        harness.Behavior.Processed.ShouldBe([0]);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToModifiedClosure", Justification = "The change is meant to be seen")]
    public async Task DisconnectAsync_ShouldDiscardMessagesReceivedMeanwhile_WhenItFailsAndConnectionIsLost()
    {
        await using ConsumerHarness harness = new();
        TaskCompletionSource<bool> releaseDisconnection = harness.CreateGate();
        TaskCompletionSource consumerStopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool isFailing = true;
        harness.Client.Disconnecting.AddHandler(async _ =>
        {
            consumerStopped.TrySetResult();
            await releaseDisconnection.Task;

            if (isFailing)
                throw new InvalidOperationException("The disconnection failed.");
        });
        await harness.ConnectAsync();

        Task disconnecting = harness.Client.DisconnectAsync().AsTask();
        await consumerStopped.Task.WaitAsync(Timeout);
        await harness.DeliverAsync(0).WaitAsync(Timeout);
        harness.LoseConnection();
        releaseDisconnection.SetResult(true);
        await Should.ThrowAsync<InvalidOperationException>(disconnecting.WaitAsync(Timeout));

        harness.Client.Status.ShouldBe(ClientStatus.Disconnected);
        harness.Connections.ShouldBe(1);

        isFailing = false;
        await harness.ConnectAsync();
        await harness.DeliverAsync(1);
        await harness.WaitUntilAcknowledgedAsync(1);
        harness.Behavior.Processed.ShouldBe([1]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The client is connected before the harness is disposed")]
    public async Task ConnectAsync_ShouldKeepMessagesReceivedBeforeConsumerIsStarted_WhenClientWasDisconnected(bool isConnectionLost)
    {
        await using ConsumerHarness harness = new();
        await harness.ConnectAsync();
        TaskCompletionSource<bool> releaseTask = harness.CreateGate();
        ConsumerChannel channel = harness.Channels.Single();
        channel.Incarnation.ShouldNotBeNull().RunAsync(() => releaseTask.Task).FireAndForget();

        if (isConnectionLost)
        {
            harness.LoseConnection();
            await AsyncTestingUtil.WaitAsync(() => channel.IsEnding, Timeout);
        }

        // With a lost connection, its end is being handled twice
        Task disconnecting = harness.Client.DisconnectAsync().AsTask();
        releaseTask.SetResult(true);
        await disconnecting.WaitAsync(Timeout);

        // The consumer starts only once the client is connected
        harness.OnConnecting = () => harness.DeliverAsync(0);
        await harness.ConnectAsync();

        await harness.WaitUntilAcknowledgedAsync(1);
        harness.Behavior.Processed.ShouldBe([0]);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The handling is completed before the harness is disposed")]
    public async Task ConnectionLost_ShouldNotRevertStatus_WhenConsumerWasStartedInNextSessionMeanwhile()
    {
        await using ConsumerHarness harness = new();
        await harness.ConnectAsync();
        using LogGate consumerStopped = harness.Logger.HoldNext("Consumer stopped");
        Task delayedHandling = Task.Run(() => harness.Client.ConnectionLost.InvokeAsync(1).AsTask());
        await consumerStopped.Reached.WaitAsync(Timeout);

        await harness.Client.SessionOpening.InvokeAsync(2).AsTask().WaitAsync(Timeout);
        await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);
        await harness.Client.Subscribed.InvokeAsync(harness.Client).AsTask().WaitAsync(Timeout);
        harness.Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Connected);

        consumerStopped.Release();
        await delayedHandling.WaitAsync(Timeout);

        harness.Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Connected);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The calls complete before the disposal")]
    public async Task ConnectionLost_ShouldNotStopConsumer_WhenStartedAgainMeanwhile()
    {
        await using ConsumerHarness harness = new();
        await harness.ConnectAsync();
        using LogGate consumerStop = harness.Logger.HoldNext("Stopping consumer...");
        Task stopping = Task.Run(() => harness.Consumer.StopAsync(false).AsTask());
        await consumerStop.Reached.WaitAsync(Timeout);

        // The start precedes the stop caused by the lost connection, since both wait for the stop in progress
        Task starting = harness.Consumer.StartAsync().AsTask();
        Task handling = harness.Client.ConnectionLost.InvokeAsync(1).AsTask();
        consumerStop.Release();
        await Task.WhenAll(stopping, starting, handling).WaitAsync(Timeout);

        await harness.Client.SessionOpening.InvokeAsync(2).AsTask().WaitAsync(Timeout);
        await harness.DeliverAsync(0);
        await harness.WaitUntilAcknowledgedAsync(1);
        harness.Behavior.Processed.ShouldBe([0]);
    }

    // The native client can connect before the client is initialized: the Initialized event starts the consumer then
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The calls complete before the disposal")]
    public async Task ConnectAsync_ShouldStartConsumerOnlyIfNotStoppedMeanwhile_WhenNativeClientConnectsFirst(bool isStopped)
    {
        await using ConsumerHarness harness = new();
        harness.Client.Initializing.AddHandler(async _ =>
        {
            harness.EstablishConnection();

            if (isStopped)
                await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);
        });

        await harness.Client.ConnectAsync().AsTask().WaitAsync(Timeout);

        harness.Consumer.StatusInfo.Status.ShouldBe(isStopped ? ConsumerStatus.Stopped : ConsumerStatus.Started);
        harness.Logger.Count("Starting consumer...").ShouldBe(isStopped ? 0 : 1);
    }

    [Theory]
    [InlineData("before")]
    [InlineData("while handled")]
    [InlineData("while connecting")]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The calls complete before the disposal")]
    public async Task ConnectionLost_ShouldLeaveConsumerStopped_WhenStoppedByUser(string stoppedWhen)
    {
        await using ConsumerHarness harness = new();
        await harness.ConnectAsync();
        TaskCompletionSource<bool> releaseTask = harness.CreateGate();
        ConsumerChannel channel = harness.Channels.Single();
        channel.Incarnation.ShouldNotBeNull().RunAsync(() => releaseTask.Task).FireAndForget();
        Task stopping = Task.CompletedTask;

        if (stoppedWhen == "before")
            stopping = harness.Consumer.StopAsync().AsTask();

        if (stoppedWhen == "while connecting")
        {
            harness.OnConnecting = () =>
            {
                stopping = harness.Consumer.StopAsync().AsTask();
                return Task.CompletedTask;
            };
        }

        harness.LoseConnection();
        await AsyncTestingUtil.WaitAsync(() => channel.IsEnding, Timeout);

        if (stoppedWhen == "while handled")
            stopping = harness.Consumer.StopAsync().AsTask();

        releaseTask.TrySetResult(true);
        await harness.Reconnected.Task.WaitAsync(Timeout);
        await stopping.WaitAsync(Timeout);
        await Task.Delay(100);

        harness.Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);
        harness.Logger.Count(ReaderStartingMessage).ShouldBe(1);

        await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);
        await harness.DeliverAsync(0);
        await harness.WaitUntilAcknowledgedAsync(1);
        harness.Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Consuming);
    }

    [Fact]
    public async Task ConnectionLost_ShouldConnectOnlyOnceProcessingIsCompleted()
    {
        await using ConsumerHarness harness = new();
        await harness.ConnectAsync();
        TaskCompletionSource<bool> releaseTask = harness.CreateGate();
        harness.Channels.Single().Incarnation.ShouldNotBeNull().RunAsync(() => releaseTask.Task).FireAndForget();
        TaskCompletionSource disconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Client.Disconnected.AddHandler(_ =>
        {
            disconnected.TrySetResult();

            return ValueTask.CompletedTask;
        });

        harness.LoseConnection();
        await AsyncTestingUtil.WaitAsync(() => harness.Channels.Single().IsEnding, Timeout);

        // Notified as soon as the connection is lost, without waiting for the processing
        await disconnected.Task.WaitAsync(Timeout);

        // Longer than the interval of the connection checks
        await Task.Delay(700);
        harness.Connections.ShouldBe(1);

        releaseTask.TrySetResult(true);
        await harness.Reconnected.Task.WaitAsync(Timeout);
        harness.Connections.ShouldBe(2);
        await harness.DeliverAsync(0);
        await harness.WaitUntilAcknowledgedAsync(1);
    }

    [Theory]
    [InlineData(nameof(IMqttClientWrapper.ConnectionLost))]
    [InlineData(nameof(IBrokerClient.Disconnected))]
    [InlineData(nameof(IBrokerClient.Disconnecting))]
    public async Task ConnectionLost_ShouldConnectOnlyOnceProcessingIsCompleted_WhenHandlerThrowsSynchronously(string eventName)
    {
        await using ConsumerHarness harness = new();
        await harness.ConnectAsync();
        TaskCompletionSource<bool> releaseTask = harness.CreateGate();
        harness.Channels.Single().Incarnation.ShouldNotBeNull().RunAsync(() => releaseTask.Task).FireAndForget();
        TaskCompletionSource failed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task reconnecting = Task.CompletedTask;

        // Only once, for the harness to disconnect the client when disposed
        ValueTask FailOnce() => failed.TrySetResult() ? throw new InvalidOperationException("test") : ValueTask.CompletedTask;

        switch (eventName)
        {
            case nameof(IMqttClientWrapper.ConnectionLost):
                harness.Client.ConnectionLost.AddHandler(_ => FailOnce());
                harness.LoseConnection();
                break;
            case nameof(IBrokerClient.Disconnected):
                harness.Client.Disconnected.AddHandler(_ => FailOnce());
                harness.LoseConnection();
                break;
            default:
                harness.Client.Disconnecting.AddHandler(_ => FailOnce());
                harness.LoseConnection();
                reconnecting = harness.Client.ReconnectAsync().AsTask();
                break;
        }

        await failed.Task.WaitAsync(Timeout);

        // Longer than twice the interval of the connection checks
        await Task.Delay(1200);
        harness.Connections.ShouldBe(1);

        releaseTask.TrySetResult(true);
        await reconnecting.WaitAsync(Timeout);
        await harness.Reconnected.Task.WaitAsync(Timeout);
        harness.Connections.ShouldBe(2);
        await harness.DeliverAsync(0);
        await harness.WaitUntilAcknowledgedAsync(1);
        harness.Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Consuming);
    }

    [Fact]
    public async Task ConnectionLost_ShouldConnectOnlyOnce_WhenReconnectIsRequestedByConsumer()
    {
        await using ConsumerHarness harness = new();
        await harness.ConnectAsync();
        TaskCompletionSource<bool> releaseTask = harness.CreateGate();
        harness.Channels.Single().Incarnation.ShouldNotBeNull().RunAsync(() => releaseTask.Task).FireAndForget();

        await harness.Consumer.TriggerReconnectAsync().AsTask().WaitAsync(Timeout);
        harness.LoseConnection();

        // Longer than the interval of the connection checks
        await Task.Delay(700);
        harness.Connections.ShouldBe(1);

        releaseTask.TrySetResult(true);
        await harness.Reconnected.Task.WaitAsync(Timeout);
        await harness.DeliverAsync(0);
        await harness.WaitUntilAcknowledgedAsync(1);
        await Task.Delay(700);
        harness.Connections.ShouldBe(2);
    }

    [Fact]
    public async Task Subscribed_ShouldNotReportConnected_WhenConsumerIsStopped()
    {
        await using ConsumerHarness harness = new();
        await harness.ConnectAsync();
        await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);

        await harness.Client.Subscribed.InvokeAsync(harness.Client).AsTask().WaitAsync(Timeout);

        harness.Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);
    }

    [Fact]
    public async Task Dispose_ShouldEndSessionForGood()
    {
        await using ConsumerHarness harness = new();
        ConsumedApplicationMessage message = await harness.DeliverTrackedMessageAsync(0);
        harness.Consumer.Dispose();

        await harness.Client.ConnectionLost.InvokeAsync(1).AsTask().WaitAsync(Timeout);
        await harness.Client.SessionOpening.InvokeAsync(2).AsTask().WaitAsync(Timeout);
        await harness.Client.ConnectionClosing.InvokeAsync(harness.Client).AsTask().WaitAsync(Timeout);
        harness.ChannelsManager.OpenSession(3);

        // The handlers are removed, hence it isn't discarded
        harness.IsPending(message).ShouldBeTrue();

        // Refused, since they would be acknowledged otherwise
        await harness.DeliverMoreThanBufferedAsync();
        harness.Received.Skip(1).ShouldAllBe(eventArgs => eventArgs.ProcessingFailed && !eventArgs.AutoAcknowledge);
        harness.Behavior.Processed.ShouldBe([0]);
    }

    [Fact]
    public async Task ConnectionLost_ShouldStartConsumerAgain_WhenHandledTwice()
    {
        await using ConsumerHarness harness = new();
        ConsumedApplicationMessage message = await harness.DeliverTrackedMessageAsync(0);
        TaskCompletionSource<bool> releaseTask = harness.CreateGate();
        harness.Channels.Single().Incarnation.ShouldNotBeNull().RunAsync(() => releaseTask.Task).FireAndForget();

        Task firstHandling = harness.Client.ConnectionLost.InvokeAsync(1).AsTask();
        Task secondHandling = harness.Client.ConnectionLost.InvokeAsync(1).AsTask();
        firstHandling.IsCompleted.ShouldBeFalse();
        secondHandling.IsCompleted.ShouldBeFalse();
        releaseTask.TrySetResult(true);
        await Task.WhenAll(firstHandling, secondHandling).WaitAsync(Timeout);

        harness.IsPending(message).ShouldBeFalse();
        await harness.Client.SessionOpening.InvokeAsync(2).AsTask().WaitAsync(Timeout);
        await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);
        await harness.DeliverAsync(1);
        await harness.WaitUntilAcknowledgedAsync(1);
        harness.Behavior.Processed.ShouldBe([0, 1]);
    }

    [Theory]
    [InlineData("disconnect", false, 0)]
    [InlineData("disconnect", false, 1)]
    [InlineData("disconnect", true, 0)]
    [InlineData("disconnect by processing", false, 0)]
    [InlineData("disconnect by processing", true, 0)]
    [InlineData("reconnect by processing", false, 0)]
    [InlineData("connection lost", false, 0)]
    [InlineData("connection lost", false, 1)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Disposing the harness stops the consumer, which awaits the processing and clears the log callback first")]
    public async Task Disconnecting_ShouldDelayResetUntilProcessingOfEveryChannelIsCompleted(
        string trigger,
        bool isFailing,
        int lastChannelIndex)
    {
        await using ConsumerHarness harness = new(degreeOfParallelism: 2);
        await harness.ConnectAsync();
        ConsumerChannel channel = harness.Channels[1 - lastChannelIndex];
        ChannelIncarnation incarnation = channel.Incarnation.ShouldNotBeNull();
        object buffer = GetBuffer(channel);
        TaskCompletionSource<bool> releaseProcessing = harness.CreateGate();
        TaskCompletionSource<bool> releaseLateProcessing = harness.CreateGate();
        TaskCompletionSource<bool> releaseOtherProcessing = harness.CreateGate();
        harness.Channels[lastChannelIndex].Incarnation.ShouldNotBeNull().RunAsync(() => releaseOtherProcessing.Task).FireAndForget();

        // Like the subscriber of a sequence, which the reader doesn't wait for
        Task processing = incarnation.RunAsync(async () =>
        {
            if (trigger == "disconnect by processing")
                await harness.Client.DisconnectAsync();
            else if (trigger == "reconnect by processing")
                await harness.Client.ReconnectAsync();

            await releaseProcessing.Task;

            // Started while the completion of the processing is being awaited
            incarnation.RunAsync(() => releaseLateProcessing.Task).FireAndForget();

            if (isFailing)
                throw new InvalidOperationException("test");
        });
        Task disconnecting = trigger == "disconnect" ? harness.Client.DisconnectAsync().AsTask() : Task.CompletedTask;

        if (trigger == "connection lost")
            harness.LoseConnection();

        await ShouldNotBeResetAsync();
        releaseProcessing.SetResult(true);
        await Task.WhenAny(processing).WaitAsync(Timeout);
        await ShouldNotBeResetAsync();
        releaseLateProcessing.SetResult(true);
        await incarnation.Dead.WaitAsync(Timeout);
        await ShouldNotBeResetAsync();
        releaseOtherProcessing.SetResult(true);

        bool isReconnecting = trigger is "reconnect by processing" or "connection lost";
        ClientStatus expectedStatus = isReconnecting ? ClientStatus.Initialized : ClientStatus.Disconnected;
        await AsyncTestingUtil.WaitAsync(() => GetBuffer(channel) != buffer && harness.Client.Status == expectedStatus, Timeout);
        await disconnecting.WaitAsync(Timeout);
        GetBuffer(channel).ShouldNotBeSameAs(buffer);
        harness.Client.Status.ShouldBe(expectedStatus);

        async Task ShouldNotBeResetAsync()
        {
            await AsyncTestingUtil.WaitAsync(() => channel.IsEnding, Timeout);
            await Task.Delay(50);

            channel.IsEnding.ShouldBeTrue();
            GetBuffer(channel).ShouldBeSameAs(buffer);
            harness.Connections.ShouldBe(1);
        }

        // Replaced by the reset
        static object GetBuffer(ConsumerChannel channel) => typeof(ConsumerChannel<ConsumedApplicationMessage>)
            .GetField("_channel", BindingFlags.Instance | BindingFlags.NonPublic)
            .ShouldNotBeNull()
            .GetValue(channel)
            .ShouldNotBeNull();
    }

    [Fact]
    public async Task Dispose_ShouldWaitForProcessing()
    {
        ConsumerHarness harness = new();
        await harness.ConnectAsync();
        TaskCompletionSource<bool> releaseTask = harness.CreateGate();
        harness.Channels.Single().Incarnation.ShouldNotBeNull().RunAsync(() => releaseTask.Task).FireAndForget();

        Task disposing = Task.Run(harness.Consumer.Dispose);
        await AsyncTestingUtil.WaitAsync(() => harness.Channels.Single().IsEnding, Timeout);
        await Task.Delay(50);

        disposing.IsCompleted.ShouldBeFalse();
        releaseTask.TrySetResult(true);
        await disposing.WaitAsync(Timeout);
        await harness.DisposeAsync();
    }

    // The client connects again only once the loss is handled, and the publishing fails only until then
    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Awaited before the harness is disposed")]
    public async Task ConnectionLost_ShouldWaitForProcessingWithoutFailing_WhenConsumerIsBeingDisposed()
    {
        await using ConsumerHarness harness = new();
        await harness.ConnectAsync();
        TaskCompletionSource<bool> releaseTask = harness.CreateGate();
        harness.Channels.Single().Incarnation.ShouldNotBeNull().RunAsync(() => releaseTask.Task).FireAndForget();
        Task disposing = Task.Run(harness.Consumer.Dispose);
        await AsyncTestingUtil.WaitAsync(() => harness.Channels.Single().IsEnding, Timeout);

        // The time to stop the consumer, before waiting for the processing
        await Task.Delay(50);

        Task handling = harness.Client.ConnectionLost.InvokeAsync(1).AsTask();
        await Task.Delay(50);

        handling.IsCompleted.ShouldBeFalse();
        disposing.IsCompleted.ShouldBeFalse();
        releaseTask.TrySetResult(true);
        await handling.WaitAsync(Timeout);
        await disposing.WaitAsync(Timeout);
    }

    // The publish can't succeed until the client is connected again, which waits for the processing
    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Awaited before the harness is disposed")]
    public async Task Dispose_ShouldComplete_WhenConnectionIsLostWhileSubscriberIsPublishing()
    {
        await using ConsumerHarness harness = new();
        TaskCompletionSource<bool> releaseProcessing = harness.CreateGate();
        TaskCompletionSource<Exception?> published = new(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Behavior.OnProcessing = async (_, _, _) =>
        {
            await releaseProcessing.Task.WaitAsync(Timeout);
            harness.Produce(_ => published.TrySetResult(null), published.SetResult);
            await published.Task.WaitAsync(Timeout);
            return false;
        };
        await harness.ConnectAsync();
        await harness.DeliverAsync(0);
        await harness.Behavior.WaitUntilProcessedAsync(0);

        Task disposing = Task.Run(harness.Consumer.Dispose);
        await AsyncTestingUtil.WaitAsync(() => harness.Channels.Single().IsEnding, Timeout);
        harness.LoseConnection();
        releaseProcessing.TrySetResult(true);

        // The loss is noticed within half a second
        (await published.Task.WaitAsync(TimeSpan.FromSeconds(5))).ShouldBeOfType<ProduceException>();
        await disposing.WaitAsync(Timeout);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Awaited before the harness is disposed")]
    public async Task Dispose_ShouldSendDueAcknowledgments_UnlessOneFails(bool isFailing)
    {
        await using ConsumerHarness harness = new();
        TaskCompletionSource<bool> releaseAcknowledgment = harness.BlockAcknowledgment(0);

        if (isFailing)
            harness.FailAcknowledgment(0, new InvalidOperationException("Broken pipe."));

        await harness.ConnectAsync();
        await harness.DeliverAsync(0);
        await harness.DeliverAsync(1);
        await harness.Behavior.WaitUntilProcessedAsync(1);
        await AsyncTestingUtil.WaitAsync(() => harness.PendingMessagesCount == 0, Timeout);

        Task disposing = Task.Run(harness.Consumer.Dispose);
        await Task.Delay(50);
        disposing.IsCompleted.ShouldBeFalse();

        releaseAcknowledgment.TrySetResult(true);
        await disposing.WaitAsync(Timeout);

        harness.Acknowledged.ShouldBe(isFailing ? [] : [0, 1]);
    }

    // Otherwise the broker would deliver the processed messages again. E.g. the host is disposed without being stopped.
    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Awaited before the harness is disposed")]
    public async Task Dispose_ShouldSendAcknowledgmentsOfMessagesProcessedMeanwhile()
    {
        await using ConsumerHarness harness = new(degreeOfParallelism: 3);
        TaskCompletionSource<bool> releaseProcessing = harness.CreateGate();
        harness.Behavior.OnProcessing = async (_, _, _) =>
        {
            await releaseProcessing.Task.WaitAsync(Timeout);
            return true;
        };
        await harness.ConnectAsync();

        for (byte number = 0; number < 3; number++)
        {
            harness.DelayAcknowledgment(number, TimeSpan.FromMilliseconds(20));
            await harness.DeliverAsync(number);
        }

        await AsyncTestingUtil.WaitAsync(() => harness.Behavior.Processed.Count == 3, Timeout);

        Task disposing = Task.Run(harness.Consumer.Dispose);
        await AsyncTestingUtil.WaitAsync(() => harness.Channels.All(channel => channel.IsEnding), Timeout);
        releaseProcessing.TrySetResult(true);
        await disposing.WaitAsync(Timeout);

        harness.Acknowledged.ShouldBe([0, 1, 2]);
    }

    // Leaves a restart started too early the time to run
    private static async Task ShouldNotBeRestartedAsync(ConsumerHarness harness, ChannelIncarnation incarnation)
    {
        await Task.Delay(50);

        harness.Channels[0].Incarnation.ShouldBeSameAs(incarnation);
        harness.Logger.Count(ReaderStartingMessage).ShouldBe(1);
    }

    // The transaction of the sequence isn't completed by the tests: they resolve or roll back its messages directly
    private static void AddToPendingSequence(ConsumerPipelineContext context) =>
        context.Incarnation.Ledger.Join(context.Envelope.BrokerMessageIdentifier, new DeliveryTransaction());

    private static T GetFieldValue<T>(object target, Type type, string fieldName)
    {
        FieldInfo? field = type.GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
        field.ShouldNotBeNull();

        return field.GetValue(target).ShouldBeOfType<T>();
    }

    private sealed class ConsumerHarness : IAsyncDisposable
    {
        private readonly IMqttClient _nativeClient = Substitute.For<IMqttClient>();

        private readonly MqttQualityOfServiceLevel _qualityOfServiceLevel;

        private readonly MqttProducerEndpoint _producerEndpoint;

        private readonly ConcurrentQueue<TaskCompletionSource<bool>> _gates = new();

        private readonly ConcurrentDictionary<int, Exception> _acknowledgmentFailures = new();

        private readonly ConcurrentDictionary<int, Task> _acknowledgmentGates = new();

        private readonly ConcurrentDictionary<int, TimeSpan> _acknowledgmentDelays = new();

        private readonly System.Threading.Lock _stateLock;

        private readonly Dictionary<string, ConsumedApplicationMessage> _pendingMessages;

        private TaskCompletionSource<bool> _subscribed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private int _lastPacketIdentifier;

        private int _connections;

        private bool _isConnected;

        public ConsumerHarness(
            int degreeOfParallelism = 1,
            MqttProtocolVersion protocolVersion = MqttProtocolVersion.V500,
            MqttQualityOfServiceLevel qualityOfServiceLevel = MqttQualityOfServiceLevel.AtLeastOnce,
            ICustomHeadersMappings? customHeadersMappings = null)
        {
            _qualityOfServiceLevel = qualityOfServiceLevel;

            _nativeClient.IsConnected.Returns(_ => _isConnected);

            Func<Task> raiseConnectingAsync = _nativeClient.CaptureConnectingEvent();
            _nativeClient.ConnectAsync(Arg.Any<MqttClientOptions>(), Arg.Any<CancellationToken>()).Returns(async _ =>
            {
                await raiseConnectingAsync();
                await OnConnecting.Invoke();
                Interlocked.Increment(ref _connections);
                _isConnected = true;

                return new MqttClientConnectResult();
            });

            _nativeClient.DisconnectAsync(Arg.Any<MqttClientDisconnectOptions>(), Arg.Any<CancellationToken>()).Returns(async _ =>
            {
                _isConnected = false;

                // Like MQTTnet. It fails after the timeout, not to block the disposal of the harness when the test fails.
                await PendingReceive.WaitAsync(Timeout);
            });

            _nativeClient.SubscribeAsync(Arg.Any<MqttClientSubscribeOptions>(), Arg.Any<CancellationToken>())
                .Returns(new MqttClientSubscribeResult(0, [], "", []));

            _nativeClient.PublishAsync(Arg.Any<MqttApplicationMessage>(), Arg.Any<CancellationToken>())
                .Returns(new MqttClientPublishResult(0, MqttClientPublishReasonCode.Success, null, []));

            MqttClientConfiguration configuration = new MqttClientConfigurationBuilder(Substitute.For<IServiceProvider>())
                .ConnectViaTcp("channels-test-broker")
                .WithClientId("channels-test")
                .UseProtocolVersion(protocolVersion)
                .EnableParallelProcessing(degreeOfParallelism)
                .Produce<TestEventOne>(endpoint => endpoint.ProduceTo("output"))
                .Consume<TestEventOne>(endpoint => endpoint.ConsumeFrom("topic"))
                .Build();
            _producerEndpoint = new MqttProducerEndpoint("output", configuration.ProducerEndpoints.Single());
            Client = new MqttClientWrapper(
                "channels-test",
                _nativeClient,
                configuration,
                Substitute.For<IBrokerClientCallbacksInvoker>(),
                TimeProvider.System,
                Substitute.For<ISilverbackLogger>());

            Behavior = new TestBehavior(this);
            IBrokerBehaviorsProvider<IConsumerBehavior> behaviors = Substitute.For<IBrokerBehaviorsProvider<IConsumerBehavior>>();
            behaviors.GetBehaviorsList().Returns([Behavior]);
            Consumer = new MqttConsumer(
                "channels-test",
                Client,
                configuration,
                behaviors,
                MqttServiceProviderHelper.GetSubstitute(customHeadersMappings),
                new SilverbackLogger<MqttConsumer>(new MappedLevelsLogger<MqttConsumer>([], Logger)));

            // Added after the consumer, which updates its status in its own handler
            Client.Subscribed.AddHandler(_ =>
            {
                _subscribed.TrySetResult(true);

                if (_connections > 1)
                    Reconnected.TrySetResult(true);

                return ValueTask.CompletedTask;
            });

            ChannelsManager = GetFieldValue<ConsumerChannelsManager>(Consumer, typeof(MqttConsumer), "_channelsManager");
            Channels = GetFieldValue<ConsumerChannel[]>(ChannelsManager, typeof(ConsumerChannelsManager), "_channels");
            _stateLock = GetFieldValue<System.Threading.Lock>(ChannelsManager, typeof(ConsumerChannelsManager), "_stateLock");
            _pendingMessages = GetFieldValue<Dictionary<string, ConsumedApplicationMessage>>(
                ChannelsManager,
                typeof(ConsumerChannelsManager),
                "_pendingMessages");
        }

        public MqttClientWrapper Client { get; }

        public MqttConsumer Consumer { get; }

        public ConsumerChannelsManager ChannelsManager { get; }

        public IReadOnlyList<ConsumerChannel> Channels { get; }

        public int PendingMessagesCount
        {
            get
            {
                lock (_stateLock)
                {
                    return _pendingMessages.Count;
                }
            }
        }

        public RecordingLogger Logger { get; } = new();

        public TestBehavior Behavior { get; }

        public ConcurrentQueue<int> Acknowledged { get; } = new();

        public TaskCompletionSource<bool> Reconnected { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ConcurrentQueue<MqttApplicationMessageReceivedEventArgs> Received { get; } = new();

        // Invoked by the native client before it's connected
        public Func<Task> OnConnecting { get; set; } = () => Task.CompletedTask;

        // The received messages that the disconnection of the native client waits for
        public Task PendingReceive { get; set; } = Task.CompletedTask;

        public int Connections => _connections;

        // Released when disposing, not to block the disconnection when the test fails
        public TaskCompletionSource<bool> CreateGate()
        {
            TaskCompletionSource<bool> gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _gates.Enqueue(gate);

            return gate;
        }

        public void LoseConnection() => _isConnected = false;

        public void EstablishConnection() => _isConnected = true;

        public void FailAcknowledgment(int number, Exception exception) => _acknowledgmentFailures[number] = exception;

        public void DelayAcknowledgment(int number, TimeSpan delay) => _acknowledgmentDelays[number] = delay;

        public TaskCompletionSource<bool> BlockAcknowledgment(int number)
        {
            TaskCompletionSource<bool> gate = CreateGate();
            _acknowledgmentGates[number] = gate.Task;

            return gate;
        }

        public ConsumedApplicationMessage GetConsumedMessage(IBrokerMessageIdentifier identifier)
        {
            lock (_stateLock)
            {
                return _pendingMessages[identifier.ShouldBeOfType<MqttMessageIdentifier>().MessageId];
            }
        }

        public bool IsPending(ConsumedApplicationMessage message)
        {
            lock (_stateLock)
            {
                return _pendingMessages.ContainsKey(message.Id);
            }
        }

        public bool TryResolve(params ConsumedApplicationMessage[] messages) =>
            ChannelsManager.TryResolve(messages.Select(message => new MqttMessageIdentifier("channels-test", message.Id)));

        public void Rollback(params ConsumedApplicationMessage[] messages) =>
            ChannelsManager.Rollback(messages.Select(message => new MqttMessageIdentifier("channels-test", message.Id)));

        public void Produce(Action<IBrokerMessageIdentifier?> onSuccess, Action<Exception> onError) =>
            Client.Produce([42], null, _producerEndpoint, onSuccess, onError);

        public async Task ConnectAsync()
        {
            _subscribed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            await Client.ConnectAsync().AsTask().WaitAsync(Timeout);
            await _subscribed.Task.WaitAsync(Timeout);
        }

        // Added to a sequence, which nothing commits: it's committed when it's replayed, as are the other messages
        public async Task<ConsumedApplicationMessage> DeliverTrackedMessageAsync(byte number, bool connect = true)
        {
            TaskCompletionSource<ConsumedApplicationMessage> processed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Behavior.OnProcessing = (context, processedNumber, attempt) =>
            {
                if (processedNumber != number || attempt > 0)
                    return Task.FromResult(true);

                AddToPendingSequence(context);
                processed.TrySetResult(GetConsumedMessage(context.Envelope.BrokerMessageIdentifier));

                return Task.FromResult(false);
            };

            if (connect)
                await ConnectAsync();

            await DeliverAsync(number);

            return await processed.Task.WaitAsync(Timeout);
        }

        // The native client waits for all of them before it connects again
        public Task DeliverMoreThanBufferedAsync() =>
            Task.WhenAll(Enumerable.Range(100, 4).Select(number => DeliverAsync((byte)number)));

        public Task DeliverAsync(byte number, string? chunkMessageId = null, bool otherUserProperty = false)
        {
            Dictionary<string, string> userProperties = [];

            if (chunkMessageId != null)
                userProperties[MqttMessageHeaders.ChunkMessageId] = chunkMessageId;

            if (otherUserProperty)
                userProperties["some-header"] = "some-value";

            return DeliverAsync(number, userProperties);
        }

        public Task DeliverAsync(
            byte number,
            IReadOnlyDictionary<string, string> headers,
            ushort? packetIdentifier = null,
            bool isDuplicate = false)
        {
            List<MqttUserProperty> userProperties =
                [.. headers.Select(header => new MqttUserProperty(header.Key, Encoding.UTF8.GetBytes(header.Value)))];

            MqttApplicationMessageReceivedEventArgs eventArgs = new(
                "channels-test",
                new MqttApplicationMessage
                {
                    Topic = "topic",
                    Payload = new ReadOnlySequence<byte>([number]),
                    QualityOfServiceLevel = _qualityOfServiceLevel,
                    Dup = isDuplicate,
                    UserProperties = userProperties.Count > 0 ? userProperties : null
                },
                new MqttPublishPacket
                {
                    QualityOfServiceLevel = _qualityOfServiceLevel,
                    PacketIdentifier = packetIdentifier ?? (ushort)Interlocked.Increment(ref _lastPacketIdentifier)
                },
                async (_, _) =>
                {
                    if (_acknowledgmentGates.TryGetValue(number, out Task? gate))
                        await gate.WaitAsync(Timeout, CancellationToken.None);

                    if (_acknowledgmentDelays.TryGetValue(number, out TimeSpan delay))
                        await Task.Delay(delay, CancellationToken.None);

                    if (_acknowledgmentFailures.TryGetValue(number, out Exception? failure))
                        throw failure;

                    Acknowledged.Enqueue(number);
                });

            Received.Enqueue(eventArgs);

            return Client.MessageReceived.InvokeAsync(eventArgs).AsTask().WaitAsync(Timeout);
        }

        public async Task WaitUntilAcknowledgedAsync(int count)
        {
            await AsyncTestingUtil.WaitAsync(() => Acknowledged.Count >= count, Timeout);

            Acknowledged.Count.ShouldBe(count);
        }

        public async ValueTask DisposeAsync()
        {
            Logger.OnLog = null;
            Logger.ReleaseAll();

            foreach (TaskCompletionSource<bool> gate in _gates)
            {
                gate.TrySetResult(true);
            }

            await Client.DisconnectAsync().AsTask().WaitAsync(Timeout);
            Consumer.Dispose();
            await Client.DisposeAsync();
            _nativeClient.Dispose();
        }
    }

    // Holds the thread that logs a message
    private sealed class LogGate : IDisposable
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly string _messageStart;

        private int _isReached;

        public LogGate(string messageStart)
        {
            _messageStart = messageStart;
        }

        public Task Reached => _reached.Task;

        public void Hold(LogRecord record)
        {
            if (!record.Message.StartsWith(_messageStart, StringComparison.Ordinal) || Interlocked.Exchange(ref _isReached, 1) == 1)
                return;

            _reached.TrySetResult();
            _released.Task.Wait(Timeout);
        }

        public void Release() => _released.TrySetResult();

        public void Dispose() => Release();
    }

    private sealed class TestBehavior : IConsumerBehavior
    {
        private readonly ConsumerHarness _harness;

        private readonly ConcurrentDictionary<int, int> _attempts = new();

        public TestBehavior(ConsumerHarness harness)
        {
            _harness = harness;
        }

        public int SortIndex => 0;

        // Invoked with the message number and the processing attempt: returns whether the message must be committed
        public Func<ConsumerPipelineContext, int, int, Task<bool>>? OnProcessing { get; set; }

        public ConcurrentQueue<int> Processed { get; } = new();

        public ConcurrentDictionary<int, string> ChannelIds { get; } = new();

        public async Task WaitUntilProcessedAsync(int number)
        {
            await AsyncTestingUtil.WaitAsync(() => Processed.Contains(number), Timeout);

            Processed.ShouldContain(number);
        }

        public async ValueTask HandleAsync(ConsumerPipelineContext context, ConsumerBehaviorHandler next, CancellationToken cancellationToken)
        {
            using (context)
            {
                int number = context.Envelope.RawMessage.ShouldNotBeNull().ReadByte();
                int attempt = _attempts.AddOrUpdate(number, 0, (_, previousAttempt) => previousAttempt + 1);
                Processed.Enqueue(number);
                ChannelIds[number] = _harness.GetConsumedMessage(context.Envelope.BrokerMessageIdentifier).Channel.Id;

                bool isCommitted = OnProcessing == null || await OnProcessing(context, number, attempt);

                if (!isCommitted)
                    return;

                context.Incarnation.Ledger.Leave(context.Envelope.BrokerMessageIdentifier, DeliveryOutcome.Committed);
                await context.Consumer.CommitAsync(context.Envelope.BrokerMessageIdentifier);
            }
        }
    }

    private sealed class RecordingLogger : ILogger<MqttConsumer>
    {
        private readonly ConcurrentQueue<LogRecord> _records = new();

        private readonly System.Threading.Lock _waitersLock = new();

        private readonly List<(Func<LogRecord, bool> Predicate, TaskCompletionSource<LogRecord> TaskCompletionSource)> _waiters = [];

        private readonly ConcurrentQueue<LogGate> _gates = new();

        public Action<LogRecord>? OnLog { get; set; }

        public LogGate HoldNext(string messageStart)
        {
            LogGate gate = new(messageStart);
            _gates.Enqueue(gate);

            return gate;
        }

        public void ReleaseAll() => _gates.ForEach(gate => gate.Release());

        public int Count(string messageStart) =>
            _records.Count(record => record.Message.StartsWith(messageStart, StringComparison.Ordinal));

        public int Count(int eventId) => _records.Count(record => record.EventId == eventId);

        public IReadOnlyList<string> GetMessages(int eventId) =>
            [.. _records.Where(record => record.EventId == eventId).Select(record => record.Message)];

        public Task<LogRecord> WaitForAsync(Func<LogRecord, bool> predicate)
        {
            TaskCompletionSource<LogRecord> taskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);

            // Checked under the lock taken by Log after recording, so that a matching record is either found or signaled
            lock (_waitersLock)
            {
                LogRecord? record = _records.FirstOrDefault(predicate);

                if (record != null)
                    return Task.FromResult(record);

                _waiters.Add((predicate, taskCompletionSource));
            }

            return taskCompletionSource.Task.WaitAsync(Timeout);
        }

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            LogRecord record = new(logLevel, eventId.Id, formatter.Invoke(state, exception), exception);
            _records.Enqueue(record);

            lock (_waitersLock)
            {
                foreach (TaskCompletionSource<LogRecord> taskCompletionSource in _waiters
                             .Where(waiter => waiter.Predicate(record))
                             .Select(waiter => waiter.TaskCompletionSource))
                {
                    taskCompletionSource.TrySetResult(record);
                }

                _waiters.RemoveAll(waiter => waiter.TaskCompletionSource.Task.IsCompleted);
            }

            _gates.ForEach(gate => gate.Hold(record));
            OnLog?.Invoke(record);
        }

        public bool IsEnabled(LogLevel logLevel) => true;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;
    }

    private sealed record LogRecord(LogLevel Level, int EventId, string Message, Exception? Exception);
}
