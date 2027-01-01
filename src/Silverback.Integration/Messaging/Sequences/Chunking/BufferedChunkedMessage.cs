// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;

namespace Silverback.Messaging.Sequences.Chunking;

/// <summary>
///     A chunked message whose chunks are collected in memory, to process it once it's complete. It's processed, committed and rolled back
///     in the <see cref="ConsumerPipelineContext" /> of its first chunk.
/// </summary>
/// <remarks>
///     Used only by the reading loop, which processes one chunk at a time: it isn't synchronized.
/// </remarks>
[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "The MemoryStream holds no resources and becomes the raw message")]
internal sealed class BufferedChunkedMessage
{
    private readonly ISilverbackLogger _logger;

    private readonly int? _chunksCount;

    private readonly TimeSpan _timeout;

    // What the behaviors stored for the message (e.g. in the SilverbackContext) flows with the execution context of the first chunk
    private readonly ExecutionContext? _executionContext = ExecutionContext.Capture();

    private readonly List<IBrokerMessageIdentifier> _identifiers = [];

    private readonly MemoryStream _content = new();

    public BufferedChunkedMessage(ChunkedMessageKey key, int? chunksCount, ConsumerPipelineContext context, ISilverbackLogger logger)
    {
        Key = key;
        _chunksCount = chunksCount;
        Context = context;
        _logger = logger;

        _timeout = context.Envelope.Endpoint.Configuration.EffectiveChunkTimeout;
        RemainingTime = _timeout;
        TimeProvider = context.ServiceProvider.GetRequiredService<TimeProvider>();
    }

    public ChunkedMessageKey Key { get; }

    /// <summary>
    ///     Gets the context of the first chunk, which is the one of the message.
    /// </summary>
    public ConsumerPipelineContext Context { get; }

    /// <summary>
    ///     Gets the index of the last chunk that was added, or -1 if none was added yet.
    /// </summary>
    public int LastIndex { get; private set; } = -1;

    /// <summary>
    ///     Gets a value indicating whether all the chunks were received, so that the message can be processed.
    /// </summary>
    public bool IsComplete { get; private set; }

    /// <summary>
    ///     Gets the time left to wait for the next chunk. Only the time spent waiting for the messages counts (see
    ///     <see cref="BufferedChunkedMessages.WaitAsync" />).
    /// </summary>
    public TimeSpan RemainingTime { get; private set; }

    public TimeProvider TimeProvider { get; }

    /// <summary>
    ///     Gets the identifiers of the chunks that were added, including the repeated ones.
    /// </summary>
    public IReadOnlyCollection<IBrokerMessageIdentifier> BrokerMessageIdentifiers => _identifiers;

    /// <summary>
    ///     Gets the identifiers to be used to commit the message, set once it's complete or skipped.
    /// </summary>
    public IReadOnlyCollection<IBrokerMessageIdentifier> CommitIdentifiers { get; private set; } = [];

    public bool IsCompletedBy(int index, ChunkHeaders headers) => headers.IsLast || index == _chunksCount - 1;

    /// <summary>
    ///     Reserves the memory for the content and the identifier of the next chunk, so that adding it can't fail.
    /// </summary>
    /// <param name="length">
    ///     The length of the content.
    /// </param>
    public void Reserve(int length)
    {
        long currentLength = _content.Length;

        // Unlike the Capacity, the length grows the buffer by more than required, to avoid copying the whole content for each chunk
        _content.SetLength(currentLength + length);
        _content.SetLength(currentLength);

        _identifiers.EnsureCapacity(_identifiers.Count + 1);
    }

    /// <summary>
    ///     Adds a chunk. If it repeats the last one, it only shares the outcome of the message.
    /// </summary>
    /// <param name="chunk">
    ///     The chunk.
    /// </param>
    /// <param name="brokerMessageIdentifier">
    ///     The identifier of the chunk.
    /// </param>
    public void Add(BufferedChunk chunk, IBrokerMessageIdentifier brokerMessageIdentifier)
    {
        ShareOutcomeWith(brokerMessageIdentifier);

        if (chunk.Index == LastIndex)
            return;

        _content.Write(chunk.Payload);
        LastIndex = chunk.Index;
        RemainingTime = _timeout;
    }

    /// <summary>
    ///     Makes another message (e.g. a repeated chunk) share the outcome of this one, without adding its content.
    /// </summary>
    /// <param name="brokerMessageIdentifier">
    ///     The identifier of the other message.
    /// </param>
    public void ShareOutcomeWith(IBrokerMessageIdentifier brokerMessageIdentifier)
    {
        _identifiers.Add(brokerMessageIdentifier);
        Context.JoinTransaction(brokerMessageIdentifier);
    }

    public void ReduceRemainingTime(TimeSpan waitedTime)
    {
        RemainingTime -= waitedTime;

        // The missing chunks can't be received yet
        if (RemainingTime <= TimeSpan.Zero && Context.Incarnation.IsInputPaused(Context.Envelope.BrokerMessageIdentifier))
            RemainingTime = _timeout;
    }

    /// <summary>
    ///     Replaces the payload of the first chunk with the one of the whole message, once the last chunk was added.
    /// </summary>
    public void Assemble()
    {
        _content.Position = 0;
        Context.Envelope.RawMessage = _content;
        IsComplete = true;

        ShareOutcome();
    }

    /// <summary>
    ///     Skips the incomplete message without applying the error policies. It never throws: if it fails, the consumer is stopped, unless
    ///     the commit is cumulative and the message is covered by the next one.
    /// </summary>
    /// <returns>
    ///     A <see cref="Task" /> representing the asynchronous operation.
    /// </returns>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Exception logged and consumer stopped if necessary")]
    public Task SkipAsync() =>
        RunAsync(async () =>
        {
            _logger.LogIncompleteChunkedMessageSkipped(Context.Envelope, LastIndex);

            // Even if the rollback fails, since the next commit covers the message
            if (Context.Consumer is ICumulativeCommitConsumer)
                Context.ReportOutcome(DeliveryOutcome.Skipped);

            try
            {
                ShareOutcome();

                using (Context)
                {
                    await Context.TransactionManager.RollbackAsync(null, commitConsumer: true).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                _logger.LogIncompleteChunkedMessageDiscardError(Context.Envelope, ex);

                if (Context.Consumer is not ICumulativeCommitConsumer)
                    Context.Incarnation.RequestStop(Context.Envelope.BrokerMessageIdentifier);
            }
        });

    /// <summary>
    ///     Rolls back the incomplete message because the reading ended, to consume it again from its first chunk. It never throws.
    /// </summary>
    /// <returns>
    ///     A <see cref="Task" /> representing the asynchronous operation.
    /// </returns>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Exception logged")]
    public Task AbortAsync() =>
        RunAsync(async () =>
        {
            try
            {
                using (Context)
                {
                    await Context.TransactionManager
                        .RollbackAsync(null, throwIfAlreadyCommitted: false, stopConsuming: false)
                        .ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                _logger.LogIncompleteChunkedMessageDiscardError(Context.Envelope, ex);
            }
        });

    /// <summary>
    ///     Executes the function in the execution context of the first chunk, as if it was started while processing that chunk.
    /// </summary>
    /// <param name="function">
    ///     The function to be executed.
    /// </param>
    /// <returns>
    ///     The <see cref="Task" /> returned by the function.
    /// </returns>
    public Task RunAsync(Func<Task> function)
    {
        // The flow was suppressed
        if (_executionContext == null)
            return function.Invoke();

        Task task = Task.CompletedTask;
        ExecutionContext.Run(_executionContext, _ => task = function.Invoke(), null);
        return task;
    }

    private void ShareOutcome()
    {
        CommitIdentifiers = ((IChunkAssemblingConsumer)Context.Consumer).GroupChunks(_identifiers);
        Context.ChunkedMessage = this;
    }
}
