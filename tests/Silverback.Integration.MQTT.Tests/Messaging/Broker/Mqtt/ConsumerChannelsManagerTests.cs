// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Buffers;
using System.Collections;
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
using Silverback.Messaging.Sequences;
using Silverback.Messaging.Sequences.Chunking;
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

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Disposing the harness stops the consumer, which awaits the processing and clears the log callback first")]
    public async Task Read_ShouldAcknowledgeAllChunksOnce_WhenAnyChunkIsCommitted(int committedChunk)
    {
        await using ConsumerHarness harness = new();
        List<IBrokerMessageIdentifier> identifiers = [];
        harness.Behavior.OnProcessing = async (context, number, _) =>
        {
            identifiers.Add(context.Envelope.BrokerMessageIdentifier);

            if (number < 2)
            {
                context.BufferedChunk = new BufferedChunk();
                return false;
            }

            harness.Acknowledged.ShouldBeEmpty();
            ((IChunkAssemblingConsumer)harness.Consumer).GroupChunks(identifiers);
            await context.Consumer.CommitAsync(identifiers[committedChunk]);
            await context.Consumer.CommitAsync(identifiers[1]);
            await context.Consumer.RollbackAsync(identifiers[2]);

            return false;
        };
        await harness.ConnectAsync();

        for (byte number = 0; number < 3; number++)
        {
            await harness.DeliverAsync(number);
        }

        await harness.WaitUntilAcknowledgedAsync(3);

        harness.Acknowledged.ShouldBe([0, 1, 2]);
        harness.Behavior.Processed.ShouldBe([0, 1, 2]);
        harness.InProcessingMessages.ShouldBeEmpty();
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Disposing the harness stops the consumer, which awaits the processing and clears the log callback first")]
    public async Task Read_ShouldReplayAllChunksOnce_WhenLastChunkIsRolledBack()
    {
        await using ConsumerHarness harness = new();
        List<IBrokerMessageIdentifier> identifiers = [];
        harness.Behavior.OnProcessing = async (context, number, attempt) =>
        {
            identifiers.Add(context.Envelope.BrokerMessageIdentifier);

            if (number == 0)
            {
                context.BufferedChunk = new BufferedChunk();
                return false;
            }

            ((IChunkAssemblingConsumer)harness.Consumer).GroupChunks(identifiers);
            identifiers.Clear();

            if (attempt > 0)
                return true;

            await context.Consumer.RollbackAsync(context.Envelope.BrokerMessageIdentifier);
            return false;
        };
        await harness.ConnectAsync();

        await harness.DeliverAsync(0);
        await harness.DeliverAsync(1);

        await harness.WaitUntilAcknowledgedAsync(2);

        harness.Acknowledged.ShouldBe([0, 1]);
        harness.Behavior.Processed.ShouldBe([0, 1, 0, 1]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Disposing the harness stops the consumer, which awaits the processing and clears the log callback first")]
    public async Task Commit_ShouldAcknowledgeAllChunksOnce_WhenOtherChunkIsResolvedMeanwhile(bool isRolledBack)
    {
        await using ConsumerHarness harness = new();
        List<IBrokerMessageIdentifier> identifiers = [];
        IReadOnlyList<int>? acknowledgedMeanwhile = null;
        harness.Behavior.OnProcessing = async (context, number, attempt) =>
        {
            // Only if the rollback wrongly replayed the chunks being committed
            if (attempt > 0)
                return true;

            identifiers.Add(context.Envelope.BrokerMessageIdentifier);

            if (number == 0)
            {
                context.BufferedChunk = new BufferedChunk();
                return false;
            }

            if (number == 2)
                return true;

            using GatedChunks chunks = new([.. identifiers.Select(harness.GetConsumedMessage)]);
            harness.Channels.Single().SetChunks(chunks);
            chunks.BlockNextEnumeration();

            // Blocked after pulling the first chunk and before pulling the other one
            Task commit = Task.Run(async () => await context.Consumer.CommitAsync(identifiers[0]));
            await chunks.Blocked.WaitAsync(Timeout);

            await Task.Run(async () =>
            {
                if (isRolledBack)
                    await context.Consumer.RollbackAsync(identifiers[1]);
                else
                    await context.Consumer.CommitAsync(identifiers[1]);
            }).WaitAsync(Timeout);
            acknowledgedMeanwhile = [.. harness.Acknowledged];

            chunks.Release();
            await commit.WaitAsync(Timeout);

            return false;
        };
        await harness.ConnectAsync();

        await harness.DeliverAsync(0);
        await harness.DeliverAsync(1);
        await harness.WaitUntilAcknowledgedAsync(2);

        // Processed after any chunk wrongly replayed
        await harness.DeliverAsync(2);
        await harness.WaitUntilAcknowledgedAsync(3);

        acknowledgedMeanwhile.ShouldNotBeNull().ShouldBeEmpty();
        harness.Acknowledged.ShouldBe([0, 1, 2]);
        harness.Behavior.Processed.ShouldBe([0, 1, 2]);
    }

    [Fact]
    public async Task Read_ShouldShareOutcomeOfMessageContext_WhenLastChunkCompletesMessage()
    {
        await using ConsumerHarness harness = new();
        TaskCompletionSource<bool> processing = harness.CreateGate();
        TaskCompletionSource<bool> awaited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ConsumerPipelineContext? firstContext = null;
        harness.Behavior.OnProcessing = (context, number, _) =>
        {
            if (number == 0)
            {
                firstContext = context;
                context.BufferedChunk = new BufferedChunk();
                return Task.FromResult(false);
            }

            // The assembled message was discarded because of an aborted sequence, whose processing must be awaited before acknowledging it
            context.ChunkedMessage = new BufferedChunkedMessage(
                new ChunkedMessageKey("topic", "message"),
                2,
                firstContext.ShouldNotBeNull(),
                Substitute.For<ISilverbackLogger>());
            ISequence sequence = CreateSequence(firstContext, processing.Task, awaited, false);
            sequence.IsAborted.Returns(true);
            firstContext.SetSequence(sequence, false);

            return Task.FromResult(false);
        };
        await harness.ConnectAsync();

        await harness.DeliverAsync(0);
        await harness.DeliverAsync(1);

        await awaited.Task.WaitAsync(Timeout);
        harness.Acknowledged.ShouldBeEmpty();
        processing.SetResult(true);
        await harness.WaitUntilAcknowledgedAsync(1);
        harness.Acknowledged.ShouldBe([1]);
    }

    [Fact]
    public async Task Read_ShouldAcknowledgeMessageOnlyAfterAbortedSequenceIsProcessed()
    {
        await using ConsumerHarness harness = new();
        TaskCompletionSource<bool> sequenceAwaited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> sequenceProcessed = harness.CreateGate();
        harness.Behavior.OnProcessing = (context, _, _) =>
        {
            // The message wasn't added to the sequence, which was aborted in the meantime
            ISequence sequence = CreateSequence(context, sequenceProcessed.Task, sequenceAwaited, isPending: false);
            sequence.IsAborted.Returns(true);
            context.SetSequence(sequence, false);

            return Task.FromResult(false);
        };
        await harness.ConnectAsync();

        await harness.DeliverAsync(0);
        await sequenceAwaited.Task.WaitAsync(Timeout);

        harness.Acknowledged.ShouldBeEmpty();

        sequenceProcessed.TrySetResult(true);
        await harness.WaitUntilAcknowledgedAsync(1);

        harness.Acknowledged.ShouldBe([0]);
    }

    [Fact]
    public async Task Read_ShouldAcknowledgeMessageAfterStartedSequenceIsProcessed()
    {
        await using ConsumerHarness harness = new();
        TaskCompletionSource<bool> sequenceAwaited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> sequenceProcessed = harness.CreateGate();
        harness.Behavior.OnProcessing = (context, number, _) =>
        {
            if (number != 0)
                return Task.FromResult(true);

            // The message started the sequence but isn't tracked by it (e.g. no subscriber stream accepted it)
            context.SetSequence(CreateSequence(context, sequenceProcessed.Task, sequenceAwaited), true);

            return Task.FromResult(false);
        };
        await harness.ConnectAsync();

        await harness.DeliverAsync(0);
        await sequenceAwaited.Task.WaitAsync(Timeout);

        harness.Acknowledged.ShouldBeEmpty();

        await harness.DeliverAsync(1);
        await harness.WaitUntilAcknowledgedAsync(1);

        // The reader moved on, while the message is acknowledged only once the sequence it started is processed
        harness.Acknowledged.ShouldBe([1]);

        sequenceProcessed.TrySetResult(true);
        await harness.WaitUntilAcknowledgedAsync(2);

        harness.Acknowledged.ShouldBe([1, 0]);
    }

    [Fact]
    public async Task Read_ShouldReplayMessageOnlyOnceStartedSequenceIsProcessed_WhenMessageIsRolledBackInTheMeantime()
    {
        await using ConsumerHarness harness = new();
        TaskCompletionSource<bool> sequenceAwaited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> sequenceProcessed = harness.CreateGate();
        TaskCompletionSource<bool> replayStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> releaseReplay = harness.CreateGate();
        IBrokerMessageIdentifier? identifier = null;
        ConcurrentQueue<int> failedAttempts = new();
        harness.Behavior.OnProcessing = async (context, _, attempt) =>
        {
            failedAttempts.Enqueue(context.Consumer.IncrementFailedAttempts(context.Envelope));

            if (attempt == 0)
            {
                identifier = context.Envelope.BrokerMessageIdentifier;
                context.SetSequence(CreateSequence(context, sequenceProcessed.Task, sequenceAwaited), true);

                return false;
            }

            replayStarted.TrySetResult(true);
            await releaseReplay.Task.WaitAsync(Timeout);

            return true;
        };
        await harness.ConnectAsync();
        await harness.DeliverAsync(0);
        await sequenceAwaited.Task.WaitAsync(Timeout);
        ChannelIncarnation incarnation = harness.Channels.Single().Incarnation.ShouldNotBeNull();

        await harness.Consumer.RollbackAsync(identifier.ShouldNotBeNull());
        await harness.Logger.WaitForAsync(record => record.Message.StartsWith(ReaderExitedMessage, StringComparison.Ordinal));

        // The reader exited, but the acknowledgment that awaits the sequence is still running
        await ShouldNotBeRestartedAsync(harness, incarnation);
        harness.Behavior.Processed.ShouldBe([0]);

        sequenceProcessed.TrySetResult(true);
        await replayStarted.Task.WaitAsync(Timeout);

        incarnation.Dead.IsCompleted.ShouldBeTrue();
        harness.Acknowledged.ShouldBeEmpty();

        // The late acknowledgment would have reset them
        failedAttempts.ShouldBe([1, 2]);

        releaseReplay.TrySetResult(true);
        await harness.WaitUntilAcknowledgedAsync(1);

        harness.Acknowledged.ShouldBe([0]);
        harness.Behavior.Processed.ShouldBe([0, 0]);
    }

    [Fact]
    public async Task Read_ShouldNotReplayMessage_WhenAcknowledgedAfterConsumerWasStopped()
    {
        await using ConsumerHarness harness = new();
        TaskCompletionSource<bool> sequenceAwaited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> sequenceProcessed = harness.CreateGate();
        harness.Behavior.OnProcessing = (context, number, _) =>
        {
            if (number != 0)
                return Task.FromResult(true);

            context.SetSequence(CreateSequence(context, sequenceProcessed.Task, sequenceAwaited), true);

            return Task.FromResult(false);
        };
        await harness.ConnectAsync();
        await harness.DeliverAsync(0);
        await sequenceAwaited.Task.WaitAsync(Timeout);

        await harness.Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);
        await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);
        await harness.DeliverAsync(1);
        sequenceProcessed.TrySetResult(true);
        await harness.WaitUntilAcknowledgedAsync(2);

        harness.Acknowledged.ShouldBe([0, 1]);
        harness.Behavior.Processed.ShouldBe([0, 1]);
    }

    [Fact]
    public async Task Read_ShouldLogFailedCheckForEachMessage_WhenManyAreAcknowledgedWithoutOutcome()
    {
        await using ConsumerHarness harness = new();

        // Not committed by the behavior, but by the reader, which knows nothing about them
        harness.Behavior.OnProcessing = (_, _, _) => Task.FromResult(false);
        await harness.ConnectAsync();

        await harness.DeliverAsync(0);
        await harness.DeliverAsync(1);
        await harness.WaitUntilAcknowledgedAsync(2);

        harness.Logger.GetMessages(IntegrationLogEvents.DeliveryCheckFailed.EventId.Id)
            .Count(message => message.Contains("without being resolved.", StringComparison.Ordinal))
            .ShouldBe(2);

        // There can be any number of them: the ledger keeps only the first one
        harness.Channels.Single().Incarnation.ShouldNotBeNull().Ledger.GetUnexplained().Count.ShouldBe(1);
    }

    // The outcome belongs to the previous incarnation
    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Disposing the harness stops the consumer, which awaits the processing")]
    public async Task Read_ShouldLogFailedCheck_WhenMessageResolvedBeforeReplayIsAcknowledgedWithoutOutcome()
    {
        await using ConsumerHarness harness = new();
        string messageId = "";
        harness.Behavior.OnProcessing = async (context, _, attempt) =>
        {
            IBrokerMessageIdentifier identifier = context.Envelope.BrokerMessageIdentifier;

            if (attempt > 0)
                return true;

            messageId = harness.GetConsumedMessage(identifier).Id;
            context.Incarnation.Ledger.Leave(identifier, DeliveryOutcome.Committed);
            await context.Consumer.RollbackAsync(identifier);

            return false;
        };
        await harness.ConnectAsync();

        await harness.DeliverAsync(0);
        await harness.WaitUntilAcknowledgedAsync(1);

        harness.Behavior.Processed.ShouldBe([0, 0]);
        harness.Logger.GetMessages(IntegrationLogEvents.DeliveryCheckFailed.EventId.Id).ShouldHaveSingleItem().ShouldContain(
            $"The message {messageId} is being acknowledged by {harness.Consumer.DisplayName} without being resolved.");
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Disposing the harness stops the consumer, which awaits the processing")]
    public async Task Read_ShouldLogFailedCheck_WhenUnresolvedMessageIsLost()
    {
        await using ConsumerHarness harness = new();
        TaskCompletionSource processed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        string messageId = "";
        harness.Behavior.OnProcessing = (context, _, _) =>
        {
            IBrokerMessageIdentifier identifier = context.Envelope.BrokerMessageIdentifier;
            messageId = identifier.ToVerboseLogString();
            context.Incarnation.Ledger.Leave(identifier, DeliveryOutcome.RolledBack);

            // Removed from the messages to be replayed, but not acknowledged
            ConsumedApplicationMessage message = harness.GetConsumedMessage(identifier);
            message.Channel.Acknowledged(message);
            context.BufferedChunk = new BufferedChunk();
            processed.TrySetResult();

            return Task.FromResult(false);
        };
        await harness.ConnectAsync();

        await harness.DeliverAsync(0);
        await processed.Task.WaitAsync(Timeout);

        (await StopAndGetFailedChecksAsync(harness, isFailureExpected: true)).ShouldHaveSingleItem().ShouldContain(
            $"The message {messageId}, and maybe others after it, is unresolved but isn't processed again by " +
            $"{harness.Consumer.DisplayName}.");
        harness.Acknowledged.ShouldBeEmpty();
    }

    [Fact]
    public async Task Read_ShouldLogFailedCheck_WhenMessageIsProcessedWithoutOutcome()
    {
        await using ConsumerHarness harness = new();
        string messageId = "";
        harness.Behavior.OnProcessing = (context, number, _) =>
        {
            if (number == 0)
                messageId = context.Envelope.BrokerMessageIdentifier.ToVerboseLogString();

            // Left unacknowledged by the reader
            context.BufferedChunk = new BufferedChunk();

            return Task.FromResult(false);
        };
        await harness.ConnectAsync();

        // The second message is read only once the reader is done with the first one, which otherwise could be released by the stop
        await harness.DeliverAsync(0);
        await harness.DeliverAsync(1);
        await AsyncTestingUtil.WaitAsync(() => harness.Behavior.Processed.Count == 2, Timeout);

        (await StopAndGetFailedChecksAsync(harness, isFailureExpected: true)).ShouldHaveSingleItem().ShouldContain(
            $"The message {messageId}, and maybe others after it, was processed by {harness.Consumer.DisplayName} without an outcome.");
        harness.Acknowledged.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Read_ShouldNotLogFailedCheck_WhenMessageIsReleasedByStop(bool isThrowing)
    {
        await using ConsumerHarness harness = new();
        TaskCompletionSource processing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> released = harness.CreateGate();
        harness.Behavior.OnProcessing = async (context, _, attempt) =>
        {
            if (attempt > 0)
            {
                context.Incarnation.Ledger.Leave(context.Envelope.BrokerMessageIdentifier, DeliveryOutcome.Committed);

                return true;
            }

            processing.TrySetResult();
            await released.Task.WaitAsync(Timeout);

            if (isThrowing)
                throw new OperationCanceledException();

            context.BufferedChunk = new BufferedChunk();

            return false;
        };
        await harness.ConnectAsync();
        await harness.DeliverAsync(0);
        await processing.Task.WaitAsync(Timeout);
        ChannelIncarnation incarnation = harness.Channels.Single().Incarnation.ShouldNotBeNull();

        await harness.Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);
        released.TrySetResult(true);
        await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);
        await incarnation.Dead.WaitAsync(Timeout);

        // Unresolved, but consumed again
        incarnation.Ledger.GetUnresolved().Count.ShouldBe(1);
        incarnation.Ledger.GetUnexplained().ShouldBeEmpty();

        await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);
        await harness.WaitUntilAcknowledgedAsync(1);

        harness.Behavior.Processed.ShouldBe([0, 0]);
        (await StopAndGetFailedChecksAsync(harness)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Read_ShouldLeaveMessageUnresolvedButExplained_WhenProcessingFails()
    {
        await using ConsumerHarness harness = new();
        harness.Behavior.OnProcessing = (_, _, _) => throw new InvalidOperationException("test");
        await harness.ConnectAsync();
        ChannelIncarnation incarnation = harness.Channels.Single().Incarnation.ShouldNotBeNull();

        await harness.DeliverAsync(0);
        await incarnation.Dead.WaitAsync(Timeout);

        incarnation.Ledger.GetUnresolved().Count.ShouldBe(1);
        incarnation.Ledger.GetUnexplained().ShouldBeEmpty();
    }

    [Fact]
    public async Task Read_ShouldLogFatalError_WhenAcknowledgmentAfterStartedSequenceFails()
    {
        await using ConsumerHarness harness = new(qualityOfServiceLevel: MqttQualityOfServiceLevel.ExactlyOnce);
        InvalidOperationException failure = new("Acknowledgment failed while still connected.");
        harness.FailAcknowledgment(0, failure);
        harness.Behavior.OnProcessing = (context, _, _) =>
        {
            context.SetSequence(CreateSequence(context, Task.CompletedTask), true);

            return Task.FromResult(false);
        };
        await harness.ConnectAsync();

        await harness.DeliverAsync(0);
        LogRecord fatalError = await harness.Logger.WaitForAsync(record => record.EventId == IntegrationLogEvents.ConsumerFatalError.EventId.Id);
        await AsyncTestingUtil.WaitAsync(() => harness.Client.Status == ClientStatus.Disconnected, Timeout);

        fatalError.Level.ShouldBe(LogLevel.Critical);
        fatalError.Exception.ShouldBeSameAs(failure);
        harness.Client.Status.ShouldBe(ClientStatus.Disconnected);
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
        await harness.Logger.WaitForAsync(record => record.Message.StartsWith("Reading channel 0", StringComparison.Ordinal));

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
                harness.Consumer.TryMarkTracked((MqttMessageIdentifier)context.Envelope.BrokerMessageIdentifier).ShouldBeTrue();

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
    public async Task Read_ShouldDisconnect_WhenAcknowledgmentOfMessageReplayedAfterRestartFails()
    {
        await using ConsumerHarness harness = new(qualityOfServiceLevel: MqttQualityOfServiceLevel.ExactlyOnce);
        TaskCompletionSource<bool> stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IBrokerMessageIdentifier? identifier = null;
        harness.FailAcknowledgment(0, new InvalidOperationException("Acknowledgment failed while still connected."));
        harness.Behavior.OnProcessing = async (context, number, attempt) =>
        {
            if (number != 0)
                return true;

            // Added to a sequence, which commits it later
            identifier = context.Envelope.BrokerMessageIdentifier;
            harness.Consumer.TryMarkTracked((MqttMessageIdentifier)identifier).ShouldBeTrue();

            if (attempt == 0)
            {
                await context.Consumer.StopAsync(false);
                stopped.TrySetResult(true);
            }

            return false;
        };
        await harness.ConnectAsync();
        await harness.DeliverAsync(0);
        await stopped.Task.WaitAsync(Timeout);
        await harness.Logger.WaitForAsync(record => record.Message.StartsWith(ReaderExitedMessage, StringComparison.Ordinal));
        await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);

        // The reader moved past the replayed message
        await harness.DeliverAsync(1);
        await harness.WaitUntilAcknowledgedAsync(1);
        harness.Behavior.Processed.ShouldBe([0, 0, 1]);

        // The message now belongs to the current processing, which can stop the consumer
        await Should.ThrowAsync<InvalidOperationException>(
            () => harness.Consumer.CommitAsync(identifier.ShouldNotBeNull()).AsTask().WaitAsync(Timeout));
        await AsyncTestingUtil.WaitAsync(() => harness.Client.Status == ClientStatus.Disconnected, Timeout);

        harness.Client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Disposing the harness stops the consumer, which awaits the processing and clears the log callback first")]
    public async Task Commit_ShouldDisconnect_WhenAcknowledgmentOfBufferedChunkFailsWhileWaitingForNextChunk()
    {
        await using ConsumerHarness harness = new(qualityOfServiceLevel: MqttQualityOfServiceLevel.ExactlyOnce);
        TaskCompletionSource<ConsumedApplicationMessage> processed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.FailAcknowledgment(0, new InvalidOperationException("Acknowledgment failed while still connected."));
        harness.Behavior.OnProcessing = (context, _, _) =>
        {
            context.BufferedChunk = new BufferedChunk();
            processed.TrySetResult(harness.GetConsumedMessage(context.Envelope.BrokerMessageIdentifier));

            return Task.FromResult(false);
        };
        await harness.ConnectAsync();
        await harness.DeliverAsync(0);
        ConsumedApplicationMessage message = await processed.Task.WaitAsync(Timeout);

        // The reader moved past the chunk, hence it doesn't observe its failure
        await AsyncTestingUtil.WaitAsync(() => message.IsDeferred, Timeout);
        message.IsDeferred.ShouldBeTrue();
        await Should.ThrowAsync<InvalidOperationException>(
            () => harness.Consumer.CommitAsync(new MqttMessageIdentifier("channels-test", message.Id)).AsTask().WaitAsync(Timeout));

        await AsyncTestingUtil.WaitAsync(() => harness.Client.Status == ClientStatus.Disconnected, Timeout);
        harness.Client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Disposing the harness stops the consumer, which awaits the processing and clears the log callback first")]
    public async Task Commit_ShouldNotDisconnect_WhenAcknowledgmentOfSequenceMessageFailsAfterConsumerWasRestarted()
    {
        await using ConsumerHarness harness = new(qualityOfServiceLevel: MqttQualityOfServiceLevel.ExactlyOnce);
        TaskCompletionSource<bool> releaseAcknowledgment = harness.BlockAcknowledgment(0);
        IBrokerMessageIdentifier? identifier = null;
        harness.FailAcknowledgment(0, new InvalidOperationException("Acknowledgment failed while still connected."));
        harness.Behavior.OnProcessing = (context, number, _) =>
        {
            if (number != 0)
                return Task.FromResult(true);

            // Added to a sequence, which commits it later
            identifier = context.Envelope.BrokerMessageIdentifier;
            harness.Consumer.TryMarkTracked((MqttMessageIdentifier)identifier).ShouldBeTrue();

            return Task.FromResult(false);
        };
        await harness.ConnectAsync();
        await harness.DeliverAsync(0);

        // The reader moved past the message, hence it doesn't observe its failure
        await harness.DeliverAsync(1);
        await harness.WaitUntilAcknowledgedAsync(1);
        Task committing = harness.Consumer.CommitAsync(identifier.ShouldNotBeNull()).AsTask();

        await harness.Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);
        await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);
        releaseAcknowledgment.TrySetResult(true);
        await Should.ThrowAsync<InvalidOperationException>(committing.WaitAsync(Timeout));

        await harness.Logger.WaitForAsync(record => record.Message.StartsWith("Ignoring the stop request", StringComparison.Ordinal));
        await harness.DeliverAsync(2);
        await harness.WaitUntilAcknowledgedAsync(2);
        harness.Client.Status.ShouldBe(ClientStatus.Initialized);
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
                harness.Consumer.TryMarkTracked((MqttMessageIdentifier)identifier).ShouldBeTrue();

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
    public async Task Read_ShouldNotAcknowledgeMessage_WhenPreviousMessageIsRolledBackWhileProcessing()
    {
        await using ConsumerHarness harness = new();
        ConsumerChannel channel = harness.Channels.Single();
        ConsumedApplicationMessage? trackedMessage = null;
        ConsumedApplicationMessage? acknowledgingMessage = null;
        harness.Behavior.OnProcessing = (context, number, attempt) =>
        {
            if (attempt > 0)
                return Task.FromResult(true);

            ConsumedApplicationMessage message = harness.GetConsumedMessage(context.Envelope.BrokerMessageIdentifier);

            if (number == 0)
            {
                trackedMessage = message;
                harness.Consumer.TryMarkTracked((MqttMessageIdentifier)context.Envelope.BrokerMessageIdentifier).ShouldBeTrue();

                return Task.FromResult(false);
            }

            // Committed by another sequence while the sequence of the previous message is rolled back
            acknowledgingMessage = message;
            channel.BeginAcknowledgment(message).ShouldBeTrue();
            harness.ChannelsManager.Rollback(channel, [trackedMessage.ShouldNotBeNull()]);

            return Task.FromResult(false);
        };
        await harness.ConnectAsync();

        await harness.DeliverAsync(0);
        await harness.DeliverAsync(1);
        await harness.WaitUntilAcknowledgedAsync(1);

        // The acknowledgment of the second message is left to that sequence
        harness.Acknowledged.ShouldBe([0]);
        harness.Behavior.Processed.ShouldBe([0, 1, 0]);
        acknowledgingMessage.ShouldNotBeNull().IsReplayPending.ShouldBeFalse();
        channel.IsPending(acknowledgingMessage).ShouldBeTrue();
    }

    [Fact]
    public async Task Rollback_ShouldEndIncarnationBeforeMarkingMessages()
    {
        await using ConsumerHarness harness = new();
        ConsumerChannel channel = harness.Channels.Single();
        ConsumedApplicationMessage message = await harness.DeliverTrackedMessageAsync(0);
        ChannelIncarnation incarnation = channel.Incarnation.ShouldNotBeNull();
        ObservedChunks chunks = new([message], () => (incarnation.IsEnding, message.IsReplayPending));
        channel.SetChunks(chunks);

        harness.ChannelsManager.Rollback(channel, [message]);

        // The processing continues once the message is marked: a cancellation must be attributed to the ending from then on
        chunks.Observed.ShouldBe([(true, false)]);
        await harness.WaitUntilAcknowledgedAsync(1);
        harness.Behavior.Processed.ShouldBe([0, 0]);
    }

    [Fact]
    public async Task Rollback_ShouldKeepReading_WhenMessageIsNotPending()
    {
        await using ConsumerHarness harness = new();
        ConsumerChannel channel = harness.Channels.Single();
        ConsumedApplicationMessage message = await harness.DeliverTrackedMessageAsync(0);
        ChannelIncarnation incarnation = channel.Incarnation.ShouldNotBeNull();
        await harness.Consumer.CommitAsync(new MqttMessageIdentifier("channels-test", message.Id)).AsTask().WaitAsync(Timeout);

        harness.ChannelsManager.Rollback(channel, [message]);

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
                    harness.ChannelsManager.Rollback(channel, [message]);
                    break;
                case "two rollbacks":
                    harness.ChannelsManager.Rollback(channel, [message]);
                    harness.ChannelsManager.Rollback(channel, [message]);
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
            harness.ChannelsManager.Rollback(channel, [nextMessage]);

        harness.ChannelsManager.Rollback(channel, [message]);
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
            harness.ChannelsManager.Rollback(channel, [message]);
            await harness.WaitUntilAcknowledgedAsync(1);
        }

        ChannelIncarnation incarnation = channel.Incarnation.ShouldNotBeNull();
        TaskCompletionSource<bool> releaseTask = harness.CreateGate();
        incarnation.RunAsync(() => releaseTask.Task).FireAndForget();

        if (scenario == "rolled back while stopping")
        {
            // Held once the processing requested the stop (e.g. because it failed), before it ends the incarnation
            using LogGate consumerStop = harness.Logger.HoldNext("Stopping consumer...");
            incarnation.RequestStop();
            await consumerStop.Reached.WaitAsync(Timeout);
            incarnation.IsStopRequested.ShouldBeTrue();
            incarnation.IsEnding.ShouldBeFalse();

            harness.ChannelsManager.Rollback(channel, [message]);
            consumerStop.Release();
        }

        await harness.Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);

        if (scenario == "rolled back by stop")
            harness.ChannelsManager.Rollback(channel, [message]);

        releaseTask.TrySetResult(true);
        await incarnation.Dead.WaitAsync(Timeout);
        await Task.Delay(50);

        channel.Incarnation.ShouldBeSameAs(incarnation);
        harness.Logger.Count(RestartSkippedMessage).ShouldBe(0);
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
            harness.ChannelsManager.Rollback(channel, [message]);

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
            harness.ChannelsManager.Rollback(channel, [message]);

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
        harness.ChannelsManager.Rollback(channel, [message]);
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

        harness.ChannelsManager.Rollback(channel, [message]);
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
        ConsumerChannel channel = harness.Channels.Single();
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

        harness.ChannelsManager.Rollback(channel, [message]);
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
        await harness.WaitUntilAcknowledgedAsync(1);
        harness.Acknowledged.ShouldBe([1]);

        releaseTask.TrySetResult(true);
        await harness.WaitUntilAcknowledgedAsync(2);
        harness.Acknowledged.ShouldBe([1, 0]);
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
    [InlineData(false)]
    [InlineData(true)]
    public async Task StartReading_ShouldReadAgainFromCompletedChannel_WhenClientDoesNotDisconnect(bool isStopped)
    {
        await using ConsumerHarness harness = new();
        ConsumedApplicationMessage message = await harness.DeliverTrackedMessageAsync(0);

        // As done when the client is disconnecting, which can fail
        if (isStopped)
        {
            await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);
            await harness.DeliverAsync(1);
            harness.ChannelsManager.CompleteAll();
            await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);
            await harness.WaitUntilAcknowledgedAsync(2);
        }
        else
        {
            harness.ChannelsManager.CompleteAll();
            await harness.WaitUntilAcknowledgedAsync(1);
            await harness.DeliverAsync(1);
            await harness.WaitUntilAcknowledgedAsync(2);
        }

        harness.Behavior.Processed.ShouldBe([0, 0, 1]);
        harness.Acknowledged.ShouldBe([0, 1]);
        message.Channel.IsPending(message).ShouldBeFalse();

        // The next reader would otherwise find the channel completed and exit at once, again and again
        harness.Logger.Count(ReaderStartingMessage).ShouldBe(2);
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

        harness.ChannelsManager.TryEndSession(1, out CancellationToken processingToken, out Task processing).ShouldBeTrue();
        processingToken.IsCancellationRequested.ShouldBeTrue();

        if (startedWhen == "before stopping")
            await RestartAsync();

        if (startedWhen == "while ending")
        {
            harness.ChannelsManager.StopReading();
            await RestartAsync();
        }

        processing.IsCompleted.ShouldBeFalse();
        releaseTask.TrySetResult(true);
        await processing.WaitAsync(Timeout);

        if (startedWhen == "once dead")
            await RestartAsync();

        // Give the restart the time to run: nothing is started until the next session is opened
        await ShouldNotBeRestartedAsync(harness, incarnation);
        channel.IsPending(message).ShouldBeTrue();
        harness.ChannelsManager.DiscardEndedSession(() => isDiscarded = true);
        isDiscarded.ShouldBeTrue();
        channel.IsPending(message).ShouldBeFalse();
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
        harness.ChannelsManager.TryEndSession(1, out _, out _).ShouldBeFalse();
        harness.ChannelsManager.TryEndSession(2, out _, out _).ShouldBeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TryEndSession_ShouldDoNothing_WhenSessionIsNotOpenAnymore(bool isNextSessionOpen)
    {
        await using ConsumerHarness harness = new();
        await harness.ConnectAsync();
        harness.ChannelsManager.CloseSession(() => { });

        if (isNextSessionOpen)
            harness.ChannelsManager.OpenSession(2);

        harness.ChannelsManager.TryEndSession(1, out CancellationToken processingToken, out Task processing).ShouldBeFalse();

        processingToken.CanBeCanceled.ShouldBeFalse();
        processing.IsCompletedSuccessfully.ShouldBeTrue();
        harness.Consumer.StatusInfo.Status.ShouldNotBe(ConsumerStatus.Stopped);
    }

    [Fact]
    public async Task DiscardEndedSession_ShouldKeepMessages_WhenNextSessionIsOpen()
    {
        await using ConsumerHarness harness = new();
        ConsumerChannel channel = harness.Channels.Single();
        await harness.ConnectAsync();
        harness.ChannelsManager.TryEndSession(1, out _, out Task processing).ShouldBeTrue();
        await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);
        await processing.WaitAsync(Timeout);
        harness.ChannelsManager.OpenSession(2);
        await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);
        ConsumedApplicationMessage message = await harness.DeliverTrackedMessageAsync(0, false);

        // The loss of the first connection is handled late
        harness.ChannelsManager.DiscardEndedSession(() => throw new InvalidOperationException("Not expected."));

        channel.IsPending(message).ShouldBeTrue();
        channel.IsEnding.ShouldBeFalse();
    }

    [Fact]
    public async Task CloseSession_ShouldDiscardMessagesAndIgnoreTheOnesReceivedLater()
    {
        await using ConsumerHarness harness = new();
        ConsumerChannel channel = harness.Channels.Single();
        ConsumedApplicationMessage message = await harness.DeliverTrackedMessageAsync(0);
        await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);
        bool isDiscarded = false;

        harness.ChannelsManager.CloseSession(() => isDiscarded = true);

        isDiscarded.ShouldBeTrue();
        channel.IsPending(message).ShouldBeFalse();
        await harness.DeliverMoreThanBufferedAsync();
        await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);
        harness.Channels.Single().IsEnding.ShouldBeTrue();

        harness.ChannelsManager.OpenSession(2);
        await harness.DeliverAsync(2);
        await harness.WaitUntilAcknowledgedAsync(1);
        harness.Behavior.Processed.ShouldBe([0, 2]);
    }

    [Fact]
    public async Task ConnectionLost_ShouldForgetUnresolvedMessages()
    {
        await using ConsumerHarness harness = new();
        await harness.DeliverTrackedMessageAsync(0);
        harness.InProcessingMessages.Count.ShouldBe(1);

        harness.LoseConnection();
        await harness.Reconnected.Task.WaitAsync(Timeout);

        harness.InProcessingMessages.ShouldBeEmpty();
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Disposing the harness stops the consumer, which awaits the processing and clears the log callback first")]
    public async Task ConnectionLost_ShouldPreventAcknowledgmentOfPreviousSession_WhenCommitIsInProgress()
    {
        await using ConsumerHarness harness = new();
        ConcurrentQueue<IBrokerMessageIdentifier> identifiers = new();
        harness.Behavior.OnProcessing = (context, _, _) =>
        {
            harness.Consumer.TryMarkTracked((MqttMessageIdentifier)context.Envelope.BrokerMessageIdentifier).ShouldBeTrue();
            identifiers.Enqueue(context.Envelope.BrokerMessageIdentifier);

            return Task.FromResult(false);
        };
        await harness.ConnectAsync();
        TaskCompletionSource<bool> releaseAcknowledgment = harness.BlockAcknowledgment(0);
        await harness.DeliverAsync(0);
        await harness.DeliverAsync(1);
        await AsyncTestingUtil.WaitAsync(() => identifiers.Count == 2, Timeout);

        // Not part of the processing, which the end of the session waits for
        Task committing = harness.Consumer.CommitAsync([.. identifiers]).AsTask();
        harness.LoseConnection();
        await harness.Reconnected.Task.WaitAsync(Timeout);
        committing.IsCompleted.ShouldBeFalse();

        releaseAcknowledgment.TrySetResult(true);
        await committing.WaitAsync(Timeout);

        harness.Acknowledged.ShouldBe([0]);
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
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The disconnection is awaited before the harness is disposed")]
    public async Task DisconnectAsync_ShouldKeepMessagesReceivedMeanwhile_WhenItFails()
    {
        await using ConsumerHarness harness = new();
        TaskCompletionSource<bool> releaseDisconnection = harness.CreateGate();
        bool isFailing = true;
        harness.Client.Disconnecting.AddHandler(async _ =>
        {
            await releaseDisconnection.Task;

            // Only once, for the harness to disconnect the client when disposed
            if (isFailing)
            {
                isFailing = false;
                throw new InvalidOperationException("The disconnection failed.");
            }
        });
        await harness.ConnectAsync();

        Task disconnecting = harness.Client.DisconnectAsync().AsTask();
        await harness.DeliverAsync(0).WaitAsync(Timeout);
        harness.Received.Single().ProcessingFailed.ShouldBeFalse();

        releaseDisconnection.SetResult(true);
        await Should.ThrowAsync<AggregateException>(disconnecting.WaitAsync(Timeout));
        harness.Behavior.Processed.ShouldBeEmpty();

        await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);

        await harness.WaitUntilAcknowledgedAsync(1);
        harness.Behavior.Processed.ShouldBe([0]);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToModifiedClosure", Justification = "The change is meant to be seen")]
    public async Task DisconnectAsync_ShouldDiscardMessagesReceivedMeanwhile_WhenItFailsAndConnectionIsLost()
    {
        await using ConsumerHarness harness = new();
        TaskCompletionSource<bool> releaseDisconnection = harness.CreateGate();
        bool isFailing = true;
        harness.Client.Disconnecting.AddHandler(async _ =>
        {
            await releaseDisconnection.Task;

            if (isFailing)
                throw new InvalidOperationException("The disconnection failed.");
        });
        await harness.ConnectAsync();

        Task disconnecting = harness.Client.DisconnectAsync().AsTask();
        await harness.DeliverAsync(0).WaitAsync(Timeout);
        harness.LoseConnection();
        releaseDisconnection.SetResult(true);
        await Should.ThrowAsync<AggregateException>(disconnecting.WaitAsync(Timeout));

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
    public async Task Dispose_ShouldRemoveSessionHandlers()
    {
        await using ConsumerHarness harness = new();
        ConsumedApplicationMessage message = await harness.DeliverTrackedMessageAsync(0);
        harness.Consumer.Dispose();

        await harness.Client.ConnectionLost.InvokeAsync(1).AsTask().WaitAsync(Timeout);
        await harness.Client.SessionOpening.InvokeAsync(2).AsTask().WaitAsync(Timeout);
        await harness.Client.ConnectionClosed.InvokeAsync(harness.Client).AsTask().WaitAsync(Timeout);

        message.Channel.IsPending(message).ShouldBeTrue();
        harness.ChannelsManager.TryEndSession(1, out _, out _).ShouldBeTrue();
    }

    [Fact]
    public async Task ConnectionLost_ShouldStartConsumerAgain_WhenHandledTwice()
    {
        await using ConsumerHarness harness = new();
        ConsumedApplicationMessage message = await harness.DeliverTrackedMessageAsync(0);
        TaskCompletionSource<bool> releaseTask = harness.CreateGate();
        harness.Channels.Single().Incarnation.ShouldNotBeNull().RunAsync(() => releaseTask.Task).FireAndForget();

        Task firstHandling = harness.Client.ConnectionLost.InvokeAsync(1).AsTask();
        await harness.Client.ConnectionLost.InvokeAsync(1).AsTask().WaitAsync(Timeout);
        firstHandling.IsCompleted.ShouldBeFalse();
        releaseTask.TrySetResult(true);
        await firstHandling.WaitAsync(Timeout);

        message.Channel.IsPending(message).ShouldBeFalse();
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

    // Leaves a restart started too early the time to run
    private static async Task ShouldNotBeRestartedAsync(ConsumerHarness harness, ChannelIncarnation incarnation)
    {
        await Task.Delay(50);

        harness.Channels[0].Incarnation.ShouldBeSameAs(incarnation);
        harness.Logger.Count(ReaderStartingMessage).ShouldBe(1);
    }

    private static ISequence CreateSequence(
        ConsumerPipelineContext context,
        Task processingTask,
        TaskCompletionSource<bool>? awaited = null,
        bool isPending = true)
    {
        ConsumerPipelineContext sequenceContext = context.Clone();
        sequenceContext.ProcessingTask = processingTask;

        ISequence sequence = Substitute.For<ISequence>();
        sequence.SequenceId.Returns(Guid.NewGuid().ToString("N"));
        sequence.IsPending.Returns(isPending);
        sequence.Context.Returns(_ =>
        {
            awaited?.TrySetResult(true);

            return sequenceContext;
        });

        return sequence;
    }

    // The checks of the ended incarnation are logged after it's reported as dead, while a stop doesn't wait for them
    private static async Task<IReadOnlyList<string>> StopAndGetFailedChecksAsync(ConsumerHarness harness, bool isFailureExpected = false)
    {
        await harness.Consumer.StopAsync().AsTask().WaitAsync(Timeout);
        await AsyncTestingUtil.WaitAsync(
            () => harness.Logger.Count(IntegrationLogEvents.DeliveryCheckFailed.EventId.Id) > 0,
            isFailureExpected ? Timeout : TimeSpan.FromMilliseconds(200));

        return harness.Logger.GetMessages(IntegrationLogEvents.DeliveryCheckFailed.EventId.Id);
    }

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

        private readonly ConcurrentQueue<TaskCompletionSource<bool>> _gates = new();

        private readonly ConcurrentDictionary<int, Exception> _acknowledgmentFailures = new();

        private readonly ConcurrentDictionary<int, Task> _acknowledgmentGates = new();

        private TaskCompletionSource<bool> _subscribed = new(TaskCreationOptions.RunContinuationsAsynchronously);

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

            MqttClientConfiguration configuration = new MqttClientConfigurationBuilder(Substitute.For<IServiceProvider>())
                .ConnectViaTcp("channels-test-broker")
                .WithClientId("channels-test")
                .UseProtocolVersion(protocolVersion)
                .EnableParallelProcessing(degreeOfParallelism)
                .Consume<TestEventOne>(endpoint => endpoint.ConsumeFrom("topic"))
                .Build();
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
        }

        public MqttClientWrapper Client { get; }

        public MqttConsumer Consumer { get; }

        public ConsumerChannelsManager ChannelsManager { get; }

        public IReadOnlyList<ConsumerChannel> Channels { get; }

        public ConcurrentDictionary<string, ConsumedApplicationMessage> InProcessingMessages =>
            GetFieldValue<ConcurrentDictionary<string, ConsumedApplicationMessage>>(Consumer, typeof(MqttConsumer), "_inProcessingMessages");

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

        public TaskCompletionSource<bool> BlockAcknowledgment(int number)
        {
            TaskCompletionSource<bool> gate = CreateGate();
            _acknowledgmentGates[number] = gate.Task;

            return gate;
        }

        public ConsumedApplicationMessage GetConsumedMessage(IBrokerMessageIdentifier identifier) =>
            InProcessingMessages[identifier.ShouldBeOfType<MqttMessageIdentifier>().MessageId];

        public async Task ConnectAsync()
        {
            _subscribed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            await Client.ConnectAsync().AsTask().WaitAsync(Timeout);
            await _subscribed.Task.WaitAsync(Timeout);
        }

        // Tracked like the message of a sequence, which nothing commits: it's committed when it's replayed, as are the other messages
        public async Task<ConsumedApplicationMessage> DeliverTrackedMessageAsync(byte number, bool connect = true)
        {
            TaskCompletionSource<ConsumedApplicationMessage> processed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Behavior.OnProcessing = (context, processedNumber, attempt) =>
            {
                if (processedNumber != number || attempt > 0)
                    return Task.FromResult(true);

                Consumer.TryMarkTracked((MqttMessageIdentifier)context.Envelope.BrokerMessageIdentifier).ShouldBeTrue();
                processed.TrySetResult(GetConsumedMessage(context.Envelope.BrokerMessageIdentifier));

                return Task.FromResult(false);
            };

            if (connect)
                await ConnectAsync();

            await DeliverAsync(number);
            ConsumedApplicationMessage message = await processed.Task.WaitAsync(Timeout);

            // Until the reader moved past it
            await AsyncTestingUtil.WaitAsync(() => message.IsDeferred, Timeout);
            message.IsDeferred.ShouldBeTrue();

            return message;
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

        public Task DeliverAsync(byte number, IReadOnlyDictionary<string, string> headers)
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
                    UserProperties = userProperties.Count > 0 ? userProperties : null
                },
                new MqttPublishPacket { QualityOfServiceLevel = _qualityOfServiceLevel },
                async (_, _) =>
                {
                    if (_acknowledgmentGates.TryGetValue(number, out Task? gate))
                        await gate.WaitAsync(Timeout, CancellationToken.None);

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

    // Blocks the thread that enumerates the chunks, to run another one in the meantime
    private sealed class GatedChunks : IReadOnlyList<ConsumedApplicationMessage>, IDisposable
    {
        private readonly IReadOnlyList<ConsumedApplicationMessage> _chunks;

        private readonly TaskCompletionSource _blocked = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly ManualResetEventSlim _released = new();

        private int _isNextEnumerationBlocked;

        public GatedChunks(IReadOnlyList<ConsumedApplicationMessage> chunks)
        {
            _chunks = chunks;
        }

        public Task Blocked => _blocked.Task;

        public int Count => _chunks.Count;

        public ConsumedApplicationMessage this[int index] => _chunks[index];

        public void BlockNextEnumeration() => Interlocked.Exchange(ref _isNextEnumerationBlocked, 1);

        public void Release() => _released.Set();

        public IEnumerator<ConsumedApplicationMessage> GetEnumerator()
        {
            if (Interlocked.Exchange(ref _isNextEnumerationBlocked, 0) == 1)
            {
                _blocked.TrySetResult();
                _released.Wait(Timeout).ShouldBeTrue();
            }

            return _chunks.GetEnumerator();
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        public void Dispose() => _released.Dispose();
    }

    // Records the observed value when the first chunk is accessed
    private sealed class ObservedChunks : IReadOnlyList<ConsumedApplicationMessage>
    {
        private readonly IReadOnlyList<ConsumedApplicationMessage> _chunks;

        private readonly Func<(bool IsEnding, bool IsReplayPending)> _observe;

        public ObservedChunks(IReadOnlyList<ConsumedApplicationMessage> chunks, Func<(bool IsEnding, bool IsReplayPending)> observe)
        {
            _chunks = chunks;
            _observe = observe;
        }

        public ConcurrentQueue<(bool IsEnding, bool IsReplayPending)> Observed { get; } = new();

        public int Count => _chunks.Count;

        public ConsumedApplicationMessage this[int index]
        {
            get
            {
                Observed.Enqueue(_observe());

                return _chunks[index];
            }
        }

        public IEnumerator<ConsumedApplicationMessage> GetEnumerator() => _chunks.GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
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

        public async ValueTask HandleAsync(ConsumerPipelineContext context, ConsumerBehaviorHandler next, CancellationToken cancellationToken)
        {
            using (context)
            {
                int number = context.Envelope.RawMessage.ShouldNotBeNull().ReadByte();
                int attempt = _attempts.AddOrUpdate(number, 0, (_, previousAttempt) => previousAttempt + 1);
                Processed.Enqueue(number);
                ChannelIds[number] = _harness.GetConsumedMessage(context.Envelope.BrokerMessageIdentifier).Channel.Id;

                bool isCommitted = OnProcessing == null || await OnProcessing(context, number, attempt);

                if (isCommitted)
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
