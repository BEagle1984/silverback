// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MQTTnet;
using MQTTnet.Packets;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Headers;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Sequences;
using Silverback.Util;

namespace Silverback.Messaging.Broker.Mqtt;

internal class ConsumerChannelsManager : ConsumerChannelsManager<ConsumerChannel>
{
    [SuppressMessage("Usage", "CA2213:Disposable fields should be disposed", Justification = "Life cycle externally handled")]
    private readonly MqttConsumer _consumer;

    private readonly ISilverbackLogger _logger;

    private readonly ConsumerChannel[] _channels;

    // The user properties are read before the custom header names are mapped back to the default ones
    private readonly string _customChunkIndexHeaderName;

    private readonly string _customMessageKeyHeaderName;

    // Guards the incarnations of the channels and the fields that decide whether they can be started. Nothing waits and no user code runs
    // while holding it.
    private readonly System.Threading.Lock _incarnationsLock = new();

    private bool _isReadingStarted; // Set only once the consumer is ready to read, after its processing token

    private int? _openSessionNumber; // The channels are read only while a session is open

    private int _nextChannelIndex;

    private long _lastPosition;

    public ConsumerChannelsManager(MqttConsumer consumer, ICustomHeadersMappings customHeadersMappings, ISilverbackLogger logger)
        : base(consumer, logger)
    {
        _consumer = Check.NotNull(consumer);
        _logger = Check.NotNull(logger);

        _channels =
        [
            .. Enumerable.Range(0, consumer.Configuration.MaxDegreeOfParallelism)
                .Select(index => new ConsumerChannel(consumer.Configuration.BackpressureLimit, index, logger))
        ];

        MessageHeaderCollection chunkHeaders =
        [
            new MessageHeader(DefaultMessageHeaders.ChunkIndex, ""),
            new MessageHeader(DefaultMessageHeaders.MessageKey, "")
        ];

        Check.NotNull(customHeadersMappings).Apply(chunkHeaders);
        _customChunkIndexHeaderName = chunkHeaders[0].Name;
        _customMessageKeyHeaderName = chunkHeaders[1].Name;

        consumer.Client.MessageReceived.AddHandler(OnMessageReceivedAsync);
    }

    /// <summary>
    ///     Gets a <see cref="Task" /> that completes when all the processing found by the last stop is completed.
    /// </summary>
    public Task Stopping { get; private set; } = Task.CompletedTask;

    /// <summary>
    ///     Starts reading the channels, without waiting. A channel whose previous incarnation isn't dead yet is started as soon as it is.
    /// </summary>
    public void StartReading()
    {
        lock (_incarnationsLock)
        {
            _isReadingStarted = true;
            StartChannelsCore();
        }
    }

    /// <summary>
    ///     Stops reading the channels, without waiting for their processing (see <see cref="Stopping" />).
    /// </summary>
    public void StopReading()
    {
        lock (_incarnationsLock)
        {
            _isReadingStarted = false;
            _channels.ForEach(EndChannelCore);
            Stopping = WaitForProcessingCoreAsync();
        }
    }

    /// <summary>
    ///     Completes the channels, for the client to disconnect without waiting for room in their buffers.
    /// </summary>
    public void CompleteAll()
    {
        // Under the lock, for a channel that is being started not to be opened again afterwards
        lock (_incarnationsLock)
        {
            _channels.ForEach(channel => channel.Complete());
        }
    }

    /// <summary>
    ///     Opens the session of the connection being established, before any message is received, and starts the channels if the consumer was
    ///     started in the meantime.
    /// </summary>
    /// <param name="sessionNumber">
    ///     The number of the session.
    /// </param>
    public void OpenSession(int sessionNumber)
    {
        lock (_incarnationsLock)
        {
            bool isPreviousAttemptFailed = _openSessionNumber != null;
            _openSessionNumber = sessionNumber;

            // Nothing was received, and the channels might be waiting for the messages already
            if (isPreviousAttemptFailed)
                return;

            _channels.ForEach(channel => channel.Reset());
            StartChannelsCore();
        }
    }

    /// <summary>
    ///     Ends the session because its connection was lost. The channels are completed, their processing is canceled, and none of them is
    ///     started until the next session is opened.
    /// </summary>
    /// <param name="sessionNumber">
    ///     The number of the session.
    /// </param>
    /// <param name="processingToken">
    ///     The processing token that was canceled, for the caller to stop the consumer.
    /// </param>
    /// <param name="processing">
    ///     A <see cref="Task" /> that completes when all the processing of the session is completed.
    /// </param>
    /// <returns>
    ///     <c>true</c> if the session was ended, or <c>false</c> if it wasn't open anymore, since the client was disconnected (and possibly
    ///     connected again) in the meantime.
    /// </returns>
    public bool TryEndSession(int sessionNumber, out CancellationToken processingToken, out Task processing)
    {
        lock (_incarnationsLock)
        {
            if (_openSessionNumber != sessionNumber)
            {
                processingToken = CancellationToken.None;
                processing = Task.CompletedTask;
                return false;
            }

            _openSessionNumber = null;

            // Releases the pending native receive callbacks too
            _channels.ForEach(channel => channel.Complete());

            // The processing can fail because of the lost connection, which must not stop the consumer being recovered
            processingToken = _consumer.CancelProcessingToken();
            processing = WaitForProcessingCoreAsync();

            return true;
        }
    }

    /// <summary>
    ///     Discards the messages of the session that was ended by <see cref="TryEndSession" />, whose processing must be completed. Does
    ///     nothing if another session was opened in the meantime.
    /// </summary>
    /// <param name="onDiscarded">
    ///     An action to be executed if the messages are discarded.
    /// </param>
    public void DiscardEndedSession(Action onDiscarded)
    {
        lock (_incarnationsLock)
        {
            if (_openSessionNumber == null)
                DiscardMessagesCore(onDiscarded);
        }
    }

    /// <summary>
    ///     Closes the session because the client disconnected, and discards its messages. The reading must be stopped already.
    /// </summary>
    /// <param name="onDiscarded">
    ///     An action to be executed once the messages are discarded.
    /// </param>
    public void CloseSession(Action onDiscarded)
    {
        lock (_incarnationsLock)
        {
            _openSessionNumber = null;
            DiscardMessagesCore(onDiscarded);
        }
    }

    /// <summary>
    ///     Rolls back the messages, ending the current incarnation of the channel. The next one replays them from memory, together with the
    ///     other unresolved messages. The messages of a session that ended are ignored.
    /// </summary>
    /// <param name="channel">
    ///     The channel that the messages belong to.
    /// </param>
    /// <param name="messages">
    ///     The messages to be rolled back.
    /// </param>
    public void Rollback(ConsumerChannel channel, IReadOnlyCollection<ConsumedApplicationMessage> messages)
    {
        lock (_incarnationsLock)
        {
            if (!messages.Any(channel.IsPending))
                return;

            // Ended before marking the messages, whose processing continues as soon as they are marked: from then on a cancellation must be
            // recognized as caused by the ending
            if (channel.Incarnation is { IsEnding: false, IsStopRequested: false } incarnation)
                incarnation.IsEndedByRollback = true;

            EndChannelCore(channel);
            channel.MarkForReplay(messages);
        }
    }

    protected override IEnumerable<ConsumerChannel> GetChannels() => _channels;

    protected override void EndChannel(ConsumerChannel channel)
    {
        lock (_incarnationsLock)
        {
            EndChannelCore(channel);
        }
    }

    protected override async Task ReadChannelOnceAsync(ConsumerChannel channel)
    {
        ConsumedApplicationMessage consumedMessage = await channel.ReadNextAsync().ConfigureAwait(false);
        consumedMessage.Incarnation = channel.Incarnation;

        DeliveryLedger ledger = channel.Incarnation!.Ledger;
        BrokerMessage brokerMessage = new(new MqttMessageIdentifier(_consumer.Configuration.ClientId, consumedMessage.Id));
        consumedMessage.Delivery = ledger.Add(brokerMessage);

        // Clear the current activity to ensure we don't propagate the previous traceId
        Activity.Current = null;

        ConsumerPipelineContext context;

        try
        {
            context = await ProcessMessageAsync(channel, consumedMessage).ConfigureAwait(false);
        }
        catch (Exception)
        {
            ledger.Leave(brokerMessage.Identifier, channel.IsReadingStopping ? DeliveryOutcome.Released : DeliveryOutcome.Stopped);
            throw;
        }

        // Ignored by the ledger if the message has an outcome, or belongs to a transaction that decides it later. Any acknowledgment that
        // follows is for a message that has an outcome already, or that nothing is known about: it must not be reported here, for the
        // check of the acknowledgments to fail in the latter case.
        if (channel.IsReadingStopping)
            ledger.Leave(brokerMessage.Identifier, DeliveryOutcome.Released);
        else
            ledger.LeaveUnexplained(brokerMessage.Identifier);

        // The chunk stays pending until its message is committed or rolled back
        if (context.BufferedChunk != null)
        {
            channel.Defer(consumedMessage);
            return;
        }

        // The last chunk shares the outcome of the message it completed
        context = context.MessageContext;

        ConsumerChannel.PendingState state = channel.Defer(consumedMessage);

        // The message wasn't added to the sequence because it was aborted (or it was added right before the abort): await the
        // abort, which commits or rolls back the messages it tracks and marks the later messages to be replayed
        if (state == ConsumerChannel.PendingState.Untracked && context.Sequence is { IsAborted: true } abortedSequence)
        {
            await abortedSequence.AwaitProcessingAsync(false).ConfigureAwait(false);
            state = channel.Defer(consumedMessage);
        }

        switch (state)
        {
            case ConsumerChannel.PendingState.Resolved:
                // Committed or rolled back: a rolled back message ended the incarnation. An acknowledgment failure is rethrown, to stop the
                // reader and disconnect, since only a new connection replays the message.
                await consumedMessage.TaskCompletionSource.Task.ConfigureAwait(false);
                return;
            case ConsumerChannel.PendingState.Tracked:
                // The sequence the message was added to (e.g. a batch) commits or rolls it back
                return;
            default:
                // Processed again by the next incarnation
                if (channel.IsReadingStopping)
                    return;

                // No sequence commits the message: it was ignored by the sequence (no subscriber stream accepted it), skipped while a
                // sequence was pending (the commit would otherwise commit the pending sequence with Kafka) or left out of an aborted
                // sequence. With Kafka, it's committed by the next commit: acknowledge it, not to keep the delivery pending until the
                // client disconnects.
                if (context is { IsSequenceStart: true, Sequence: { IsPending: true } startedSequence })
                {
                    // The sequence started by the message is rolled back through its identifier (when the sequence is aborted, it's no
                    // longer pending and its context identifier is used): acknowledge it only after the sequence is processed, unless
                    // it's rolled back in the meantime
                    context.Incarnation.RunAsync(() => AcknowledgeAfterSequenceAsync(consumedMessage, startedSequence))
                        .FireAndForget();
                    return;
                }

                await AcknowledgeUntrackedAsync(consumedMessage).ConfigureAwait(false);
                return;
        }
    }

    private static string? GetUserProperty(MqttApplicationMessage applicationMessage, string name) =>
        applicationMessage.UserProperties?.FirstOrDefault(property => property.Name == name)?.ReadValueAsString();

    // Returns a context only to let the caller assign it, since awaiting the faulted acknowledgment always throws
    [ExcludeFromCodeCoverage(Justification = "The end of the method is unreachable, since awaiting the faulted acknowledgment always throws")]
    private static async Task<ConsumerPipelineContext> RethrowAcknowledgmentFailureAsync(Task acknowledgmentTask)
    {
        await acknowledgmentTask.ConfigureAwait(false);
        throw new InvalidOperationException("The acknowledgment didn't fail.");
    }

    private async Task<ConsumerPipelineContext> ProcessMessageAsync(ConsumerChannel channel, ConsumedApplicationMessage consumedMessage)
    {
        try
        {
            return await _consumer.HandleMessageAsync(consumedMessage, channel.SequenceStore).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (consumedMessage.TaskCompletionSource.Task.IsFaulted)
        {
            // The acknowledgment of the message failed while the reader awaited its sequence (e.g. timed out) and surfaced as a
            // cancellation through the failed processing (e.g. stopped by the error policy): rethrow the acknowledgment failure, for
            // the reader to exit as failed, otherwise it would exit as canceled, leaving the deliveries pending
            return await RethrowAcknowledgmentFailureAsync(consumedMessage.TaskCompletionSource.Task).ConfigureAwait(false);
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Exception logged")]
    private async Task AcknowledgeAfterSequenceAsync(ConsumedApplicationMessage consumedMessage, ISequence sequence)
    {
        try
        {
            await sequence.AwaitProcessingAsync(false).ConfigureAwait(false);

            if (consumedMessage.Channel.Defer(consumedMessage) == ConsumerChannel.PendingState.Untracked)
                await AcknowledgeUntrackedAsync(consumedMessage).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The acknowledgment failure already requested the consumer to stop (see MqttConsumer.HandleAcknowledgeFailure)
            _logger.LogConsumerFatalError(_consumer, ex);
        }
    }

    private ValueTask AcknowledgeUntrackedAsync(ConsumedApplicationMessage consumedMessage) =>
        _consumer.CommitAsync(new MqttMessageIdentifier(_consumer.Configuration.ClientId, consumedMessage.Id));

    // Must be called while holding the lock
    private Task WaitForProcessingCoreAsync() =>
        Task.WhenAll(_channels.Select(channel => channel.Incarnation?.Dead ?? Task.CompletedTask));

    // The broker delivers the messages again (as new deliveries), if the session is persistent. The channels stay completed until the next
    // session is opened. Must be called while holding the lock.
    private void DiscardMessagesCore(Action onDiscarded)
    {
        foreach (ConsumerChannel channel in _channels)
        {
            channel.Reset();
            channel.Complete();
        }

        onDiscarded.Invoke();
    }

    // Must be called while holding the lock
    private void EndChannelCore(ConsumerChannel channel)
    {
        if (channel.Incarnation is not { IsEnding: false } incarnation)
            return;

        channel.CancelReading();

        // Neither tracked by the incarnation, whose end it waits for, nor executed as part of the calling one
        DetachedTask.RunAsync(() => RestartChannelAsync(channel, incarnation)).FireAndForget();
    }

    // Must be called while holding the lock
    private void StartChannelsCore() => _channels.ForEach(channel => TryStartChannelCore(channel));

    // Must be called while holding the lock
    private bool TryStartChannelCore(ConsumerChannel channel)
    {
        if (channel.Incarnation?.Dead.IsCompleted == false || !CanStartChannelsCore(out CancellationToken processingToken))
            return false;

        // Completed by a native disconnection that failed: the reader would exit at once, to be started again and again
        channel.ReopenIfCompleted();

        channel.PrepareReplay();

        StartReading(
            channel,
            new ChannelIncarnation(
                _consumer,
                processingToken,
                getReplayedDeliveries: channel.GetReplayedDeliveries,
                onCheckFailed: _logger.LogDeliveryCheckFailed));

        return true;
    }

    // Must be called while holding the lock
    private bool CanStartChannelsCore(out CancellationToken processingToken) =>
        _consumer.TryGetStartToken(out processingToken) && _isReadingStarted && _openSessionNumber != null;

    // Starts the next incarnation of the channel once the processing of the specified one is completed. If the consumer is stopped or the
    // session ended, whoever starts the consumer or opens the next session starts it instead.
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Exception logged")]
    private async Task RestartChannelAsync(ConsumerChannel channel, ChannelIncarnation incarnation)
    {
        try
        {
            _logger.LogChannelProcessingLoopStopping(_consumer, channel);

            await incarnation.Dead.ConfigureAwait(false);

            bool isRestartSkipped;

            lock (_incarnationsLock)
            {
                isRestartSkipped = channel.Incarnation == incarnation && !TryStartChannelCore(channel) && incarnation.IsEndedByRollback;
            }

            if (isRestartSkipped)
                _logger.LogRollbackRestartSkipped(_consumer, channel);
        }
        catch (Exception ex)
        {
            // Not completed yet if the logger failed
            await incarnation.Dead.ConfigureAwait(false);

            if (IsLeftUnread(channel, incarnation, out CancellationToken processingToken))
            {
                _logger.LogConsumerStartError(_consumer, ex);
                _consumer.RequestHandler.RequestReconnect(processingToken);
            }
        }
    }

    // Returns whether the restart failed while the channel must be read
    private bool IsLeftUnread(ConsumerChannel channel, ChannelIncarnation incarnation, out CancellationToken processingToken)
    {
        lock (_incarnationsLock)
        {
            return CanStartChannelsCore(out processingToken) && channel.Incarnation == incarnation;
        }
    }

    private string? GetChunkedMessageKey(MqttApplicationMessage applicationMessage)
    {
        if (!_consumer.Configuration.AreHeadersSupported)
            return null;

        string? chunkMessageId = GetUserProperty(applicationMessage, MqttMessageHeaders.ChunkMessageId);

        if (chunkMessageId != null)
            return chunkMessageId;

        // The message key is set for the messages that aren't chunked as well, which can be processed in parallel
        bool isChunk = GetUserProperty(applicationMessage, DefaultMessageHeaders.ChunkIndex) != null ||
                       GetUserProperty(applicationMessage, _customChunkIndexHeaderName) != null;

        if (!isChunk)
            return null;

        return GetUserProperty(applicationMessage, DefaultMessageHeaders.MessageKey) ??
               GetUserProperty(applicationMessage, _customMessageKeyHeaderName);
    }

    private ConsumerChannel GetChannel(MqttApplicationMessage applicationMessage)
    {
        if (_channels.Length == 1)
            return _channels[0];

        // All the chunks of a message must be processed in order by the same channel
        string? chunkedMessageKey = GetChunkedMessageKey(applicationMessage);

        if (chunkedMessageKey != null)
        {
            uint hash = (uint)StringComparer.Ordinal.GetHashCode(chunkedMessageKey);
            return _channels[hash % (uint)_channels.Length];
        }

        ConsumerChannel channel = _channels[_nextChannelIndex];
        _nextChannelIndex = (_nextChannelIndex + 1) % _channels.Length;
        return channel;
    }

    private async ValueTask OnMessageReceivedAsync(MqttApplicationMessageReceivedEventArgs eventArgs)
    {
        // The messages are received one at a time: the position follows the order of the messages in each channel
        ConsumerChannel channel = GetChannel(eventArgs.ApplicationMessage);
        ConsumedApplicationMessage receivedMessage = new(eventArgs, channel, Interlocked.Increment(ref _lastPosition));

        _logger.LogConsuming(receivedMessage, _consumer);

        eventArgs.AutoAcknowledge = false;

        // Disconnecting closes the buffer to release the native receive callback without acknowledging the delivery
        if (!await channel.WriteAsync(receivedMessage).ConfigureAwait(false))
            eventArgs.ProcessingFailed = true;
    }
}
