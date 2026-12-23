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

    private const string StartIgnoredMessage = "Ignoring processing loop startup of channel 0";

    private const string ReaderCanceledMessage = "Exiting processing loop of channel 0 (operation canceled)";

    private const string ReaderStartingMessage = "Starting processing loop of channel 0";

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

        // The acknowledgment is pending besides the reader itself
        harness.Channels.Single().Incarnation.ShouldNotBeNull().GetPendingTasks().Count.ShouldBe(2);

        sequenceProcessed.TrySetResult(true);
        await harness.WaitUntilAcknowledgedAsync(2);

        harness.Acknowledged.ShouldBe([1, 0]);
    }

    [Fact]
    public async Task Read_ShouldNotAcknowledgeMessageAfterStartedSequenceIsProcessed_WhenMessageIsReplayedInTheMeantime()
    {
        await using ConsumerHarness harness = new();
        TaskCompletionSource<bool> sequenceAwaited = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // Completed synchronously, to run the acknowledgment awaiting the sequence before checking that it didn't acknowledge
        TaskCompletionSource<bool> sequenceProcessed = new();
        TaskCompletionSource<bool> replayStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> releaseReplay = harness.CreateGate();
        IBrokerMessageIdentifier? identifier = null;
        harness.Behavior.OnProcessing = async (context, _, attempt) =>
        {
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

        await harness.Consumer.RollbackAsync(identifier.ShouldNotBeNull());
        await replayStarted.Task.WaitAsync(Timeout);
        sequenceProcessed.TrySetResult(true);

        // The replay commits the message: the late acknowledgment of the first attempt would acknowledge it before it's processed (give it
        // the time to run, if it doesn't run inline)
        await Task.Delay(TimeSpan.FromMilliseconds(200));

        harness.Acknowledged.ShouldBeEmpty();

        releaseReplay.TrySetResult(true);
        await harness.WaitUntilAcknowledgedAsync(1);

        harness.Acknowledged.ShouldBe([0]);
        harness.Behavior.Processed.ShouldBe([0, 0]);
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
    public async Task Read_ShouldPutBackMessage_WhenStopIsRequestedWhileWaitingForIt()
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
            await channel.ReadTask.WaitAsync(Timeout);

            channel.IsReadCanceled.ShouldBeFalse();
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

    [Theory]
    [InlineData("Stopping processing loop of channel")]
    [InlineData("Stopping consumer...")]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Disposing the harness stops the consumer and clears the log callback first")]
    public async Task ConnectionLost_ShouldReconnectAndStartConsumer_WhenStopIsRequestedWhileStopping(string heldStep)
    {
        await using ConsumerHarness harness = new();
        using ManualResetEventSlim releaseConsumerStop = new();
        await harness.ConnectAsync();
        CancellationToken processingToken = harness.Consumer.RequestHandler.ProcessingToken;

        // The stop caused by the lost connection is held, before it completes
        harness.Logger.OnLog = record =>
        {
            if (record.Message.StartsWith(heldStep, StringComparison.Ordinal))
                releaseConsumerStop.Wait(Timeout);
        };

        try
        {
            harness.LoseConnection();
            await harness.Logger.WaitForAsync(record => record.Message.StartsWith(heldStep, StringComparison.Ordinal));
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
    public async Task Read_ShouldPutBackMessageAndReplayItWhenStartedAgain_WhenConsumerIsStoppedWhileProcessing(bool isTracked)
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
        await harness.Logger.WaitForAsync(record => record.Message.StartsWith(ReaderCanceledMessage, StringComparison.Ordinal));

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
        await harness.Logger.WaitForAsync(record => record.Message.StartsWith(ReaderCanceledMessage, StringComparison.Ordinal));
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
    public async Task Read_ShouldPutBackMessageAndReplayIt_WhenLaterMessageIsRolledBackWhileProcessing()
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
    public async Task Read_ShouldStopWithoutAcknowledgingMessage_WhenRestartIsRequestedWhileProcessing()
    {
        await using ConsumerHarness harness = new();
        ConsumerChannel channel = harness.Channels.Single();
        ConsumedApplicationMessage? trackedMessage = null;
        ConsumedApplicationMessage? acknowledgingMessage = null;
        harness.Behavior.OnProcessing = (context, number, _) =>
        {
            ConsumedApplicationMessage message = harness.GetConsumedMessage(context.Envelope.BrokerMessageIdentifier);

            if (number == 0)
            {
                trackedMessage = message;
                harness.Consumer.TryMarkTracked((MqttMessageIdentifier)context.Envelope.BrokerMessageIdentifier).ShouldBeTrue();

                return Task.FromResult(false);
            }

            // Committed by another sequence while the sequence of the previous message is rolled back, without restarting the reader yet
            acknowledgingMessage = message;
            channel.BeginAcknowledgment(message).ShouldBeTrue();
            channel.Rollback([trackedMessage.ShouldNotBeNull()]).ShouldBeTrue();

            return Task.FromResult(false);
        };
        await harness.ConnectAsync();

        await harness.DeliverAsync(0);
        await harness.DeliverAsync(1);
        await harness.Logger.WaitForAsync(record => record.Message.StartsWith(ReaderCanceledMessage, StringComparison.Ordinal));

        harness.Acknowledged.ShouldBeEmpty();
        channel.IsRestartPending.ShouldBeTrue();
        trackedMessage.ShouldNotBeNull().IsReplayPending.ShouldBeTrue();
        acknowledgingMessage.ShouldNotBeNull().IsReplayPending.ShouldBeFalse();
        channel.IsPending(acknowledgingMessage).ShouldBeTrue();
    }

    [Fact]
    public async Task RestartReading_ShouldSkipRestartAndKeepRequests_WhenConsumerIsNotRunning()
    {
        await using ConsumerHarness harness = new();
        ConsumerChannel channel = harness.Channels.Single();

        // Read as a reader would, while the consumer isn't started
        await harness.DeliverAsync(0);
        ConsumedApplicationMessage message = await channel.ReadNextAsync().AsTask().WaitAsync(Timeout);
        channel.Defer(message, out _).ShouldBe(ConsumerChannel.PendingState.Untracked);
        channel.Rollback([message]).ShouldBeTrue();

        harness.ChannelsManager.RestartReading(channel);
        await harness.Logger.WaitForAsync(record => record.Message.StartsWith(RestartSkippedMessage, StringComparison.Ordinal));

        channel.GetRestartRequestsCount().ShouldBe(1);
        channel.IsReadCanceled.ShouldBeFalse();
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Disposing the harness stops the consumer, which awaits the processing and clears the log callback first")]
    public async Task RestartReading_ShouldSkipRestartAndKeepRequestsOfRestartedReader_WhenStoppedBeforeRestartBegins()
    {
        using ManualResetEventSlim readerRestarted = new();
        await using ConsumerHarness harness = new();
        ConsumerChannel channel = harness.Channels.Single();
        TaskCompletionSource<bool> firstReadCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ConsumedApplicationMessage? message = null;
        int startedReaders = 0;
        int channelReads = 0;

        // The second read starts only once the reader moved past the deferred message, which the stop can no longer put back
        harness.Logger.OnLog = record =>
        {
            if (record.Message.StartsWith(ReaderStartingMessage, StringComparison.Ordinal) && Interlocked.Increment(ref startedReaders) == 2)
                readerRestarted.Set();
            else if (record.Message.StartsWith("Reading channel 0", StringComparison.Ordinal) && Interlocked.Increment(ref channelReads) == 2)
                firstReadCompleted.TrySetResult(true);
        };

        harness.Behavior.OnProcessing = (context, _, attempt) =>
        {
            if (attempt > 0)
                return Task.FromResult(true);

            message = harness.GetConsumedMessage(context.Envelope.BrokerMessageIdentifier);
            harness.Consumer.TryMarkTracked((MqttMessageIdentifier)context.Envelope.BrokerMessageIdentifier).ShouldBeTrue();

            return Task.FromResult(false);
        };
        await harness.ConnectAsync();
        await harness.DeliverAsync(0);
        await firstReadCompleted.Task.WaitAsync(Timeout);
        message.ShouldNotBeNull().IsDeferred.ShouldBeTrue();
        Task stopTask;

        // Held to keep the restart from starting until the reader was stopped, started again and a later rollback requested its own
        // restart, which is left to that restart. The stop is completed before starting the reader again, otherwise it could await the
        // restarted reader.
        using (harness.RestartLock.EnterScope())
        {
            harness.ChannelsManager.RestartReading(channel);
            stopTask = harness.ChannelsManager.StopReadingAsync();
            SpinWait.SpinUntil(() => stopTask.IsCompleted, Timeout).ShouldBeTrue();
            harness.ChannelsManager.StartReading();
            readerRestarted.Wait(Timeout).ShouldBeTrue();
            channel.Rollback([message.ShouldNotBeNull()]).ShouldBeTrue();
        }

        await stopTask.WaitAsync(Timeout);
        await harness.Logger.WaitForAsync(record => record.Message.StartsWith(RestartSkippedMessage, StringComparison.Ordinal));

        channel.GetRestartRequestsCount().ShouldBe(1);
        channel.IsReadCanceled.ShouldBeFalse();
        harness.Acknowledged.ShouldBeEmpty();

        harness.ChannelsManager.RestartReading(channel);
        await harness.WaitUntilAcknowledgedAsync(1);

        harness.Behavior.Processed.ShouldBe([0, 0]);
        harness.Acknowledged.ShouldBe([0]);
        channel.GetRestartRequestsCount().ShouldBe(0);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The function completes before the harness is disposed")]
    public async Task RestartReading_ShouldNotFlowCurrentIncarnationIntoRestart()
    {
        await using ConsumerHarness harness = new();
        ChannelIncarnation callerIncarnation = new(harness.Consumer);
        TaskCompletionSource<ChannelIncarnation?> restart = new(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Logger.OnLog = record =>
        {
            if (record.Message.StartsWith(RestartSkippedMessage, StringComparison.Ordinal))
                restart.TrySetResult(ChannelIncarnation.Current);
        };

        await callerIncarnation.RunAsync(() =>
        {
            harness.ChannelsManager.RestartReading(harness.Channels.Single());

            return Task.CompletedTask;
        }).WaitAsync(Timeout);

        (await restart.Task.WaitAsync(Timeout)).ShouldBeNull();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The function completes before the disposal")]
    public async Task WaitUntilDisconnectingProcessingEndsAsync_ShouldDelayResetUntilProcessingIsCompleted_WhenProcessingDisconnects(
        bool isReconnect,
        bool isFailing)
    {
        await using ConsumerHarness harness = new(degreeOfParallelism: 2);
        await harness.ConnectAsync();
        ConsumerChannel channel = harness.Channels[1];
        Guid instanceId = channel.InstanceId;
        TaskCompletionSource<bool> releaseProcessing = harness.CreateGate();
        TaskCompletionSource<bool> releaseLateProcessing = harness.CreateGate();
        TaskCompletionSource<bool> releaseOtherProcessing = harness.CreateGate();
        Task otherProcessing = harness.Channels[0].Incarnation.ShouldNotBeNull().RunAsync(() => releaseOtherProcessing.Task);

        // Like the subscriber of a sequence, which the reader doesn't wait for
        Task processing = channel.Incarnation.ShouldNotBeNull().RunAsync(async () =>
        {
            if (isReconnect)
                await harness.Client.ReconnectAsync();
            else
                await harness.Client.DisconnectAsync();

            await releaseProcessing.Task;

            // Started while the completion of the processing is being awaited
            channel.Incarnation.RunAsync(() => releaseLateProcessing.Task).FireAndForget();

            if (isFailing)
                throw new InvalidOperationException("test");
        });

        await ShouldNotBeResetAsync();
        releaseProcessing.SetResult(true);
        await Task.WhenAny(processing).WaitAsync(Timeout);
        await ShouldNotBeResetAsync();
        releaseLateProcessing.SetResult(true);

        ClientStatus expectedStatus = isReconnect ? ClientStatus.Initialized : ClientStatus.Disconnected;
        await AsyncTestingUtil.WaitAsync(() => channel.InstanceId != instanceId && harness.Client.Status == expectedStatus, Timeout);
        channel.InstanceId.ShouldNotBe(instanceId);
        harness.Client.Status.ShouldBe(expectedStatus);

        // The processing of the channels that didn't disconnect the client isn't waited for, as when anyone else does
        otherProcessing.IsCompleted.ShouldBeFalse();

        async Task ShouldNotBeResetAsync()
        {
            await AsyncTestingUtil.WaitAsync(
                () => harness.Client is { Status: ClientStatus.Disconnecting, IsConnected: false } && channel.ReadTask.IsCompleted,
                Timeout);
            await Task.Delay(50);

            harness.Client.Status.ShouldBe(ClientStatus.Disconnecting);
            channel.InstanceId.ShouldBe(instanceId);
        }
    }

    [Fact]
    public async Task WaitUntilDisconnectingProcessingEndsAsync_ShouldNotWaitForProcessing_WhenOtherCodeDisconnects()
    {
        await using ConsumerHarness harness = new();
        await harness.ConnectAsync();
        TaskCompletionSource<bool> releaseProcessing = harness.CreateGate();
        Task processing = harness.Channels.Single().Incarnation.ShouldNotBeNull().RunAsync(() => releaseProcessing.Task);

        await harness.Client.DisconnectAsync().AsTask().WaitAsync(Timeout);

        processing.IsCompleted.ShouldBeFalse();
        harness.Client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Fact]
    public async Task RestartReading_ShouldSkipRestartAndKeepReading_WhenNoRestartIsRequested()
    {
        await using ConsumerHarness harness = new();
        ConsumerChannel channel = harness.Channels.Single();
        await harness.ConnectAsync();

        harness.ChannelsManager.RestartReading(channel);
        await harness.Logger.WaitForAsync(record => record.Message.StartsWith(RestartSkippedMessage, StringComparison.Ordinal));

        channel.IsReadCanceled.ShouldBeFalse();

        await harness.DeliverAsync(0);
        await harness.WaitUntilAcknowledgedAsync(1);

        harness.Acknowledged.ShouldBe([0]);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Disposing the harness stops the consumer, which awaits the processing and clears the log callback first")]
    public async Task RestartReading_ShouldRestartAgain_WhenRestartIsRequestedAgainWhileStopping()
    {
        await using ConsumerHarness harness = new();
        ConsumerChannel channel = harness.Channels.Single();
        TaskCompletionSource<bool> secondMessageStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> releaseSecondMessage = harness.CreateGate();
        TaskCompletionSource<bool> restartStopping = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> releaseRestart = harness.CreateGate();
        IBrokerMessageIdentifier? firstIdentifier = null;
        ConsumedApplicationMessage? firstMessage = null;
        ISequence? pendingSequence = null;
        harness.Behavior.OnProcessing = async (context, number, attempt) =>
        {
            if (attempt > 0)
                return true;

            if (number == 0)
            {
                firstIdentifier = context.Envelope.BrokerMessageIdentifier;
                firstMessage = harness.GetConsumedMessage(firstIdentifier);
                harness.Consumer.TryMarkTracked((MqttMessageIdentifier)firstIdentifier).ShouldBeTrue();

                // Awaited by the restart while stopping the reader, to hold it
                pendingSequence = CreateSequence(context, releaseRestart.Task, restartStopping, isPending: false);

                return false;
            }

            secondMessageStarted.TrySetResult(true);
            await releaseSecondMessage.Task.WaitAsync(Timeout);

            return false;
        };
        await harness.ConnectAsync();
        await harness.DeliverAsync(0);
        await harness.DeliverAsync(1);
        await secondMessageStarted.Task.WaitAsync(Timeout);
        await channel.SequenceStore.AddAsync(pendingSequence.ShouldNotBeNull());

        // The restart stops the reader, which is still processing the second message
        await harness.Consumer.RollbackAsync(firstIdentifier.ShouldNotBeNull());
        await restartStopping.Task.WaitAsync(Timeout);
        await channel.SequenceStore.RemoveAsync(pendingSequence.SequenceId);

        // The reader is started again while the restart is stopping it: the restart is requested again, while the reading isn't canceled
        harness.ChannelsManager.StartReading();
        releaseSecondMessage.TrySetResult(true);
        await harness.Logger.WaitForAsync(record => record.Message.StartsWith(ReaderCanceledMessage, StringComparison.Ordinal));

        channel.Rollback([firstMessage.ShouldNotBeNull()]).ShouldBeFalse();
        channel.GetRestartRequestsCount().ShouldBe(2);

        releaseRestart.TrySetResult(true);
        await harness.WaitUntilAcknowledgedAsync(2);

        harness.Behavior.Processed.ShouldBe([0, 1, 0, 1]);
        harness.Acknowledged.ShouldBe([0, 1]);
        channel.GetRestartRequestsCount().ShouldBe(0);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Disposing the harness stops the consumer, which awaits the processing and clears the log callback first")]
    public async Task RestartReading_ShouldSkipRestart_WhenReconnectIsRequestedWhileStopping()
    {
        using ManualResetEventSlim releaseConsumerStop = new();
        await using ConsumerHarness harness = new();
        ConsumerChannel channel = harness.Channels.Single();
        TaskCompletionSource<bool> processed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> restartStopping = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> releaseRestart = harness.CreateGate();
        IBrokerMessageIdentifier? identifier = null;
        ISequence? pendingSequence = null;
        harness.Behavior.OnProcessing = (context, _, attempt) =>
        {
            if (attempt > 0)
                return Task.FromResult(true);

            identifier = context.Envelope.BrokerMessageIdentifier;
            harness.Consumer.TryMarkTracked((MqttMessageIdentifier)identifier).ShouldBeTrue();

            // Awaited by the restart while stopping the reader, to hold it
            pendingSequence = CreateSequence(context, releaseRestart.Task, restartStopping, isPending: false);
            processed.TrySetResult(true);

            return Task.FromResult(false);
        };
        await harness.ConnectAsync();
        await harness.DeliverAsync(0);
        await processed.Task.WaitAsync(Timeout);
        await channel.SequenceStore.AddAsync(pendingSequence.ShouldNotBeNull());
        ChannelIncarnation incarnation = channel.Incarnation.ShouldNotBeNull();

        await harness.Consumer.RollbackAsync(identifier.ShouldNotBeNull());
        await restartStopping.Task.WaitAsync(Timeout);
        await channel.SequenceStore.RemoveAsync(pendingSequence.SequenceId);

        // The requested reconnection is held before it stops the consumer
        harness.Logger.OnLog = record =>
        {
            if (record.Message.StartsWith("Stopping consumer...", StringComparison.Ordinal))
                releaseConsumerStop.Wait(Timeout);
        };

        try
        {
            incarnation.RequestReconnect();
            releaseRestart.TrySetResult(true);
            await harness.Logger.WaitForAsync(record => record.Message.StartsWith(StartIgnoredMessage, StringComparison.Ordinal));

            channel.Incarnation.ShouldBeSameAs(incarnation);
            harness.Behavior.Processed.ShouldBe([0]);
        }
        finally
        {
            releaseConsumerStop.Set();
        }

        await harness.Reconnected.Task.WaitAsync(Timeout);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Disposing the harness stops the consumer, which awaits the processing and clears the log callback first")]
    public async Task RestartReading_ShouldLogErrorAndReconnect_WhenRestartFails()
    {
        await using ConsumerHarness harness = new();
        ConsumerChannel channel = harness.Channels.Single();
        InvalidOperationException failure = new("Abort failed.");
        IBrokerMessageIdentifier? identifier = null;
        ISequence? childSequence = null;
        harness.Behavior.OnProcessing = (context, _, _) =>
        {
            identifier = context.Envelope.BrokerMessageIdentifier;
            harness.Consumer.TryMarkTracked((MqttMessageIdentifier)identifier).ShouldBeTrue();

            // The parent of the pending sequence is aborted when the reading is canceled: its abort fails the restart
            ISequence parentSequence = Substitute.For<ISequence>();
            parentSequence.IsPending.Returns(true);
            parentSequence.Context.Returns(context);
            parentSequence.AbortAsync(Arg.Any<SequenceAbortReason>(), Arg.Any<Exception?>())
                .Returns(Task.FromException(failure), Task.CompletedTask);
            ISequence sequence = CreateSequence(context, Task.CompletedTask);
            sequence.ParentSequence.Returns(parentSequence);
            childSequence = sequence;

            return Task.FromResult(false);
        };
        await harness.ConnectAsync();
        await harness.DeliverAsync(0);
        await AsyncTestingUtil.WaitAsync(() => childSequence != null, Timeout);
        await channel.SequenceStore.AddAsync(childSequence.ShouldNotBeNull());

        await harness.Consumer.RollbackAsync(identifier.ShouldNotBeNull());
        LogRecord startError = await harness.Logger.WaitForAsync(record => record.EventId == IntegrationLogEvents.ConsumerStartError.EventId.Id);
        await harness.Reconnected.Task.WaitAsync(Timeout);

        startError.Level.ShouldBe(LogLevel.Error);
        startError.Exception.ShouldBeOfType<AggregateException>().InnerExceptions.ShouldBe([failure]);
        harness.Connections.ShouldBe(2);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Disposing the harness stops the consumer, which awaits the processing and clears the log callback first")]
    public async Task RestartReading_ShouldNotReconnect_WhenRestartFailsAfterConsumerWasRestarted()
    {
        await using ConsumerHarness harness = new();
        ConsumerChannel channel = harness.Channels.Single();
        TaskCompletionSource<bool> aborting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> failAbort = harness.CreateGate();
        IBrokerMessageIdentifier? identifier = null;
        ISequence? childSequence = null;
        harness.Behavior.OnProcessing = (context, _, attempt) =>
        {
            if (attempt > 0)
                return Task.FromResult(true);

            identifier = context.Envelope.BrokerMessageIdentifier;
            harness.Consumer.TryMarkTracked((MqttMessageIdentifier)identifier).ShouldBeTrue();

            // The parent of the pending sequence is aborted when the reading is canceled: its abort fails the restart
            ISequence parentSequence = Substitute.For<ISequence>();
            parentSequence.IsPending.Returns(true);
            parentSequence.Context.Returns(context);
            parentSequence.AbortAsync(Arg.Any<SequenceAbortReason>(), Arg.Any<Exception?>())
                .Returns(
                    async _ =>
                    {
                        aborting.TrySetResult(true);
                        await failAbort.Task.WaitAsync(Timeout);
                        throw new InvalidOperationException("Abort failed.");
                    },
                    _ => Task.CompletedTask);
            ISequence sequence = CreateSequence(context, Task.CompletedTask);
            sequence.ParentSequence.Returns(parentSequence);
            childSequence = sequence;

            return Task.FromResult(false);
        };
        await harness.ConnectAsync();
        await harness.DeliverAsync(0);
        await AsyncTestingUtil.WaitAsync(() => childSequence != null, Timeout);
        await channel.SequenceStore.AddAsync(childSequence.ShouldNotBeNull());

        // The user restarts the consumer while the restart of the reader is still aborting the sequence
        await harness.Consumer.RollbackAsync(identifier.ShouldNotBeNull());
        await aborting.Task.WaitAsync(Timeout);
        await harness.Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);
        await harness.Consumer.StartAsync().AsTask().WaitAsync(Timeout);
        failAbort.TrySetResult(true);

        await harness.Logger.WaitForAsync(record => record.EventId == IntegrationLogEvents.ConsumerStartError.EventId.Id);
        await harness.Logger.WaitForAsync(record => record.Message.StartsWith("Ignoring the reconnect request", StringComparison.Ordinal));

        harness.Connections.ShouldBe(1);
        harness.Client.Status.ShouldBe(ClientStatus.Initialized);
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

            _nativeClient.ConnectAsync(Arg.Any<MqttClientOptions>(), Arg.Any<CancellationToken>()).Returns(_ =>
            {
                Interlocked.Increment(ref _connections);
                _isConnected = true;

                return new MqttClientConnectResult();
            });

            _nativeClient.DisconnectAsync(Arg.Any<MqttClientDisconnectOptions>(), Arg.Any<CancellationToken>()).Returns(_ =>
            {
                _isConnected = false;

                return Task.CompletedTask;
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
            RestartLock = GetFieldValue<System.Threading.Lock>(ChannelsManager, typeof(ConsumerChannelsManager), "_restartLock");
        }

        public MqttClientWrapper Client { get; }

        public MqttConsumer Consumer { get; }

        public ConsumerChannelsManager ChannelsManager { get; }

        public IReadOnlyList<ConsumerChannel> Channels { get; }

        public System.Threading.Lock RestartLock { get; }

        public ConcurrentDictionary<string, ConsumedApplicationMessage> InProcessingMessages =>
            GetFieldValue<ConcurrentDictionary<string, ConsumedApplicationMessage>>(Consumer, typeof(MqttConsumer), "_inProcessingMessages");

        public RecordingLogger Logger { get; } = new();

        public TestBehavior Behavior { get; }

        public ConcurrentQueue<int> Acknowledged { get; } = new();

        public TaskCompletionSource<bool> Reconnected { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Connections => _connections;

        // Released when disposing, not to block the disconnection when the test fails
        public TaskCompletionSource<bool> CreateGate()
        {
            TaskCompletionSource<bool> gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _gates.Enqueue(gate);

            return gate;
        }

        public void LoseConnection() => _isConnected = false;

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

        public Action<LogRecord>? OnLog { get; set; }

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

            OnLog?.Invoke(record);
        }

        public bool IsEnabled(LogLevel logLevel) => true;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;
    }

    private sealed record LogRecord(LogLevel Level, int EventId, string Message, Exception? Exception);
}
