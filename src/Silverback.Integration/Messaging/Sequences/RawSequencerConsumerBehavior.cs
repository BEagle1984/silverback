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
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Diagnostics;
using Silverback.Messaging.Sequences.Chunking;
using Silverback.Util;
using ActivitySources = Silverback.Messaging.Diagnostics.ActivitySources;

namespace Silverback.Messaging.Sequences;

/// <summary>
///     Collects the chunks of the chunked messages. With MQTT they are collected in memory and the rest of the pipeline is executed once,
///     for the whole message. With Kafka each one is added to its sequence, using the available implementations of
///     <see cref="ISequenceReader" />.
/// </summary>
public class RawSequencerConsumerBehavior : SequencerConsumerBehaviorBase
{
    private readonly ISilverbackLogger<RawSequencerConsumerBehavior> _logger;

    /// <summary>
    ///     Initializes a new instance of the <see cref="RawSequencerConsumerBehavior" /> class.
    /// </summary>
    /// <param name="sequenceReaders">
    ///     The <see cref="ISequenceReader" /> implementations to be used.
    /// </param>
    /// <param name="logger">
    ///     The <see cref="ISilverbackLogger" />.
    /// </param>
    public RawSequencerConsumerBehavior(
        IEnumerable<ISequenceReader> sequenceReaders,
        ISilverbackLogger<RawSequencerConsumerBehavior> logger)
        : base(sequenceReaders.Where(reader => reader.HandlesRawMessages), logger)
    {
        _logger = logger;
    }

    /// <inheritdoc cref="ISorted.SortIndex" />
    public override int SortIndex => BrokerBehaviorsSortIndexes.Consumer.RawSequencer;

    /// <inheritdoc cref="SequencerConsumerBehaviorBase.HandleAsync" />
    public override ValueTask HandleAsync(ConsumerPipelineContext context, ConsumerBehaviorHandler next, CancellationToken cancellationToken)
    {
        Check.NotNull(context);
        Check.NotNull(next);

        return context.Consumer is IChunkAssemblingConsumer consumer
            ? HandleCoreAsync(context, consumer, next, cancellationToken)
            : base.HandleAsync(context, next, cancellationToken);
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

    // The chunks are only staged in the context: the transaction handler adds them to their message once their pipeline completed
    private async ValueTask HandleCoreAsync(
        ConsumerPipelineContext context,
        IChunkAssemblingConsumer consumer,
        ConsumerBehaviorHandler next,
        CancellationToken cancellationToken)
    {
        ChunkHeaders headers = ChunkHeaders.Read(context.Envelope.Headers);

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

        if (index >= 0 && !headers.IsPartOfMessage)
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
