// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Silverback.Messaging.Consuming.Transaction;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Sequences;
using Silverback.Messaging.Sequences.Chunking;
using Silverback.Util;

namespace Silverback.Messaging.Broker.Behaviors;

/// <summary>
///     The context that is passed along the consumer behaviors pipeline.
/// </summary>
public sealed class ConsumerPipelineContext : IDisposable
{
    private readonly System.Threading.Lock _disposeLock = new();

    private SharedServiceScope? _serviceScope;

    private IInboundEnvelope _envelope;

    private bool _isDisposed;

    [SuppressMessage("Style", "IDE0032:Use auto property", Justification = "Backing field must be set to null in reset")]
    private ISilverbackContext? _silverbackContext;

    /// <summary>
    ///     Initializes a new instance of the <see cref="ConsumerPipelineContext" /> class.
    /// </summary>
    /// <param name="envelope">
    ///     The envelope containing the message being processed.
    /// </param>
    /// <param name="consumer">
    ///     The <see cref="IConsumer" /> that triggered this pipeline.
    /// </param>
    /// <param name="sequenceStore">
    ///     The <see cref="ISequenceStore" /> used to temporary store the pending sequences being consumed.
    /// </param>
    /// <param name="pipeline">
    ///     The behaviors composing the pipeline.
    /// </param>
    /// <param name="serviceProvider">
    ///     The <see cref="IServiceProvider" /> to be used to resolve the required services.
    /// </param>
    public ConsumerPipelineContext(
        IInboundEnvelope envelope,
        IConsumer consumer,
        ISequenceStore sequenceStore,
        IReadOnlyList<IConsumerBehavior> pipeline,
        IServiceProvider serviceProvider)
    {
        _envelope = Check.NotNull(envelope);
        Consumer = Check.NotNull(consumer);
        SequenceStore = Check.NotNull(sequenceStore);
        Pipeline = Check.NotNull(pipeline);
        ServiceProvider = Check.NotNull(serviceProvider);

        // Captured now, since the store might be reused by the next incarnation of the channel. The stores that don't belong to a channel
        // (e.g. of a custom broker) don't have any.
        Incarnation = (sequenceStore as SequenceStore)?.Incarnation ?? new ChannelIncarnation(consumer);
    }

    /// <summary>
    ///     Gets the <see cref="IConsumer" /> that triggered this pipeline.
    /// </summary>
    public IConsumer Consumer { get; }

    /// <summary>
    ///     Gets the <see cref="ISequenceStore" /> used to temporary store the pending sequences being consumed.
    /// </summary>
    public ISequenceStore SequenceStore { get; }

    /// <summary>
    ///     Gets the behaviors composing the pipeline.
    /// </summary>
    public IReadOnlyList<IConsumerBehavior> Pipeline { get; }

    /// <summary>
    ///     Gets the <see cref="ISilverbackContext" />.
    /// </summary>
    public ISilverbackContext SilverbackContext => _silverbackContext ??= ServiceProvider.GetRequiredService<ISilverbackContext>();

    /// <summary>
    ///     Gets the <see cref="ISequence" /> that the current message belongs to.
    /// </summary>
    public ISequence? Sequence { get; private set; }

    /// <summary>
    ///     Gets a value indicating whether the current message was recognized as the beginning of a new sequence.
    /// </summary>
    public bool IsSequenceStart { get; private set; }

    /// <summary>
    ///     Gets a value indicating whether the current message was recognized as the end of the sequence.
    /// </summary>
    public bool IsSequenceEnd { get; private set; }

    /// <summary>
    ///     Gets the <see cref="IServiceProvider" /> to be used to resolve the necessary services.
    /// </summary>
    public IServiceProvider ServiceProvider { get; private set; }

    /// <summary>
    ///     Gets the <see cref="IConsumerTransactionManager" /> that is handling the current pipeline transaction.
    /// </summary>
    public IConsumerTransactionManager TransactionManager
    {
        get
        {
            if (field == null)
                throw new InvalidOperationException("The transaction manager is not initialized.");

            return field;
        }

        internal set
        {
            if (field != null)
                throw new InvalidOperationException("The transaction manager is already initialized.");

            field = value;
        }
    }

    /// <summary>
    ///     Gets or sets the envelopes containing the messages being processed.
    /// </summary>
    public IInboundEnvelope Envelope
    {
        get => _envelope;
        set => _envelope = Check.NotNull(value);
    }

    /// <summary>
    ///     Gets the <see cref="Task" /> representing the message processing when it is not directly awaited (e.g., when starting the
    ///     processing of a <see cref="Sequence" />. This <see cref="Task" /> will complete when all subscribers return.
    /// </summary>
    public Task? ProcessingTask { get; internal set; }

    /// <summary>
    ///     Gets the index of the current step in the pipeline.
    /// </summary>
    public int CurrentStepIndex { get; internal set; }

    /// <summary>
    ///     Gets or sets the unbounded sequence that the message was pushed to when streaming, which isn't set as the
    ///     <see cref="Sequence" /> since the message doesn't actually belong to a sequence.
    /// </summary>
    internal ISequence? UnboundedSequence { get; set; }

    /// <summary>
    ///     Gets or sets the chunk that leaves the pipeline without an outcome, or <c>null</c> if the message has one.
    /// </summary>
    internal BufferedChunk? BufferedChunk { get; set; }

    /// <summary>
    ///     Gets or sets the chunked message collected in memory whose outcome is decided by this pipeline, because it was completed by this
    ///     chunk or it's being discarded, or <c>null</c>. It's set for its first chunk as well, whose context is the one of the message.
    /// </summary>
    internal BufferedChunkedMessage? ChunkedMessage { get; set; }

    /// <summary>
    ///     Gets the context of the message being processed, which is another one if this chunk completed a <see cref="ChunkedMessage" />.
    /// </summary>
    internal ConsumerPipelineContext MessageContext => ChunkedMessage?.Context ?? this;

    /// <summary>
    ///     Gets the <see cref="CancellationToken" /> that is canceled when the consumer is stopped or, with Kafka, when the partition is sought.
    ///     The one passed along the pipeline can be replaced by the behaviors (e.g. to apply a timeout).
    /// </summary>
    internal CancellationToken StoppingToken { get; init; }

    /// <summary>
    ///     Gets the <see cref="ChannelIncarnation" /> that is processing the message.
    /// </summary>
    internal ChannelIncarnation Incarnation { get; private init; }

    /// <summary>
    ///     Gets the transaction that the message belongs to in the <see cref="DeliveryLedger" />, together with the other messages of the
    ///     sequence that it started or the other chunks of the message.
    /// </summary>
    internal DeliveryTransaction DeliveryTransaction { get; private init; } = new();

    /// <summary>
    ///     Gets a value indicating whether the transaction was committed to the consumer, or is being committed, and therefore can't be
    ///     rolled back anymore (see <see cref="ConsumerTransactionManager.IsRollbackPrevented" />).
    /// </summary>
    internal bool IsRollbackPrevented => TransactionManager is ConsumerTransactionManager { IsRollbackPrevented: true };

    /// <summary>
    ///     Gets the identifiers to be used to commit after successful processing.
    /// </summary>
    /// <returns>
    ///     The identifiers to be used to commit.
    /// </returns>
    public IReadOnlyCollection<IBrokerMessageIdentifier> GetCommitIdentifiers() =>
        Sequence?.GetCommitIdentifiers() ?? ChunkedMessage?.CommitIdentifiers ?? [Envelope.BrokerMessageIdentifier];

    /// <summary>
    ///     Gets the identifiers to be used to roll back in case of error.
    /// </summary>
    /// <returns>
    ///     The identifiers to be used to roll back.
    /// </returns>
    public IReadOnlyCollection<IBrokerMessageIdentifier> GetRollbackIdentifiers()
    {
        // Roll back the failed message (or its sequence) and all the pending sequences, which are aborted anyway: the consumer rolls
        // back to the lowest of these identifiers, like a seek. The failed sequence isn't necessarily pending anymore (e.g. a batch
        // completed by the timeout leaves the store before the error policies are applied, while the next batch may start in the
        // meantime) and a pending sequence doesn't necessarily track any message (e.g. a batch started by an ignored message).
        HashSet<IBrokerMessageIdentifier> identifiers = [Envelope.BrokerMessageIdentifier];

        if (Sequence != null)
            identifiers.UnionWith(Sequence.GetRollbackIdentifiers());

        if (ChunkedMessage != null)
            identifiers.UnionWith(ChunkedMessage.BrokerMessageIdentifiers);

        if (GetOpenChunkedMessage() is { } openChunkedMessage)
            identifiers.UnionWith(openChunkedMessage.BrokerMessageIdentifiers);

        foreach (ISequence pendingSequence in SequenceStore.GetPendingSequences().Where(sequence => sequence != Sequence))
            identifiers.UnionWith(pendingSequence.GetRollbackIdentifiers());

        return identifiers;
    }

    /// <summary>
    ///     Replaces the <see cref="IServiceProvider" /> with the one from the specified scope.
    /// </summary>
    /// <param name="newServiceScope">
    ///     The <see cref="IServiceScope" /> to be used.
    /// </param>
    public void ReplaceServiceScope(IServiceScope newServiceScope)
    {
        Check.NotNull(newServiceScope);

        _serviceScope?.Dispose();

        _serviceScope = new SharedServiceScope(newServiceScope);
        ServiceProvider = newServiceScope.ServiceProvider;
        _silverbackContext = null;
    }

    /// <summary>
    ///     Sets the current sequence.
    /// </summary>
    /// <param name="sequence">
    ///     The <see cref="ISequence" /> being processed.
    /// </param>
    /// <param name="isSequenceStart">
    ///     A value indicating whether the current message was recognized as the beginning of a new sequence.
    /// </param>
    public void SetSequence(ISequence sequence, in bool isSequenceStart)
    {
        Sequence = sequence;
        IsSequenceStart = isSequenceStart;
    }

    /// <summary>
    ///     Sets the <see cref="IsSequenceEnd" /> property to <c>true</c>, indicating that the current message was recognized as the end of
    ///     the sequence.
    /// </summary>
    public void SetIsSequenceEnd() => IsSequenceEnd = true;

    /// <summary>
    ///     Clones the current context, optionally replacing the envelope.
    /// </summary>
    /// <remarks>
    ///     The behaviors sorted before the <see cref="RawSequencerConsumerBehavior" /> must not pass a clone to the next behavior, since the
    ///     chunked messages would be lost: replace the <see cref="Envelope" /> of the current context instead.
    /// </remarks>
    /// <param name="newEnvelope">
    ///     The new envelope to be used in the cloned context.
    /// </param>
    /// <returns>
    ///     The cloned context.
    /// </returns>
    public ConsumerPipelineContext Clone(IInboundEnvelope? newEnvelope = null) =>
        new(newEnvelope ?? Envelope, Consumer, SequenceStore, Pipeline, ServiceProvider)
        {
            CurrentStepIndex = CurrentStepIndex,
            StoppingToken = StoppingToken,
            Incarnation = Incarnation,
            DeliveryTransaction = DeliveryTransaction
        };

    /// <inheritdoc cref="IDisposable.Dispose" />
    public void Dispose()
    {
        lock (_disposeLock)
        {
            if (_isDisposed)
                return;

            _isDisposed = true;
        }

        _serviceScope?.Dispose();
        _serviceScope = null;

        if (ProcessingTask is not { IsCompleted: true })
            return;

        ProcessingTask.Dispose();
        ProcessingTask = null;
    }

    /// <summary>
    ///     Gets the <see cref="ISequence" /> that the current message belongs to, when it's known to belong to one (e.g., because it
    ///     started it). The sequence is never reset once set.
    /// </summary>
    /// <returns>
    ///     The <see cref="ISequence" />.
    /// </returns>
    internal ISequence GetRequiredSequence() =>
        Sequence ?? throw new InvalidOperationException("The message doesn't belong to a sequence.");

    /// <summary>
    ///     Lets the transaction of this message decide the outcome of another one as well (see <see cref="DeliveryLedger" />).
    /// </summary>
    /// <param name="brokerMessageIdentifier">
    ///     The identifier of the other message.
    /// </param>
    internal void JoinTransaction(IBrokerMessageIdentifier brokerMessageIdentifier) =>
        Incarnation.Ledger.Join(brokerMessageIdentifier, DeliveryTransaction);

    /// <summary>
    ///     Reports the outcome of the message, or of all the messages of its transaction, to the <see cref="DeliveryLedger" />.
    /// </summary>
    /// <param name="outcome">
    ///     The outcome.
    /// </param>
    internal void ReportOutcome(DeliveryOutcome outcome) =>
        Incarnation.Ledger.Report(DeliveryTransaction, Envelope.BrokerMessageIdentifier, outcome);

    /// <summary>
    ///     Gets the chunked message collected in memory that precedes this message in its source and still waits for its chunks, if the
    ///     commit is cumulative (Kafka): committing this message would commit its chunks as well.
    /// </summary>
    /// <returns>
    ///     The chunked message, or <c>null</c>.
    /// </returns>
    /// <remarks>
    ///     The incomplete messages can be accessed only by the reading loop. The messages that belong to a sequence or to a stream might be
    ///     handled by other threads, but they passed the <see cref="RawSequencerConsumerBehavior" />, which leaves no incomplete message
    ///     before them.
    /// </remarks>
    internal BufferedChunkedMessage? GetOpenChunkedMessage()
    {
        if (Sequence != null || UnboundedSequence != null || Incarnation.ChunkedMessages.IsEmpty ||
            Consumer is not (ICumulativeCommitConsumer and IChunkAssemblingConsumer consumer))
        {
            return null;
        }

        return consumer.GetChunkedMessageKey(Envelope) is { } key ? Incarnation.ChunkedMessages.FindBySource(key.Source) : null;
    }

    /// <summary>
    ///     Keeps the current service scope alive until the returned lease is disposed, even if the context is disposed in the
    ///     meantime. The scope is disposed when both the context and all the leases are disposed.
    /// </summary>
    /// <remarks>
    ///     The unbounded sequence uses it, since its subscribers are resolved from the scope of the message that starts it and
    ///     keep using that scope after the pipeline of that message completes and disposes the context.
    /// </remarks>
    /// <returns>
    ///     The lease to be disposed to release the scope, or <c>null</c> if the context doesn't own a scope.
    /// </returns>
    internal IDisposable? LeaseServiceScope()
    {
        lock (_disposeLock)
        {
            Check.ThrowObjectDisposedIf(_isDisposed, this);

            return _serviceScope?.Lease();
        }
    }

    // The scope owned by the context, disposed when the context and all the leases released it
    private sealed class SharedServiceScope : IDisposable
    {
        private readonly IServiceScope _serviceScope;

        private int _referencesCount = 1;

        public SharedServiceScope(IServiceScope serviceScope)
        {
            _serviceScope = serviceScope;
        }

        public IDisposable Lease()
        {
            Interlocked.Increment(ref _referencesCount);
            return new ServiceScopeLease(this);
        }

        // Releases the reference held by the context
        public void Dispose() => Release();

        private void Release()
        {
            if (Interlocked.Decrement(ref _referencesCount) == 0)
                _serviceScope.Dispose();
        }

        private sealed class ServiceScopeLease : IDisposable
        {
            private SharedServiceScope? _sharedServiceScope;

            public ServiceScopeLease(SharedServiceScope sharedServiceScope)
            {
                _sharedServiceScope = sharedServiceScope;
            }

            public void Dispose() => Interlocked.Exchange(ref _sharedServiceScope, null)?.Release();
        }
    }
}
