// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Diagnostics;
using Silverback.Messaging.Sequences.Chunking;
using Silverback.Util;
using ActivitySources = Silverback.Messaging.Diagnostics.ActivitySources;

namespace Silverback.Messaging.Sequences;

/// <summary>
///     Collects the chunks of the chunked messages. Where the message must be complete to be processed (with MQTT, and with Kafka when it's
///     consumed in a batch, a custom sequence or a stream, or when the partitions are processed together), they are collected in memory and
///     the rest of the pipeline is executed once, for the whole message. Otherwise each one is added to its sequence, using the available
///     implementations of <see cref="ISequenceReader" />.
/// </summary>
public class RawSequencerConsumerBehavior : SequencerConsumerBehaviorBase
{
    private readonly ISilverbackLogger<RawSequencerConsumerBehavior> _logger;

    private readonly bool _hasCustomSequenceReader;

    /// <summary>
    ///     Initializes a new instance of the <see cref="RawSequencerConsumerBehavior" /> class.
    /// </summary>
    /// <param name="sequenceReaders">
    ///     The <see cref="ISequenceReader" /> implementations to be used.
    /// </param>
    /// <param name="logger">
    ///     The <see cref="ISilverbackLogger" />.
    /// </param>
    [SuppressMessage("ReSharper", "PossibleMultipleEnumeration", Justification = "The service provider resolves the readers as an array")]
    public RawSequencerConsumerBehavior(
        IEnumerable<ISequenceReader> sequenceReaders,
        ISilverbackLogger<RawSequencerConsumerBehavior> logger)
        : base(sequenceReaders.Where(reader => reader.HandlesRawMessages), logger)
    {
        _logger = logger;
        _hasCustomSequenceReader = sequenceReaders.Any(reader => !reader.HandlesRawMessages && reader.IsCustom());
    }

    /// <inheritdoc cref="ISorted.SortIndex" />
    public override int SortIndex => BrokerBehaviorsSortIndexes.Consumer.RawSequencer;

    /// <inheritdoc cref="SequencerConsumerBehaviorBase.HandleAsync" />
    public override ValueTask HandleAsync(ConsumerPipelineContext context, ConsumerBehaviorHandler next, CancellationToken cancellationToken)
    {
        Check.NotNull(context);
        Check.NotNull(next);

        if (context.Consumer is not IChunkAssemblingConsumer consumer)
            return base.HandleAsync(context, next, cancellationToken);

        ChunkHeaders headers = ChunkHeaders.Read(context.Envelope.Headers);

        // It doesn't belong to any message, but it isn't another message that would break the incomplete one either
        if (headers.Index is { } index and < 0)
        {
            if (!TryLeaveToNextReader(context))
                _logger.LogStrayChunkSkipped(context.Envelope, index);

            return default;
        }

        return MustBufferChunks(context, consumer)
            ? HandleCoreAsync(context, consumer, headers, next, cancellationToken)
            : base.HandleAsync(context, next, cancellationToken);
    }

    /// <summary>
    ///     Skips the incomplete chunked message that precedes the specified message in its partition, after the error policies skipped or
    ///     moved that message without it being passed to this behavior (or before this behavior recognized it). With a cumulative commit
    ///     only, as for any other message that breaks the chunked one.
    /// </summary>
    /// <param name="context">
    ///     The context of the skipped message.
    /// </param>
    /// <returns>
    ///     A <see cref="Task" /> representing the asynchronous operation.
    /// </returns>
    internal static async Task BreakIncompleteMessageAsync(ConsumerPipelineContext context)
    {
        if (context.Consumer is not (ICumulativeCommitConsumer and IChunkAssemblingConsumer) ||
            context.Sequence != null || IsStoppingOrReadingCanceled(context, context.StoppingToken))
        {
            return;
        }

        if (context.GetOpenChunkedMessage() is { } openMessage)
        {
            // Not committed on its own, since it would have committed the received chunks too
            openMessage.ShareOutcomeWith(context.Envelope.BrokerMessageIdentifier);
            await TrySkipAsync(openMessage, context).ConfigureAwait(false);
        }

        if (GetPendingChunkSequence(context) is { } sequence)
            await sequence.AbortIfIncompleteAsync().ConfigureAwait(false);
    }

    /// <inheritdoc cref="SequencerConsumerBehaviorBase.PublishSequenceAsync" />
    protected override ValueTask PublishSequenceAsync(ConsumerPipelineContext context, ConsumerBehaviorHandler next, CancellationToken cancellationToken)
    {
        Check.NotNull(context);
        Check.NotNull(next);

        Task processingTask = context.Incarnation.RunAsync(async () => await next(context, cancellationToken).ConfigureAwait(false));

        context.ProcessingTask ??= processingTask;

        return default;
    }

    /// <inheritdoc cref="SequencerConsumerBehaviorBase.AwaitOtherBehaviorIfNeededAsync" />
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Catched in the sequence handling methods")]
    protected override async ValueTask AwaitOtherBehaviorIfNeededAsync(ISequence sequence)
    {
        try
        {
            if (sequence is ISequenceImplementation sequenceImpl)
                await sequenceImpl.SequencerBehaviorsTask.ConfigureAwait(false);
        }
        catch
        {
            // Ignore (handled monitoring the processing task)
        }
    }

    /// <inheritdoc cref="SequencerConsumerBehaviorBase.BreakPendingSequencesAsync" />
    private protected override async ValueTask BreakPendingSequencesAsync(ConsumerPipelineContext context)
    {
        if (context.Consumer is IChunkAssemblingConsumer && GetPendingChunkSequence(context) is { } sequence)
            await sequence.AbortIfIncompleteAsync().ConfigureAwait(false);
    }

    /// <inheritdoc cref="SequencerConsumerBehaviorBase.TryContinueSequenceAsync" />
    private protected override async ValueTask<bool> TryContinueSequenceAsync(ConsumerPipelineContext context, ISequence sequence)
    {
        if (context.Consumer is not IChunkAssemblingConsumer)
            return true;

        // The last chunk is repeated, or the first one of another message with the same key is missing
        if (sequence is ChunkSequence { IsComplete: true })
        {
            _logger.LogStrayChunkSkipped(context.Envelope, GetChunkIndex(context));
            return false;
        }

        if (GetPendingChunkSequence(context) is not { LastIndex: { } lastIndex } chunkSequence)
            return true;

        // Another message (e.g. a chunk whose first one is missing)
        if (sequence != chunkSequence)
        {
            await chunkSequence.AbortIfIncompleteAsync().ConfigureAwait(false);
            return true;
        }

        int index = GetChunkIndex(context);

        if (index < lastIndex)
        {
            _logger.LogStrayChunkSkipped(context.Envelope, index);
            return false;
        }

        if (index <= lastIndex + 1)
            return true;

        // A chunk is missing
        await chunkSequence.AbortIfIncompleteAsync().ConfigureAwait(false);
        return false;
    }

    private static int GetChunkIndex(ConsumerPipelineContext context) => ChunkHeaders.Read(context.Envelope.Headers).Index!.Value;

    // At most one is pending, since each message breaks the previous one
    private static ChunkSequence? GetPendingChunkSequence(ConsumerPipelineContext context) =>
        context.SequenceStore.GetPendingSequences().OfType<ChunkSequence>().FirstOrDefault();

    // The reading is about to end, and the next reader consumes the incomplete messages again from their first chunk. An exception can't be
    // thrown instead, since the error policies would handle it as long as the reading isn't canceled. The token passed along the pipeline
    // isn't considered, since it can be replaced by the behaviors: nothing would consume the chunk again if the reading didn't end.
    private static bool TryLeaveToNextReader(ConsumerPipelineContext context)
    {
        if (!IsStoppingOrReadingCanceled(context, context.StoppingToken))
            return false;

        context.BufferedChunk = new BufferedChunk();
        return true;
    }

    // Skips the incomplete message. Returns false if the chunk being handled was left to the next reader, because the reading is about to
    // end (e.g. the message couldn't be skipped and the consumer is stopping).
    private static async Task<bool> TrySkipAsync(BufferedChunkedMessage message, ConsumerPipelineContext context)
    {
        context.Incarnation.ChunkedMessages.Remove(message);
        await message.SkipAsync().ConfigureAwait(false);

        return !TryLeaveToNextReader(context);
    }

    // The chunks of a message are always consecutive in their partition: any other message means that the open one will never be completed.
    // It's skipped first, since a cumulative commit of the other message would commit its chunks. Returns false if the message being
    // handled was left to the next reader.
    private static async Task<bool> TryBreakOpenMessageAsync(
        ConsumerPipelineContext context,
        IChunkAssemblingConsumer consumer,
        ChunkHeaders headers)
    {
        if (context.GetOpenChunkedMessage() is not { } openMessage ||
            IsChunkOf(openMessage, consumer.GetChunkedMessageKey(context.Envelope), headers))
        {
            return true;
        }

        return !TryLeaveToNextReader(context) && await TrySkipAsync(openMessage, context).ConfigureAwait(false);
    }

    private static bool IsChunkOf(BufferedChunkedMessage message, ChunkedMessageKey? key, ChunkHeaders headers) =>
        headers.IsPartOfMessage && message.Key.Equals(key);

    // The payload is read while the pipeline of its chunk is still running, since its stream belongs to the previous behaviors
    private static ValueTask<byte[]?> ReadPayloadAsync(ConsumerPipelineContext context) => context.Envelope.RawMessage.ReadAllAsync();

    // If there isn't enough memory it fails here, while the chunk can still be handled alone, and the message is skipped as incomplete
    private static BufferedChunk CreateChunk(BufferedChunkedMessage message, int index, byte[]? payload = null)
    {
        message.Reserve(payload?.Length ?? 0);

        return new BufferedChunk(message, index, payload);
    }

    // The message is processed in its own activity, since the ones of its chunks end with their pipelines
    private static async Task ProcessAsync(BufferedChunkedMessage message, ConsumerBehaviorHandler next, CancellationToken cancellationToken)
    {
        ConsumerPipelineContext context = message.Context;

        using Activity activity = ActivitySources.StartAssembledMessageConsumeActivity(context.Envelope);
        activity.SetTag(ActivityTagNames.SequenceId, message.Key.SequenceId);

        context.ServiceProvider.GetRequiredService<IActivityEnricherFactory>()
            .GetEnricher(context.Envelope.Endpoint.Configuration, context.ServiceProvider)
            .EnrichInboundActivity(activity, context.Envelope);

        await next(context, cancellationToken).ConfigureAwait(false);
    }

    // The message is complete, but the producer might have been interrupted before while producing it in more chunks
    private static async Task HandleSingleChunkAsync(
        ConsumerPipelineContext context,
        BufferedChunkedMessage? message,
        int index,
        ConsumerBehaviorHandler next,
        CancellationToken cancellationToken)
    {
        if (index > 0 || message == null || await TrySkipAsync(message, context).ConfigureAwait(false))
            await next(context, cancellationToken).ConfigureAwait(false);
    }

    private static async Task ContinueMessageAsync(
        ConsumerPipelineContext context,
        BufferedChunkedMessage message,
        int index,
        ChunkHeaders headers,
        ConsumerBehaviorHandler next,
        CancellationToken cancellationToken)
    {
        BufferedChunk chunk = CreateChunk(message, index, await ReadPayloadAsync(context).ConfigureAwait(false));

        if (!message.IsCompletedBy(index, headers))
        {
            context.BufferedChunk = chunk;
            return;
        }

        context.Incarnation.ChunkedMessages.Remove(message);
        message.Add(chunk, context.Envelope.BrokerMessageIdentifier);
        message.Assemble();
        context.ChunkedMessage = message;

        // The rest of the pipeline is executed with the context of the first chunk only. If a previous behavior calls next again (e.g. after
        // a failure), nothing is left to be executed, as for any other message, and this chunk isn't processed as if it was the message.
        context.CurrentStepIndex = context.Pipeline.Count;

        await message.RunAsync(() => ProcessAsync(message, next, cancellationToken)).ConfigureAwait(false);
    }

    // Until its last chunk is received, the message is only a part of the one to be added to the batch, sequence or stream, or would block the
    // messages of the other partitions
    private bool MustBufferChunks(ConsumerPipelineContext context, IChunkAssemblingConsumer consumer) =>
        consumer.AlwaysBuffersChunks || _hasCustomSequenceReader ||
        context.Envelope.Endpoint.Configuration is { Batch: not null } or { AllowStreaming: true };

    // The chunks are only staged in the context: the transaction handler adds them to their message once their pipeline completed
    private async ValueTask HandleCoreAsync(
        ConsumerPipelineContext context,
        IChunkAssemblingConsumer consumer,
        ChunkHeaders headers,
        ConsumerBehaviorHandler next,
        CancellationToken cancellationToken)
    {
        if (!await TryBreakOpenMessageAsync(context, consumer, headers).ConfigureAwait(false))
            return;

        if (headers.Index is not { } index)
        {
            await next(context, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (TryLeaveToNextReader(context))
            return;

        ChunkedMessageKey? key = consumer.GetChunkedMessageKey(context.Envelope);
        BufferedChunkedMessage? message = key == null ? null : context.Incarnation.ChunkedMessages.Find(key.Value);

        if (key != null && headers.IsPartOfMessage)
            Activity.Current?.SetTag(ActivityTagNames.SequenceId, key.Value.SequenceId);

        if (!headers.IsPartOfMessage)
        {
            await HandleSingleChunkAsync(context, message, index, next, cancellationToken).ConfigureAwait(false);
        }
        else if (key != null && index == 0)
        {
            await StartMessageAsync(context, key.Value, headers, message).ConfigureAwait(false);
        }
        else if (message == null || index < message.LastIndex)
        {
            _logger.LogStrayChunkSkipped(context.Envelope, index);
        }
        else if (index == message.LastIndex)
        {
            context.BufferedChunk = CreateChunk(message, index);
        }
        else if (index == message.LastIndex + 1)
        {
            await ContinueMessageAsync(context, message, index, headers, next, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await TrySkipAsync(message, context).ConfigureAwait(false);
        }
    }

    private async Task StartMessageAsync(
        ConsumerPipelineContext context,
        ChunkedMessageKey key,
        ChunkHeaders headers,
        BufferedChunkedMessage? previousMessage)
    {
        byte[]? payload = await ReadPayloadAsync(context).ConfigureAwait(false);

        // The message is produced again from its first chunk
        if (previousMessage != null && !await TrySkipAsync(previousMessage, context).ConfigureAwait(false))
            return;

        context.BufferedChunk = CreateChunk(new BufferedChunkedMessage(key, headers.Count, context, _logger), 0, payload);
    }
}
