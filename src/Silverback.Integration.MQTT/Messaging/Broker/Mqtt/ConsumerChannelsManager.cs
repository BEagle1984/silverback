// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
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

    private readonly System.Threading.Lock _restartLock = new();

    private int _nextChannelIndex;

    private long _lastPosition;

    private int _stopGeneration; // Incremented by every stop, to skip the restarts after a rollback that were overtaken by a stop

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

    public void StartReading()
    {
        foreach (ConsumerChannel channel in _channels)
        {
            StartReading(channel);
        }
    }

    public void CompleteAll() => _channels.ForEach(channel => channel.Complete());

    public void ResetAll() => _channels.ForEach(channel => channel.Reset());

    /// <summary>
    ///     Waits until the processing of the channels is completed, if it disconnected or reconnected the client itself. That processing
    ///     didn't wait for the disconnection, so it could otherwise still be using the channels when they are reset. The reading must be
    ///     stopped already.
    /// </summary>
    /// <remarks>
    ///     When other code disconnects the client, only the readers are waited for, and not the subscribers of the sequences that they
    ///     moved past: a subscriber that ignores its cancellation doesn't hold up the disconnection.
    /// </remarks>
    /// <returns>
    ///     A <see cref="Task" /> representing the asynchronous operation.
    /// </returns>
    public async Task WaitUntilDisconnectingProcessingEndsAsync()
    {
        while (true)
        {
            // Read again after waiting, since the pending tasks can start other ones
            Task[] pendingTasks =
            [
                .. _channels
                    .Select(channel => channel.Incarnation)
                    .OfType<ChannelIncarnation>()
                    .Where(incarnation => incarnation.IsDisconnectRequested)
                    .SelectMany(incarnation => incarnation.GetPendingTasks())
            ];

            if (pendingTasks.Length == 0)
                return;

            await Task.WhenAll(pendingTasks).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    /// <summary>
    ///     Restarts the reader of the channel after a rollback (see <see cref="ConsumerChannel.Rollback" />), to replay the rolled back
    ///     messages. Like the seek performed by Kafka, the restart aborts the sequences started in the meantime and stops the reader from
    ///     processing the later messages first.
    /// </summary>
    /// <param name="channel">
    ///     The channel to be restarted.
    /// </param>
    public void RestartReading(ConsumerChannel channel)
    {
        int stopGeneration;
        CancellationToken processingToken = _consumer.RequestHandler.ProcessingToken;

        // Captured when the restart is requested: a restart delayed until after a stop (and maybe a start) must not handle the requests
        // added afterwards, which belong to another restart
        lock (_restartLock)
        {
            stopGeneration = _stopGeneration;
        }

        // The rollback is usually requested by the processing, which the stop awaits: never wait for the restart. Neither tracked by
        // the incarnation of the channel, whose end it waits for, nor executed as part of it.
        DetachedTask.RunAsync(() => RestartReadingCoreAsync(channel, stopGeneration, processingToken)).FireAndForget();
    }

    protected override IEnumerable<ConsumerChannel> GetChannels() => _channels;

    protected override Task StopReadingAsync(ConsumerChannel channel)
    {
        Task stopReadingTask;

        // All in one go, so that a restart can't run in between: when the consumer is disconnected, the restart doesn't see it stopping
        // yet and would otherwise resume the reader, if it captured the new generation before the requests are cleared
        lock (_restartLock)
        {
            // Incremented before the reading is canceled, to skip the restarts that would otherwise resume the stopped reader
            _stopGeneration++;

            // Cancels the reading synchronously, before awaiting the reader
            stopReadingTask = base.StopReadingAsync(channel);

            // The stop takes over the pending restart requests: the messages to replay are processed when the reader is started again.
            // Cleared only after canceling the reading, since the pending requests keep the reader from taking the messages to replay
            // (into the sequences that the restart would abort).
            channel.ClearRestartRequests();
        }

        return stopReadingTask;
    }

    protected override async Task ReadChannelOnceAsync(ConsumerChannel channel)
    {
        channel.ReadCancellationToken.ThrowIfCancellationRequested();

        ConsumedApplicationMessage consumedMessage = await channel.ReadNextAsync().ConfigureAwait(false);
        consumedMessage.Incarnation = channel.Incarnation;

        // Clear the current activity to ensure we don't propagate the previous traceId
        Activity.Current = null;

        // The reading can be stopped, or the consumer requested to stop, while waiting for the message: it's then left to the next reader,
        // since its canceled processing would only be rolled back
        ThrowAndPutBackIfStopping(channel, consumedMessage);

        ConsumerPipelineContext context;

        try
        {
            context = await _consumer.HandleMessageAsync(consumedMessage, channel.SequenceStore).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (consumedMessage.TaskCompletionSource.Task.IsFaulted)
        {
            // The acknowledgment of the message failed while the reader awaited its sequence (e.g. timed out) and surfaced as a
            // cancellation through the failed processing (e.g. stopped by the error policy): rethrow the acknowledgment failure, for
            // the reader to exit as failed, otherwise it would exit as canceled, leaving the deliveries pending
            context = await RethrowAcknowledgmentFailureAsync(consumedMessage.TaskCompletionSource.Task).ConfigureAwait(false);
        }

        if (context.BufferedChunk != null)
        {
            channel.DeferBuffered(consumedMessage);
            return;
        }

        // The last chunk shares the outcome of the message it completed
        context = context.MessageContext;

        ConsumerChannel.PendingState state = channel.Defer(consumedMessage, out int replayCount);

        // The message wasn't added to the sequence because it was aborted (or it was added right before the abort): await the
        // abort, which commits or rolls back the messages it tracks and schedules the later messages to be replayed
        if (state == ConsumerChannel.PendingState.Untracked && context.Sequence is { IsAborted: true } abortedSequence)
        {
            await abortedSequence.AwaitProcessingAsync(false).ConfigureAwait(false);
            state = channel.Defer(consumedMessage, out replayCount);
        }

        switch (state)
        {
            case ConsumerChannel.PendingState.Resolved:
                // Committed or rolled back: a rolled back message is replayed by the next read. An acknowledgment failure is rethrown,
                // to stop the reader and disconnect, since only a new connection replays the message.
                await consumedMessage.TaskCompletionSource.Task.ConfigureAwait(false);
                return;
            case ConsumerChannel.PendingState.Tracked:
                // The sequence the message was added to (e.g. a batch) commits or rolls it back. When stopping, the pending sequences
                // are aborted and their messages replayed when the reader restarts.
                ThrowAndPutBackIfStopping(channel, consumedMessage);
                return;
            default:
                // When stopping, the message is processed again when the reader restarts
                ThrowAndPutBackIfStopping(channel, consumedMessage);

                // No sequence commits the message: it was ignored by the sequence (no subscriber stream accepted it), skipped while a
                // sequence was pending (the commit would otherwise commit the pending sequence with Kafka) or left out of an aborted
                // sequence. With Kafka, it's committed by the next commit: acknowledge it, not to keep the delivery pending until the
                // client disconnects.
                if (context is { IsSequenceStart: true, Sequence: { IsPending: true } startedSequence })
                {
                    // The sequence started by the message is rolled back through its identifier (when the sequence is aborted, it's no
                    // longer pending and its context identifier is used): acknowledge it only after the sequence is processed, unless
                    // it's rolled back and replayed in the meantime
                    context.Incarnation.RunAsync(() => AcknowledgeAfterSequenceAsync(consumedMessage, replayCount, startedSequence))
                        .FireAndForget();
                    return;
                }

                await AcknowledgeUntrackedAsync(consumedMessage).ConfigureAwait(false);
                return;
        }
    }

    private static string? GetUserProperty(MqttApplicationMessage applicationMessage, string name) =>
        applicationMessage.UserProperties?.FirstOrDefault(property => property.Name == name)?.ReadValueAsString();

    private static void ThrowAndPutBackIfStopping(ConsumerChannel channel, ConsumedApplicationMessage consumedMessage)
    {
        if (!channel.IsReadingStopping)
            return;

        // The message is neither processed nor acknowledged: put it back to process it when restarting
        channel.PutBack(consumedMessage);
        throw new OperationCanceledException(channel.ReadCancellationToken);
    }

    // Returns a context only to let the caller assign it, since awaiting the faulted acknowledgment always throws
    [ExcludeFromCodeCoverage(Justification = "The end of the method is unreachable, since awaiting the faulted acknowledgment always throws")]
    private static async Task<ConsumerPipelineContext> RethrowAcknowledgmentFailureAsync(Task acknowledgmentTask)
    {
        await acknowledgmentTask.ConfigureAwait(false);
        throw new InvalidOperationException("The acknowledgment didn't fail.");
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Exception logged")]
    private async Task AcknowledgeAfterSequenceAsync(ConsumedApplicationMessage consumedMessage, int replayCount, ISequence sequence)
    {
        try
        {
            await sequence.AwaitProcessingAsync(false).ConfigureAwait(false);

            if (consumedMessage.Channel.IsStillUntracked(consumedMessage, replayCount))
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

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Exception logged")]
    private async Task RestartReadingCoreAsync(ConsumerChannel channel, int stopGeneration, CancellationToken processingToken)
    {
        try
        {
            // If the restart is requested again while stopping, the reader is stopped already: try again to start it
            bool isCompleted;

            do
            {
                isCompleted = await TryRestartReadingAsync(channel, stopGeneration).ConfigureAwait(false);
            }
            while (!isCompleted);
        }
        catch (Exception ex)
        {
            // The reconnection stops the consumer, which takes over the pending restart requests
            _logger.LogConsumerStartError(_consumer, ex);
            _consumer.RequestHandler.RequestReconnect(processingToken);
        }
    }

    // Returns false if the restart was requested again in the meantime and must be retried. A restart overtaken by a stop never touches
    // the reader or the restart requests, which belong to the stop (and to the reader started afterwards).
    private async Task<bool> TryRestartReadingAsync(ConsumerChannel channel, int stopGeneration)
    {
        // The consumer is being stopped: the stop takes over the restart requests once it canceled the reading (see StopReadingAsync),
        // and the messages to replay are processed when the consumer is started again. The generation is captured when the restart is
        // requested, before checking the consumer status: a stop either incremented it already (and is then visible as stopping) or
        // increments it later, skipping the restart.
        if (!_consumer.IsRunning)
            return SkipRestart(channel);

        int requestsCount;
        Task stopReadingTask;

        // Started under the lock, so that it can't stop a reader started after a stop that overtook the restart
        lock (_restartLock)
        {
            if (_stopGeneration != stopGeneration)
                return SkipRestart(channel);

            requestsCount = channel.GetRestartRequestsCount();

            // The requests were taken over by a stop that completed before the restart captured the generation (e.g. stopped and
            // started again in the meantime): don't stop the healthy reader
            if (requestsCount == 0)
                return SkipRestart(channel);

            // Aborts the pending sequences, which roll back their messages as well (requesting the restart again, if not stopped yet)
            stopReadingTask = channel.StopReadingAsync();
        }

        await stopReadingTask.ConfigureAwait(false);

        lock (_restartLock)
        {
            if (_stopGeneration != stopGeneration)
                return SkipRestart(channel);

            if (channel.RemoveRestartRequests(requestsCount))
                return false;

            StartReading(channel);
        }

        return true;
    }

    private bool SkipRestart(ConsumerChannel channel)
    {
        _logger.LogRollbackRestartSkipped(_consumer, channel);
        return true;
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

        try
        {
            await channel.WriteAsync(receivedMessage, CancellationToken.None).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            // Disconnecting closes the buffer to release the native receive callback without acknowledging the delivery
            eventArgs.ProcessingFailed = true;
        }
    }
}
