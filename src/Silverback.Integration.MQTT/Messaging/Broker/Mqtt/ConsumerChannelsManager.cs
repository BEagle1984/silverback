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
using MQTTnet.Exceptions;
using MQTTnet.Packets;
using Silverback.Diagnostics;
using Silverback.Messaging.Headers;
using Silverback.Messaging.Messages;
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

    // Guards the session, the incarnations of the channels and the fields that decide whether they can be started. Nothing waits and no user
    // code runs while holding it.
    private readonly System.Threading.Lock _stateLock = new();

    // The messages read and neither resolved nor discarded yet, by identifier
    private readonly Dictionary<string, ConsumedApplicationMessage> _pendingMessages = [];

    private bool _isReadingStarted; // Set only once the consumer is ready to read, after its processing token

    private ConsumerSession? _session; // The last one, possibly ended: the channels are read only while it's open

    private bool _isDisposed;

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
    ///     Gets a <see cref="Task" /> that completes when all the processing found by the last stop is completed, and the acknowledgments that
    ///     are due are sent.
    /// </summary>
    public Task Stopping { get; private set; } = Task.CompletedTask;

    /// <summary>
    ///     Gets a <see cref="Task" /> that completes when all the processing found by the last stop is completed. The acknowledgments aren't
    ///     waited for, since the ones of the next start are sent together with them.
    /// </summary>
    public Task StoppedProcessing { get; private set; } = Task.CompletedTask;

    /// <summary>
    ///     Starts reading the channels, without waiting. A channel whose previous incarnation isn't dead yet is started as soon as it is.
    /// </summary>
    public void StartReading()
    {
        lock (_stateLock)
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
        lock (_stateLock)
        {
            _isReadingStarted = false;
            _channels.ForEach(EndChannelCore);
            StoppedProcessing = WaitForProcessingCoreAsync();
            Stopping = WaitForProcessingAndAcknowledgmentsAsync(StoppedProcessing, _session);
        }
    }

    /// <summary>
    ///     Opens the session of the connection being established, before any message is received, and starts the channels if the consumer was
    ///     started in the meantime. Does nothing if disposed: the messages received from then on are refused.
    /// </summary>
    /// <param name="sessionNumber">
    ///     The number of the session.
    /// </param>
    public void OpenSession(int sessionNumber)
    {
        lock (_stateLock)
        {
            if (_isDisposed)
                return;

            // The previous attempt to connect failed: nothing was received, and the channels might be waiting for the messages already
            if (_session is { IsEnded: false })
            {
                _session.Number = sessionNumber;
                return;
            }

            _session = new ConsumerSession(sessionNumber, _stateLock, _consumer.Configuration.AcknowledgmentTimeout, OnAcknowledgmentFailed);

            _channels.ForEach(channel => channel.Reset());
            StartChannelsCore();
        }
    }

    /// <summary>
    ///     Ends the session because its connection was lost, unless it ended already because an acknowledgment failed. The channels are
    ///     completed, their processing is canceled, and none of them is started until the next session is opened.
    /// </summary>
    /// <param name="sessionNumber">
    ///     The number of the session.
    /// </param>
    /// <returns>
    ///     The session to be discarded (see <see cref="DiscardSessionAsync" />), or <c>null</c> if it isn't the last one anymore, since the
    ///     client was disconnected and connected again in the meantime.
    /// </returns>
    public ConsumerSession? EndSession(int sessionNumber)
    {
        lock (_stateLock)
        {
            if (_session?.Number != sessionNumber)
                return null;

            EndSessionCore();
            return _session;
        }
    }

    /// <summary>
    ///     Waits for the processing of the session that was ended by <see cref="EndSession" /> and for the acknowledgment being sent, then
    ///     discards its messages. They are kept if another session was opened in the meantime.
    /// </summary>
    /// <param name="session">
    ///     The session.
    /// </param>
    /// <param name="onDiscarded">
    ///     An action to be executed if the messages are discarded.
    /// </param>
    /// <returns>
    ///     A <see cref="Task" /> representing the asynchronous operation.
    /// </returns>
    public Task DiscardSessionAsync(ConsumerSession session, Action onDiscarded) =>
        DiscardSessionCoreAsync(session, session.Processing, onDiscarded);

    /// <summary>
    ///     Ends the session, if any, because the client is about to disconnect, waits for the acknowledgment being sent and discards the
    ///     messages. The processing must be completed already, unless the consumer is being disposed: the client doesn't wait for it then,
    ///     and the messages are kept. No other session can be opened in the meantime.
    /// </summary>
    /// <param name="onDiscarded">
    ///     An action to be executed once the messages are discarded, unless no session was ever opened.
    /// </param>
    /// <returns>
    ///     A <see cref="Task" /> representing the asynchronous operation.
    /// </returns>
    public async Task CloseSessionAsync(Action onDiscarded)
    {
        ConsumerSession? session;

        lock (_stateLock)
        {
            EndSessionCore();
            session = _session;
        }

        if (session != null)
            await DiscardSessionCoreAsync(session, Task.CompletedTask, onDiscarded).ConfigureAwait(false);
    }

    /// <summary>
    ///     Resolves the messages that were committed or skipped, to be acknowledged as soon as all the messages received before them are
    ///     resolved too. The unknown ones are ignored (e.g. the ones of a session that was discarded, which the broker delivers again).
    /// </summary>
    /// <param name="identifiers">
    ///     The identifiers of the messages.
    /// </param>
    /// <returns>
    ///     <c>true</c> if the messages are resolved, or <c>false</c> if none of them is, because they are processed again: at least one was
    ///     rolled back, or follows a message that was.
    /// </returns>
    public bool TryResolve(IEnumerable<IBrokerMessageIdentifier> identifiers)
    {
        List<ConsumedApplicationMessage> messages;

        lock (_stateLock)
        {
            messages = GetPendingMessagesCore(identifiers);

            if (messages.Exists(message => message.IsReplayPending))
                return false;

            foreach (ConsumedApplicationMessage message in messages)
            {
                message.IsResolved = true;
                _pendingMessages.Remove(message.Id);
                _consumer.RequestHandler.ResetFailedAttempts(CreateIdentifier(message));
            }

            // Delivered again
            if (_session is not { IsEnded: false })
                return true;

            _session.AcknowledgeResolvedCore();
        }

        // Nothing is sent to the broker, but the native client is notified that the message was handled
        messages
            .Where(message => !message.IsAcknowledgmentRequired)
            .ForEach(message => message.AcknowledgeAsync(CancellationToken.None).FireAndForget());

        return true;
    }

    /// <summary>
    ///     Rolls back the messages, ending the current incarnation of their channel. The next one replays them from memory, together with the
    ///     other unresolved messages. The unknown ones are ignored (e.g. the ones of a session that was discarded).
    /// </summary>
    /// <remarks>
    ///     Like with a seek, the messages received later by the same channel are processed again as well, to preserve the order: the processing
    ///     that is still running can't resolve them anymore.
    /// </remarks>
    /// <param name="identifiers">
    ///     The identifiers of the messages.
    /// </param>
    public void Rollback(IEnumerable<IBrokerMessageIdentifier> identifiers)
    {
        lock (_stateLock)
        {
            foreach (IGrouping<ConsumerChannel, ConsumedApplicationMessage> channelMessages in
                     GetPendingMessagesCore(identifiers).GroupBy(message => message.Channel))
            {
                ConsumerChannel channel = channelMessages.Key;

                if (channel.Incarnation is { IsEnding: false, IsStopRequested: false } incarnation)
                    incarnation.IsEndedByRollback = true;

                EndChannelCore(channel);

                long fromPosition = channelMessages.Min(message => message.Position);

                GetPendingMessagesCore(channel)
                    .Where(message => message.Position >= fromPosition)
                    .ForEach(message => message.IsReplayPending = true);
            }
        }
    }

    protected override IEnumerable<ConsumerChannel> GetChannels() => _channels;

    protected override void EndChannel(ConsumerChannel channel)
    {
        lock (_stateLock)
        {
            EndChannelCore(channel);
        }
    }

    protected override async Task ReadChannelOnceAsync(ConsumerChannel channel)
    {
        ConsumedApplicationMessage consumedMessage = await ReadNextAsync(channel).ConfigureAwait(false);
        MqttMessageIdentifier identifier = CreateIdentifier(consumedMessage);
        DeliveryLedger ledger = channel.Incarnation!.Ledger;
        ledger.Add(new BrokerMessage(identifier));

        // Clear the current activity to ensure we don't propagate the previous traceId
        Activity.Current = null;

        try
        {
            await _consumer.HandleMessageAsync(consumedMessage, channel.SequenceStore).ConfigureAwait(false);
        }
        catch (Exception)
        {
            ledger.Leave(identifier, channel.IsReadingStopping ? DeliveryOutcome.Released : DeliveryOutcome.Stopped);
            throw;
        }

        // Ignored by the ledger if the message has an outcome, or belongs to a transaction that decides it later
        if (channel.IsReadingStopping)
            ledger.Leave(identifier, DeliveryOutcome.Released);
        else if (ledger.TryDrop(identifier))
            _logger.LogDroppedMessageSkipped(_consumer, identifier);
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);

        ConsumerSession? session;

        lock (_stateLock)
        {
            session = _session;
        }

        // The processing is completed: the acknowledgments that are due are sent, or the broker would deliver the messages again
        WaitForProcessingAndAcknowledgmentsAsync(Task.CompletedTask, session).SafeWait();

        // The MessageReceived handler isn't removed: the client can still be connected, and the messages that it receives must be refused, or
        // they would be acknowledged automatically
        lock (_stateLock)
        {
            _isDisposed = true;
            EndSessionCore();
        }
    }

    private static string? GetUserProperty(MqttApplicationMessage applicationMessage, string name) =>
        applicationMessage.UserProperties?.FirstOrDefault(property => property.Name == name)?.ReadValueAsString();

    // Must be called while holding the lock
    private List<ConsumedApplicationMessage> GetPendingMessagesCore(IEnumerable<IBrokerMessageIdentifier> identifiers) =>
    [
        .. identifiers
            .Cast<MqttMessageIdentifier>()
            .Select(identifier => _pendingMessages.GetValueOrDefault(identifier.MessageId))
            .OfType<ConsumedApplicationMessage>()
    ];

    // Must be called while holding the lock
    private IEnumerable<ConsumedApplicationMessage> GetPendingMessagesCore(ConsumerChannel channel) =>
        _pendingMessages.Values.Where(message => message.Channel == channel);

    private MqttMessageIdentifier CreateIdentifier(ConsumedApplicationMessage message) => new(_consumer.Configuration.ClientId, message.Id);

    // Returns the oldest message to be replayed, if any, otherwise the next buffered one. The operation is canceled when the reading is
    // stopping, and the message taken from the buffer in the meantime is replayed by the next incarnation.
    private async Task<ConsumedApplicationMessage> ReadNextAsync(ConsumerChannel channel)
    {
        lock (_stateLock)
        {
            channel.ThrowIfStopping();

            if (channel.TryTakeReplayedCore(out ConsumedApplicationMessage? replayedMessage))
                return replayedMessage;
        }

        ConsumedApplicationMessage message = await channel.ReadAsync().ConfigureAwait(false);

        lock (_stateLock)
        {
            // Added before checking whether the reading is stopping, not to lose the message
            _pendingMessages.Add(message.Id, message);
            channel.ThrowIfStopping();
        }

        return message;
    }

    // Must be called while holding the lock
    private void EndSessionCore()
    {
        if (_session is not { IsEnded: false })
            return;

        // Releases the pending native receive callbacks too
        _channels.ForEach(channel => channel.Complete());

        // The processing can fail because of the lost connection, which must not stop the consumer being recovered
        CancellationToken processingToken = _consumer.CancelProcessingToken();
        _session.EndCore(WaitForProcessingCoreAsync(), processingToken);
    }

    // Called by the session, which sends nothing past the failed acknowledgment. The connection is handled as lost: the client connects
    // again, and the broker delivers the messages that weren't acknowledged.
    private void OnAcknowledgmentFailed(ConsumerSession session, ConsumedApplicationMessage message, Exception exception)
    {
        lock (_stateLock)
        {
            // Failed because of the disconnection
            if (session.IsEnded)
                return;

            EndSessionCore();
        }

        // The client logs the loss of the connection, once it notices it
        if (exception is not MqttClientNotConnectedException)
            _logger.LogAcknowledgeFailed(message, _consumer, exception);

        _consumer.Client.CloseBrokenConnection(session.Number);
    }

    private async Task DiscardSessionCoreAsync(ConsumerSession session, Task processing, Action onDiscarded)
    {
        await WaitForProcessingAndAcknowledgmentsAsync(processing, session).ConfigureAwait(false);

        lock (_stateLock)
        {
            // The messages of a consumer being disposed can still be processed, and are never read again. Don't rely on the processing task of
            // the session, which might complete only an instant after the processing.
            if (_session == session && WaitForProcessingCoreAsync().IsCompleted)
                DiscardMessagesCore(onDiscarded);
        }
    }

    // The messages that are still being processed can be resolved, and their acknowledgments sent if they are due and the session is open
    private async Task WaitForProcessingAndAcknowledgmentsAsync(Task processing, ConsumerSession? session)
    {
        await processing.ConfigureAwait(false);

        Task sending;

        lock (_stateLock)
        {
            sending = session?.Sending ?? Task.CompletedTask;
        }

        await sending.ConfigureAwait(false);
    }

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

        _pendingMessages.Clear();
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

        channel.PrepareReplayCore(GetPendingMessagesCore(channel).OrderBy(message => message.Position));

        StartReading(
            channel,
            new ChannelIncarnation(
                _consumer,
                processingToken,
                onResolved: messages => TryResolve(messages.Select(message => message.Identifier))));

        return true;
    }

    // Must be called while holding the lock
    private bool CanStartChannelsCore(out CancellationToken processingToken) =>
        _consumer.TryGetStartToken(out processingToken) && _isReadingStarted && _session is { IsEnded: false };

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

            lock (_stateLock)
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
        lock (_stateLock)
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
        eventArgs.AutoAcknowledge = false;

        if (!TryReceive(eventArgs, out ConsumedApplicationMessage? receivedMessage, out ValueTask<bool> writeTask))
            return;

        _logger.LogConsuming(receivedMessage, _consumer);

        // The end of the session closes the buffer to release the native receive callback without acknowledging the delivery
        if (!await writeTask.ConfigureAwait(false))
            eventArgs.ProcessingFailed = true;
    }

    // Returns false if the message must not be processed
    private bool TryReceive(
        MqttApplicationMessageReceivedEventArgs eventArgs,
        [NotNullWhen(true)] out ConsumedApplicationMessage? receivedMessage,
        out ValueTask<bool> writeTask)
    {
        receivedMessage = null;
        writeTask = default;

        lock (_stateLock)
        {
            if (_session is not { IsEnded: false })
            {
                eventArgs.ProcessingFailed = true;
                return false;
            }

            // Still being processed, or waiting to be acknowledged
            if (_session.IsResentCore(eventArgs.PacketIdentifier, eventArgs.ApplicationMessage))
                return false;

            // The messages are received one at a time: the position follows the order of the messages in each channel
            ConsumerChannel channel = GetChannel(eventArgs.ApplicationMessage);
            receivedMessage = new ConsumedApplicationMessage(eventArgs, channel, ++_lastPosition);

            if (receivedMessage.IsAcknowledgmentRequired)
                _session.AddCore(receivedMessage);

            writeTask = channel.WriteAsync(receivedMessage);
            return true;
        }
    }
}
