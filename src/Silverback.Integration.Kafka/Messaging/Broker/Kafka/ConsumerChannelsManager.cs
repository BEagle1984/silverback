// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Confluent.Kafka;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Util;

namespace Silverback.Messaging.Broker.Kafka;

internal sealed class ConsumerChannelsManager : ConsumerChannelsManager<PartitionChannel>
{
    private static readonly TopicPartition AnyTopicPartition = new("single", Partition.Any);

    [SuppressMessage("Usage", "CA2213:Disposable fields should be disposed", Justification = "Life cycle externally handled")]
    private readonly KafkaConsumer _consumer;

    private readonly IBrokerClientCallbacksInvoker _callbacksInvoker;

    private readonly ISilverbackLogger _logger;

    private readonly ConcurrentDictionary<TopicPartition, PartitionChannel> _channels = new();

    private readonly SemaphoreSlim _messagesLimiterSemaphoreSlim;

    private bool _isDisposed;

    public ConsumerChannelsManager(KafkaConsumer consumer, IBrokerClientCallbacksInvoker callbacksInvoker, ISilverbackLogger logger)
        : base(consumer, logger)
    {
        _consumer = Check.NotNull(consumer);
        _callbacksInvoker = Check.NotNull(callbacksInvoker);
        _logger = Check.NotNull(logger);

        _messagesLimiterSemaphoreSlim = new SemaphoreSlim(
            consumer.Configuration.MaxDegreeOfParallelism,
            consumer.Configuration.MaxDegreeOfParallelism);
    }

    /// <summary>
    ///     Gets the channels that aren't dead yet, or whose restart is still pending.
    /// </summary>
    /// <returns>
    ///     A copy of the registered channels.
    /// </returns>
    public IReadOnlyCollection<PartitionChannel> GetRegisteredChannels() => [.. _channels.Values];

    /// <summary>
    ///     Gets the only channel registered for the specified partition.
    /// </summary>
    /// <param name="topicPartition">
    ///     The partition, or the one identifying the channel (see <see cref="PartitionChannel.TopicPartition" />).
    /// </param>
    /// <returns>
    ///     The channel, which might be ending, or <c>null</c>.
    /// </returns>
    public PartitionChannel? GetChannel(TopicPartition topicPartition) =>
        _channels.GetValueOrDefault(GetTopicPartitionForChannelKey(topicPartition));

    /// <summary>
    ///     Registers a new channel for the specified partition and starts reading it. The previous channel must be unregistered already.
    /// </summary>
    /// <param name="topicPartition">
    ///     The partition.
    /// </param>
    /// <param name="subscribersCancellation">
    ///     The cancellation of the subscribers, in the current start of the consumer.
    /// </param>
    /// <param name="processingToken">
    ///     The processing token of the current start of the consumer.
    /// </param>
    public void StartReading(
        TopicPartition topicPartition,
        SubscribersCancellation subscribersCancellation,
        CancellationToken processingToken)
    {
        Check.ThrowObjectDisposedIf(_isDisposed, this);

        PartitionChannel channel = new(
            _consumer.Configuration.BackpressureLimit,
            GetTopicPartitionForChannelKey(topicPartition),
            _logger);
        _channels[channel.TopicPartition] = channel;

        // Even if a stop was requested in the meantime: the reader exits at once, but a registered channel must be able to die
        StartReading(
            channel,
            new ChannelIncarnation(
                _consumer,
                processingToken,
                subscribersCancellation.GetChannelTokenSource(channel.TopicPartition),
                messages =>
                {
                    channel.ResolveRecords(messages);
                    return true;
                },
                _consumer.IsPausedAtEnd));
    }

    public void Unregister(PartitionChannel channel) =>
        _channels.TryRemove(new KeyValuePair<TopicPartition, PartitionChannel>(channel.TopicPartition, channel));

    /// <summary>
    ///     Writes the record or end of partition to the channel, waiting for the reader to make room for it if the buffer is full.
    /// </summary>
    /// <param name="channel">
    ///     The channel.
    /// </param>
    /// <param name="consumeResult">
    ///     The polled record or end of partition.
    /// </param>
    /// <returns>
    ///     <c>true</c> if the result was written, or <c>false</c> if the channel is ending.
    /// </returns>
    public bool Write(PartitionChannel channel, ConsumeResult<byte[]?, byte[]?> consumeResult)
    {
        Check.ThrowObjectDisposedIf(_isDisposed, this);

        _logger.LogMessageWritingToChannel(_consumer, consumeResult, channel);

        // There's unfortunately no async version of Confluent.Kafka.IConsumer.Consume() so we need to run
        // synchronously to stay within a single long-running thread with the Consume loop.
        return channel.WriteAsync(consumeResult).SafeWait();
    }

    protected override IEnumerable<PartitionChannel> GetChannels() => _channels.Values;

    // The messages in the channel and the ones being aborted are consumed again by the next channel
    protected override void EndChannel(PartitionChannel channel) => _consumer.EndChannel(channel);

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);

        if (_isDisposed)
            return;

        _messagesLimiterSemaphoreSlim.Dispose();

        _isDisposed = true;
    }

    protected override async Task ReadChannelOnceAsync(PartitionChannel channel)
    {
        ConsumeResult<byte[]?, byte[]?> consumeResult = await channel.ReadAsync().ConfigureAwait(false);

        // Like the buffered records, the record taken by a stopping reader is consumed again after the seek performed by a
        // restart or rollback, or after the partition is reassigned
        channel.ReadCancellationToken.ThrowIfCancellationRequested();

        // Requested while waiting for the record (e.g. by a batch failed after its max wait time)
        if (channel.IsStopRequested)
            return;

        if (consumeResult.IsPartitionEOF)
        {
            // Not if it's reported again meanwhile
            channel.UnreadEnds.TryRemove(KeyValuePair.Create(consumeResult.TopicPartition, consumeResult));

            _logger.LogEndOfPartition(consumeResult, _consumer);

            KafkaPartitionEofCallbackContext context = new(consumeResult.TopicPartition, _consumer);
            await _callbacksInvoker.InvokeAsync<IKafkaPartitionEofCallback>(callback => callback.OnEndOfTopicPartitionReachedAsync(context))
                .ConfigureAwait(false);

            await OnRecordReadAsync(channel, consumeResult.TopicPartition, null).ConfigureAwait(false);

            return;
        }

        KafkaOffset offset = new(consumeResult.TopicPartitionOffset, channel.InstanceId);
        DeliveryLedger ledger = channel.Incarnation!.Ledger;
        ledger.Add(new BrokerMessage(offset));

        try
        {
            await ProcessRecordAsync(channel, consumeResult).ConfigureAwait(false);
        }
        catch (Exception)
        {
            ledger.Leave(offset, channel.IsReadingStopping ? DeliveryOutcome.Released : DeliveryOutcome.Stopped);
            throw;
        }

        // Ignored by the ledger if the message has an outcome, or belongs to a transaction that decides it later
        if (channel.IsReadingStopping)
        {
            ledger.Leave(offset, DeliveryOutcome.Released);
        }
        else if (ledger.TryDrop(offset))
        {
            _logger.LogDroppedMessageSkipped(_consumer, offset);
            await _consumer.RequestHandler.CommitSkippedAsync([offset]).ConfigureAwait(false);
        }

        await OnRecordReadAsync(channel, consumeResult.TopicPartition, consumeResult.Offset).ConfigureAwait(false);
    }

    private async Task ProcessRecordAsync(PartitionChannel channel, ConsumeResult<byte[]?, byte[]?> consumeResult)
    {
        // Even if there are fewer channels than slots: other partitions can be assigned while the message is being processed
        await _messagesLimiterSemaphoreSlim.WaitAsync(channel.ReadCancellationToken).ConfigureAwait(false);

        try
        {
            // The slot can still be granted while the reading is being canceled
            channel.ReadCancellationToken.ThrowIfCancellationRequested();

            await _consumer.HandleMessageAsync(
                    consumeResult.Message,
                    consumeResult.TopicPartitionOffset,
                    channel.SequenceStore,
                    channel.InstanceId)
                .ConfigureAwait(false);
        }
        finally
        {
            _messagesLimiterSemaphoreSlim.Release();
        }
    }

    // A stopping reader leaves its pending sequences to be aborted: the records are consumed again by the next reader
    private ValueTask OnRecordReadAsync(PartitionChannel channel, TopicPartition topicPartition, Offset? offset) =>
        channel.IsReadingStopping
            ? ValueTask.CompletedTask
            : _consumer.OnRecordReadAsync(channel, topicPartition, offset);

    private TopicPartition GetTopicPartitionForChannelKey(TopicPartition topicPartition) =>
        _consumer.Configuration.ProcessPartitionsIndependently ? topicPartition : AnyTopicPartition;
}
