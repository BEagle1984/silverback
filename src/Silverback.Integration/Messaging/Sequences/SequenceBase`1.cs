// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Broker.BrokerMessageIdentifiersTracking;
using Silverback.Messaging.Consuming.ErrorHandling;
using Silverback.Messaging.Consuming.Transaction;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Subscribers;
using Silverback.Util;
using ActivitySources = Silverback.Messaging.Diagnostics.ActivitySources;

namespace Silverback.Messaging.Sequences;

/// <inheritdoc cref="ISequence" />
public abstract class SequenceBase<TEnvelope> : ISequenceImplementation
    where TEnvelope : IInboundEnvelope
{
    private const int MaxTimeoutCheckIntervalMilliseconds = 1000;

    private const int DefaultTimeoutMinutes = 30;

    private readonly MessageStreamProvider<TEnvelope> _streamProvider;

    private readonly bool _enforceTimeout;

    private readonly IBrokerMessageIdentifiersTracker? _identifiersTracker;

    private readonly TimeSpan _timeout;

    private readonly TimeProvider _timeProvider;

    private readonly CancellationTokenSource _addCancellationTokenSource = new();

    private readonly ISilverbackLogger<SequenceBase<TEnvelope>> _logger;

    private readonly TaskCompletionSource<bool> _sequencerBehaviorsTaskCompletionSource = new();

    private readonly TaskCompletionSource<bool> _processingCompleteTaskCompletionSource = new();

    private readonly SemaphoreSlim _addSemaphoreSlim = new(1, 1);

    private readonly SemaphoreSlim _completeSemaphoreSlim = new(1, 1);

    private readonly TaskCompletionSource _disposeTaskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // The child sequences (_sequences) are added by the reader, while the identifiers may be read by the rollback of another sequence
    // (see ConsumerPipelineContext.GetRollbackIdentifiers)
    private readonly System.Threading.Lock _sequencesLock = new();

    private readonly List<ISequence> _sequences = [];

    // The state and the completing flag are also read without holding the semaphores (e.g., when the processing completes). They are
    // volatile because the readers rely on the order of the updates: IsCompleting is reset only after the state is switched to complete,
    // while _abortingTaskCompletionSource, the abort reason and the abort exception are set before the state is switched to aborted.
    private volatile CompleteState _completeState = CompleteState.NotComplete;

    private volatile bool _isCompleting;

    private TaskCompletionSource<bool>? _abortingTaskCompletionSource;

    // The envelope being pushed doesn't change until its push completes, since the adds are serialized by the add semaphore
    private TEnvelope? _pushedEnvelope;

    // Set by the subscriber pulling the envelope being pushed, so it only holds the last pulled envelope. The early exit handling reads
    // it only after the subscribers returned, and AddCoreAsync only after the push completed, which orders the read after their pulls:
    // a subscriber pulls the envelope before acknowledging its push (requesting the next message, or returning, see
    // MessageStreamEnumerable.Abandon).
    private TEnvelope? _lastPulledEnvelope;

    private DateTime _timeoutExpiration = DateTime.MaxValue;

    private bool _isTimeoutTimerInitialized;

    // Set by AddCoreAsync when it refuses the message because the timeout elapsed, the sequence was aborted after being found pending or
    // completed while pushing, or no subscriber pulled the message (see IsMessageRefusedByAbortAddedToNextSequence): accessed only holding
    // the add semaphore
    private bool _isAddRefused;

    // Set when the abort starts (holding the complete semaphore) if the sequence is aborted with its parent, sharing its outcome (see
    // AbortWithParentAsync): read by the abort only
    private bool _isAbortedWithParent;

    private bool _isDisposed;

    /// <summary>
    ///     Initializes a new instance of the <see cref="SequenceBase{TEnvelope}" /> class.
    /// </summary>
    /// <param name="sequenceId">
    ///     The identifier that is used to match the consumed messages with their belonging sequence.
    /// </param>
    /// <param name="context">
    ///     The current <see cref="ConsumerPipelineContext" />, assuming that it will be the one from which the
    ///     sequence gets published via the message bus.
    /// </param>
    /// <param name="enforceTimeout">
    ///     Specifies whether the timeout has to be enforced.
    /// </param>
    /// <param name="timeout">
    ///     The timeout after which the incomplete sequence is aborted, measured from its latest message. Must be greater than zero and
    ///     less than or equal to <see cref="int.MaxValue" /> milliseconds. The default is 30 minutes, regardless of the endpoint.
    /// </param>
    /// <param name="streamProvider">
    ///     The <see cref="IMessageStreamProvider" /> to be pushed. A new one will be created if not provided.
    /// </param>
    /// <param name="trackIdentifiers">
    ///     Specifies whether the message identifiers have to be collected to be used for the commit
    ///     later on.
    /// </param>
    protected SequenceBase(
        string sequenceId,
        ConsumerPipelineContext context,
        bool enforceTimeout = true,
        TimeSpan? timeout = null,
        IMessageStreamProvider? streamProvider = null,
        bool trackIdentifiers = true)
    {
        SequenceId = Check.NotNull(sequenceId);
        Context = Check.NotNull(context);

        _streamProvider = streamProvider as MessageStreamProvider<TEnvelope> ??
                          new MessageStreamProvider<TEnvelope>();

        _logger = context.ServiceProvider.GetRequiredService<ISilverbackLogger<SequenceBase<TEnvelope>>>();

        _timeProvider = context.ServiceProvider.GetRequiredService<TimeProvider>();

        _enforceTimeout = enforceTimeout;

        _timeout = timeout ?? TimeSpan.FromMinutes(DefaultTimeoutMinutes);

        _identifiersTracker = trackIdentifiers
            ? context.ServiceProvider.GetRequiredService<IBrokerMessageIdentifiersTrackerFactory>()
                .GetTracker(context.Envelope.Endpoint.Configuration, context.ServiceProvider)
            : null;
    }

    private enum CompleteState
    {
        NotComplete,

        Complete,

        Aborted
    }

    /// <inheritdoc cref="ISequence.SequenceId" />
    public string SequenceId { get; }

    /// <inheritdoc cref="ISequence.IsPending" />
    public bool IsPending => _completeState == CompleteState.NotComplete;

    /// <inheritdoc cref="ISequence.IsAborted" />
    public bool IsAborted => _completeState == CompleteState.Aborted;

    /// <inheritdoc cref="ISequence.IsBeingConsumed" />
    public bool IsBeingConsumed => _streamProvider.StreamsCount > 0;

    /// <inheritdoc cref="ISequence.Sequences" />
    public IReadOnlyCollection<ISequence> Sequences => GetSequencesSnapshot();

    /// <inheritdoc cref="ISequence.Context" />
    public ConsumerPipelineContext Context { get; }

    /// <inheritdoc cref="ISequenceImplementation.SequencerBehaviorsTask" />
    public Task SequencerBehaviorsTask => _sequencerBehaviorsTaskCompletionSource.Task;

    /// <inheritdoc cref="ISequenceImplementation.ProcessingCompletedTask" />
    public Task ProcessingCompletedTask => _processingCompleteTaskCompletionSource.Task;

    /// <inheritdoc cref="ISequence.StreamProvider" />
    public IMessageStreamProvider StreamProvider => _streamProvider;

    /// <inheritdoc cref="ISequence.ParentSequence" />
    public ISequence? ParentSequence { get; private set; }

    /// <inheritdoc cref="ISequence.AbortException" />
    public Exception? AbortException { get; private set; }

    /// <inheritdoc cref="ISequence.Length" />
    public int Length { get; protected set; }

    /// <inheritdoc cref="ISequence.TotalLength" />
    /// <remarks>
    ///     The messages skipped without being delivered (filtered out or ignored because unhandled) don't count toward the
    ///     <see cref="Length" />. When the total length is the fixed number of messages the sequence is made of (e.g. in a custom
    ///     sequence), a skipped message therefore prevents it from being reached and the sequence isn't completed (see
    ///     <see cref="ISequenceReader" />). A sequence whose total length is just a capacity, like a batch, is filled by the next messages.
    /// </remarks>
    public int? TotalLength { get; protected set; }

    /// <inheritdoc cref="ISequence.IsNew" />
    public bool IsNew { get; private set; } = true;

    /// <inheritdoc cref="ISequence.IsCompleting" />
    public bool IsCompleting => _isCompleting;

    /// <inheritdoc cref="ISequence.IsComplete" />
    public bool IsComplete => _completeState == CompleteState.Complete;

    /// <inheritdoc cref="ISequence.AbortReason" />
    public SequenceAbortReason AbortReason { get; private set; }

    /// <summary>
    ///     Gets the completion source of the abort, created when the abort starts, before the sequence is flagged as aborted.
    /// </summary>
    internal TaskCompletionSource<bool> AbortingTaskCompletionSource =>
        _abortingTaskCompletionSource ?? throw new InvalidOperationException("The sequence isn't aborted.");

    /// <summary>
    ///     Gets a value indicating whether the abort caused by an error, by the subscribers stopping the enumeration or by the consumer
    ///     stopping completes the transaction of the <see cref="Context" />, applying the error policies and rolling it back or committing
    ///     it. Otherwise, the caller handles it (e.g., the pipeline of the message being added rethrows the <see cref="AbortException" />,
    ///     commits the message or rolls it back).
    /// </summary>
    private protected virtual bool CompletesTransactionOnAbort => true;

    /// <summary>
    ///     Gets a value indicating whether the abort removes the sequence from the <see cref="ConsumerPipelineContext.SequenceStore" />.
    ///     Otherwise, the sequence has to be removed by the caller.
    /// </summary>
    private protected virtual bool IsRemovedFromStoreOnAbort => true;

    /// <summary>
    ///     Gets a value indicating whether the sequence aborted by an error or because the subscriber stopped enumerating is removed from
    ///     the store only after it was committed or rolled back (by the error policies), instead of before. The next messages wait for
    ///     the sequences in the store before starting a new one (see SequenceReaderBase), so that a sequence started in the meantime
    ///     (e.g. after a batch completed by the timeout, while the reader moved on) can't be committed first, which with Kafka would
    ///     implicitly commit the failed one as well (or let its commit move the committed offset back).
    /// </summary>
    private protected virtual bool IsRemovedFromStoreAfterTransaction => false;

    /// <summary>
    ///     Gets a value indicating whether the message refused because the sequence was aborted after the reader found it pending (e.g.
    ///     because the subscriber stopped enumerating it) is added to the next sequence when the abort commits the sequence, like the
    ///     message refused because of the timeout, instead of being left out (and committed with the next message without being
    ///     processed). Otherwise the abort decides for the refused message as well (e.g. the chunks of an aborted chunk sequence are
    ///     skipped). It also refuses the message that no subscriber pulled, whose push was acknowledged by the completion of the
    ///     streams whose subscriber stopped enumerating (see AddCoreAsync), adding it to the next sequence.
    /// </summary>
    private protected virtual bool IsMessageRefusedByAbortAddedToNextSequence => false;

    /// <summary>
    ///     Gets how the timeout is measured: restarting with each added message (by default) or from the first message.
    /// </summary>
    private protected virtual SequenceTimeoutMode TimeoutMode => SequenceTimeoutMode.Sliding;

    /// <summary>
    ///     Gets a value indicating whether the streams of the sequence were completed or aborted.
    /// </summary>
    private protected bool AreStreamsCompletedOrAborted => _streamProvider.IsCompletedOrAborted;

    // Not when the sequence is new, i.e. started by the refused message itself: it shares the message's context (and transaction), which
    // the message must not reuse for the next sequence, and the message shares its outcome instead (e.g. skipped or ignored with it)
    private bool IsRefusedMessageAddedToNextSequence => IsMessageRefusedByAbortAddedToNextSequence && !IsNew;

    /// <inheritdoc cref="ISequenceImplementation.SetIsNew" />
    void ISequenceImplementation.SetIsNew(bool value) => IsNew = value;

    /// <inheritdoc cref="ISequenceImplementation.SetParentSequence" />
    void ISequenceImplementation.SetParentSequence(ISequence? parentSequence) =>
        ParentSequence = parentSequence;

    /// <inheritdoc cref="ISequenceImplementation.CompleteSequencerBehaviorsTask" />
    void ISequenceImplementation.CompleteSequencerBehaviorsTask() =>
        _sequencerBehaviorsTaskCompletionSource.TrySetResult(true);

    /// <inheritdoc cref="ISequenceImplementation.NotifyProcessingCompleted" />
    void ISequenceImplementation.NotifyProcessingCompleted()
    {
        _processingCompleteTaskCompletionSource.TrySetResult(true);
        GetSequencesSnapshot().OfType<ISequenceImplementation>().ForEach(CompleteLinkedSequence);
    }

    /// <inheritdoc cref="ISequenceImplementation.NotifyProcessingFailed" />
    void ISequenceImplementation.NotifyProcessingFailed(Exception exception)
    {
        _processingCompleteTaskCompletionSource.TrySetException(exception);

        // Don't forward the error, it's enough to handle it once
        GetSequencesSnapshot().OfType<ISequenceImplementation>().ForEach(CompleteLinkedSequence);
        _sequencerBehaviorsTaskCompletionSource.TrySetResult(true);
    }

    /// <inheritdoc cref="ISequenceImplementation.AbortWithParentAsync" />
    Task ISequenceImplementation.AbortWithParentAsync(SequenceAbortReason reason, Exception? exception) =>
        AbortAsync(reason, exception, true);

    /// <inheritdoc cref="ISequenceImplementation.AbortPendingChildSequencesAsync" />
    /// <remarks>
    ///     The message being added to them counts as processed, as when the subscribers stop enumerating a sequence. The abort of this
    ///     sequence aborts them instead, if it's aborted in the meantime, and so does the disposal, if it's disposed in the meantime.
    /// </remarks>
    async Task ISequenceImplementation.AbortPendingChildSequencesAsync()
    {
        // Wait for the message being added to this sequence, like the abort does (see AbortCoreAsync): the add may link the child sequence
        // (e.g., the chunk sequence of a binary message) and then refuse the message, since this sequence is being completed, unlinking it.
        // The refused message is added to the next sequence with its child sequence, which therefore must not be aborted with this one.
        // The next adds are refused before linking (this sequence is complete) or unlink the child sequence before releasing the semaphore.
        if (!await WaitIfNotDisposedAsync(_addSemaphoreSlim).ConfigureAwait(false))
            return;

        try
        {
            if (!IsAborted)
                await AbortPendingChildSequencesAsync(SequenceAbortReason.EnumerationAborted, null).ConfigureAwait(false);
        }
        finally
        {
            _addSemaphoreSlim.Release();
        }
    }

    /// <inheritdoc cref="ISequence.CreateStream{TMessage}" />
    public IMessageStreamEnumerable<TMessage> CreateStream<TMessage>(IReadOnlyCollection<IMessageFilter>? filters = null) =>
        StreamProvider.CreateStream<TMessage>(filters);

    /// <inheritdoc cref="ISequence.AddAsync" />
    public async Task<AddToSequenceResult> AddAsync(IInboundEnvelope envelope, ISequence? sequence, bool throwIfUnhandled)
    {
        Check.NotNull(envelope);

        if (envelope is not TEnvelope typedEnvelope)
            throw new ArgumentException($"Expected an envelope of type {typeof(TEnvelope).Name}.");

        // Disposed only once its abort (if any) completed: the sequence was aborted (or completed) after the reader found it pending
        if (!await WaitIfNotDisposedAsync(_addSemaphoreSlim).ConfigureAwait(false))
            return GetRefusedResult(IsAborted && IsRefusedMessageAddedToNextSequence);

        bool lockReleased = false;

        try
        {
            return await AddCoreAsync(typedEnvelope, sequence, throwIfUnhandled).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            _logger.LogSequenceAddCanceled(this, ex);

            bool isRefused = _isAddRefused;
            _isAddRefused = false;

            _addSemaphoreSlim.Release(); // Release the semaphore to allow the abort to complete and avoid deadlocks
            lockReleased = true;

            await _processingCompleteTaskCompletionSource.Task.ConfigureAwait(false);

            return GetRefusedResult(isRefused);
        }
        catch (Exception ex)
        {
            _logger.LogSequenceAddFailed(this, ex);

            throw;
        }
        finally
        {
            if (!lockReleased)
                _addSemaphoreSlim.Release();
        }
    }

    /// <inheritdoc cref="ISequence.AbortIfIncompleteAsync" />
    public async Task AbortIfIncompleteAsync()
    {
        if (!await WaitIfNotDisposedAsync(_completeSemaphoreSlim).ConfigureAwait(false))
            return;

        bool isAbortStarted;

        try
        {
            if (IsComplete)
                return;

            isAbortStarted = BeginAbortCore(SequenceAbortReason.IncompleteSequence, null);
        }
        finally
        {
            _completeSemaphoreSlim.Release();
        }

        // Wait for an abort already in progress as well, to ensure that the sequence is fully aborted (rolled back and removed from the
        // store) before the next sequence starts
        await (isAbortStarted ? AbortCoreAsync(null) : AbortingTaskCompletionSource.Task).ConfigureAwait(false);
    }

    /// <inheritdoc cref="ISequence.AbortAsync" />
    public Task AbortAsync(SequenceAbortReason reason, Exception? exception = null) => AbortAsync(reason, exception, false);

    /// <inheritdoc cref="ISequence.GetCommitIdentifiers" />
    public IReadOnlyCollection<IBrokerMessageIdentifier> GetCommitIdentifiers()
    {
        // Merge identifiers from the child sequences to ensure that they are all taken into account for the commit
        if (_identifiersTracker != null)
        {
            foreach (IBrokerMessageIdentifier offset in GetSequencesSnapshot().SelectMany(sequence => sequence.GetCommitIdentifiers()))
            {
                _identifiersTracker.TrackIdentifier(offset);
            }
        }

        return _identifiersTracker?.GetCommitIdentifiers() ?? [];
    }

    /// <inheritdoc cref="ISequence.GetRollbackIdentifiers" />
    public IReadOnlyCollection<IBrokerMessageIdentifier> GetRollbackIdentifiers()
    {
        // Merge identifiers from the child sequences to ensure that they are all taken into account for the rollback
        if (_identifiersTracker != null)
        {
            foreach (IBrokerMessageIdentifier offset in GetSequencesSnapshot().SelectMany(sequence => sequence.GetRollbackIdentifiers()))
            {
                _identifiersTracker.TrackIdentifier(offset);
            }
        }

        return _identifiersTracker?.GetRollbackIdentifiers() ?? [];
    }

    /// <inheritdoc cref="IDisposable.Dispose" />
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    ///     Checks whether the specified envelope was the last one pulled by a subscriber, from any stream of the sequence.
    /// </summary>
    /// <remarks>
    ///     The result is reliable once the subscribers returned, for example when the sequence is aborted because they stopped
    ///     enumerating, or once the push of the envelope completed, since a subscriber pulls it before acknowledging the push.
    /// </remarks>
    /// <param name="envelope">
    ///     The envelope that was added to the sequence.
    /// </param>
    /// <returns>
    ///     <c>true</c> if the envelope was the last pulled one, otherwise <c>false</c>.
    /// </returns>
    internal bool IsLastPulled(IInboundEnvelope envelope) => ReferenceEquals(_lastPulledEnvelope, envelope);

    /// <summary>
    ///     Adds the message to the sequence.
    /// </summary>
    /// <param name="envelope">
    ///     The envelope to be added to the sequence.
    /// </param>
    /// <param name="sequence">
    ///     The sequence to be added to the sequence.
    /// </param>
    /// <param name="throwIfUnhandled">
    ///     A boolean value indicating whether an exception must be thrown if no subscriber is handling the
    ///     message.
    /// </param>
    /// <returns>
    ///     A <see cref="Task{TResult}" /> representing the asynchronous operation. The task result contains a flag indicating whether
    ///     the operation was successful and the number of streams that have been actually pushed.
    /// </returns>
    [SuppressMessage("Critical Code Smell", "S3776:Cognitive Complexity of methods should not be too high", Justification = "Adding a message to a sequence is concurrency-sensitive and splitting it would obscure the locking and state transitions.")]
    protected virtual async Task<AddToSequenceResult> AddCoreAsync(TEnvelope envelope, ISequence? sequence, bool throwIfUnhandled)
    {
        if (!IsPending)
        {
            // Aborted after the reader found it pending: the abort commits or rolls back the sequence without the message, which is
            // handled like the message refused because of the timeout (see AddAsync), once the abort completed
            if (IsAborted && IsRefusedMessageAddedToNextSequence)
            {
                _isAddRefused = true;
                throw new OperationCanceledException("The sequence was aborted.");
            }

            return AddToSequenceResult.AbortedOrFailed(IsAborted, _abortingTaskCompletionSource?.Task);
        }

        if (_enforceTimeout)
        {
            // The timer will complete or abort the sequence: refuse the message, which doesn't join the sequence
            if (IsTimeoutElapsed())
            {
                _isAddRefused = true;
                throw new OperationCanceledException("The sequence timed out.");
            }

            ResetTimeoutIfPending();
            InitTimeoutTimer();
        }

        if (sequence != null && sequence != this)
        {
            lock (_sequencesLock)
            {
                _sequences.Add(sequence);
            }

            (sequence as ISequenceImplementation)?.SetParentSequence(this);
        }

        int pushedStreamsCount;
        try
        {
            _addCancellationTokenSource.Token.ThrowIfCancellationRequested();

            // The message rejected by the endpoint filter (see FilterConsumerBehavior) isn't pushed: like a message that no stream
            // accepts (see below), it doesn't count toward the length, doesn't complete the sequence (see the remarks of
            // ConsumerEndpointConfiguration.Filter) and isn't tracked, so it's committed with the next commit (Kafka) or acknowledged by
            // the consumer (MQTT). The untracked message neither advances nor blocks the commit of the sequence, but the sequence linked
            // above (e.g. its chunks) is completed with this one. A batch being completed concurrently (e.g. by its
            // max wait time) may notify its processing completion without the link, which would never complete the linked sequence:
            // refuse the message as when its push fails on the completed streams (see the catch block below), so that it's added to
            // the next batch. Checked after linking, like the push: a completion whose snapshot of the linked sequences misses the link
            // took it (under the same lock) after being marked as completing, so this check sees it.
            if (envelope is InboundEnvelope { IsFiltered: true })
            {
                if (IsMessageRefusedByAbortAddedToNextSequence &&
                    (IsCompleting || !IsPending || _streamProvider.IsCompletedOrAborted))
                {
                    throw new InvalidOperationException("The sequence is being completed or aborted.");
                }

                return AddToSequenceResult.Success(0);
            }

            _pushedEnvelope = envelope;

            pushedStreamsCount = await _streamProvider.PushAsync(
                    envelope,
                    throwIfUnhandled,
                    static sequence => ((SequenceBase<TEnvelope>)sequence!).OnPushedEnvelopePulled(),
                    this,
                    _addCancellationTokenSource.Token)
                .ConfigureAwait(false);

            // If no stream was pushed, the message was ignored (throwIfUnhandled must be false)
            if (pushedStreamsCount == 0)
                return AddToSequenceResult.Success(0);
        }
        catch (OperationCanceledException)
        {
            if (IsAborted && AbortReason == SequenceAbortReason.EnumerationAborted)
            {
                // Consider the message as successfully processed if the enumeration was aborted after a subscriber pulled it and track
                // the related identifier. A batch refuses the message that no subscriber pulled instead (e.g. pushed right after the
                // subscriber stopped enumerating, before the abort started), which is added to the next batch (see AddAsync), like the
                // unbounded sequences do (see PublisherConsumerBehavior).
                if (!IsMessageRefusedByAbortAddedToNextSequence || IsLastPulled(envelope))
                {
                    _identifiersTracker?.TrackIdentifier(envelope.BrokerMessageIdentifier);
                }
                else
                {
                    RemoveChildSequence(sequence);
                    _isAddRefused = true;
                }
            }

            // The streams were completed (e.g. by the max wait time) while pushing: the message is added to the next sequence (see
            // AddAsync), so the added sequence must not stay linked to this one, which would commit or complete it. When the streams are
            // aborted instead (also before the sequence, e.g. by the publisher when one of several subscribers fails), the message and
            // the added sequence share the outcome of the abort.
            // The message is refused, like when the push fails on the completed streams (see below), so that it's added to the next
            // sequence also if the sequence is then skipped (e.g. failing), instead of sharing its outcome.
            if (IsMessageRefusedByAbortAddedToNextSequence && IsBeingCompleted())
            {
                RemoveChildSequence(sequence);
                _isAddRefused = true;
            }
            else if (AbortReason != SequenceAbortReason.EnumerationAborted &&
                     Context.Consumer is ICumulativeCommitConsumer &&
                     IsLastPulled(envelope))
            {
                // The message that a subscriber was processing when it failed shares the outcome of the sequence. With a cumulative
                // commit it's committed only if tracked, when the error policies skip the sequence.
                _identifiersTracker?.TrackIdentifier(envelope.BrokerMessageIdentifier);
            }

            throw;
        }
        catch (InvalidOperationException) when (IsMessageRefusedByAbortAddedToNextSequence &&
                                                 (IsCompleting || !IsPending || _streamProvider.IsCompletedOrAborted))
        {
            // The streams were completed (e.g. by the max wait time) or aborted after the checks above, before the message was pushed: the
            // message didn't join the sequence, which must not commit or complete the added sequence either
            RemoveChildSequence(sequence);

            // The message that started the sequence shares its outcome instead (see IsRefusedMessageAddedToNextSequence)
            if (IsBeingCompleted())
                return IsNew ? AddToSequenceResult.Aborted(null) : AddToSequenceResult.Failed;

            // Aborted, or being aborted (e.g. by the publisher, which aborts the streams before the sequence when one of several
            // subscribers fails): handled like the message refused because the sequence was aborted after being found pending (see above),
            // once the abort completed
            _isAddRefused = true;
            throw new OperationCanceledException("The sequence was aborted.");
        }

        // The completion (e.g. by the max wait time) acknowledges the pending push of the streams whose subscriber stopped enumerating
        // (see MessageStreamEnumerable.Abandon), as if the message had been processed. That holds when the subscriber stopped after
        // pulling it (e.g. with a break), but not when it stopped while waiting for it (e.g. canceling the enumeration with its own
        // token). A batch refuses the message that no subscriber pulled, which is added to the next batch, like when the subscribers
        // stop enumerating before the abort (see above), instead of being committed without being processed.
        if (IsRefusedMessageAddedToNextSequence && !IsLastPulled(envelope))
        {
            RemoveChildSequence(sequence);
            _isAddRefused = true;
            throw new OperationCanceledException("The message was acknowledged without being pulled by any subscriber.");
        }

        Length++; // Increment only after checking that the message was pushed to at least one stream

        // Track identifier only after successfully processing to ensure that no message is lost (committing message that was excluded from the batch)
        _identifiersTracker?.TrackIdentifier(envelope.BrokerMessageIdentifier);

        if (Length == TotalLength || IsLastMessage(envelope))
        {
            TotalLength = Length;

            _logger.LogSequenceCompletingWithTotalLength(this, TotalLength);

            await _completeSemaphoreSlim.WaitAsync().ConfigureAwait(false);

            try
            {
                await CompleteCoreAsync().ConfigureAwait(false);
            }
            finally
            {
                _completeSemaphoreSlim.Release();
            }
        }

        return AddToSequenceResult.Success(pushedStreamsCount);
    }

    /// <summary>
    ///     Implements the logic to recognize the last message in the sequence without relying on the TotalCount
    ///     property.
    /// </summary>
    /// <remarks>
    ///     It isn't invoked for the messages skipped without being delivered (filtered out or ignored because unhandled), so a sequence
    ///     whose last message is skipped isn't completed (see <see cref="ISequenceReader" />).
    /// </remarks>
    /// <param name="envelope">
    ///     The envelope to be added to the sequence.
    /// </param>
    /// <returns>
    ///     <c>true</c> if it is the last message, otherwise <c>false</c>.
    /// </returns>
    protected virtual bool IsLastMessage(TEnvelope envelope) => false;

    /// <summary>
    ///     Marks the sequence as complete, meaning no more messages will be pushed.
    /// </summary>
    /// <param name="cancellationToken">
    ///     A <see cref="CancellationToken" /> used to cancel the operation.
    /// </param>
    /// <returns>
    ///     A <see cref="Task" /> representing the asynchronous operation.
    /// </returns>
    protected virtual async Task CompleteAsync(CancellationToken cancellationToken = default)
    {
        if (!await WaitIfNotDisposedAsync(_completeSemaphoreSlim).ConfigureAwait(false))
            return;

        bool isAbortStarted = false;

        try
        {
            if (!IsPending)
                return;

            // Abort instead of completing if the subscriber already stopped enumerating (e.g., when the timeout elapses at the same
            // time), as the early exit handling would do: completing the streams would wait forever for the pending push. This doesn't
            // apply when the last message is added (AddCoreAsync), since its push just completed, nor to the child sequences, which the
            // early exit handling doesn't abort.
            // IsCompleting is set (with a full fence) before checking the processing task, so that the early exit handling either
            // sees the sequence completing or aborted (and leaves it to this method) or completes the processing before this check.
            _isCompleting = true;
            Interlocked.MemoryBarrier();

            if (ParentSequence == null && Context.ProcessingTask is { IsCompleted: true })
            {
                try
                {
                    isAbortStarted = BeginAbortCore(SequenceAbortReason.EnumerationAborted, null);
                }
                finally
                {
                    _isCompleting = false;
                }
            }
            else
            {
                await CompleteCoreAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _completeSemaphoreSlim.Release();
        }

        if (isAbortStarted)
            await AbortCoreAsync(null).ConfigureAwait(false);
    }

    /// <summary>
    ///     Performs application-defined tasks associated with freeing, releasing, or resetting unmanaged  resources.
    /// </summary>
    /// <param name="disposing">
    ///     A value indicating whether the method has been called by the <c>Dispose</c> method and not from the finalizer.
    /// </param>
    protected virtual void Dispose(bool disposing)
    {
        if (_isDisposed)
            return;

        if (!disposing)
            return;

        _isDisposed = true;

        _logger.LogSequenceDisposing(this);

        _abortingTaskCompletionSource?.Task.SafeWait();

        _addCancellationTokenSource.Cancel();

        WaitAddAndCompleteSemaphores();

        // An abort that was already waiting for the complete semaphore might have started in the meantime: release the semaphores to
        // let it complete (it needs the add semaphore) and acquire them again
        if (_abortingTaskCompletionSource != null && !_abortingTaskCompletionSource.Task.IsCompleted)
        {
            _completeSemaphoreSlim.Release();
            _addSemaphoreSlim.Release();

            _logger.LogSequenceDisposeAwaitingAbort(this);
            _abortingTaskCompletionSource.Task.SafeWait();

            WaitAddAndCompleteSemaphores();
        }

        // Holding the semaphores, so that the message being added (if any) was either added or refused, unlinking its child sequence (see
        // AbortPendingChildSequencesAsync), and before disposing the child sequences (and the context they may share with this sequence)
        AbortPendingChildSequencesBeforeDispose();

        // Stop the callers still waiting for the semaphores, since disposing them doesn't complete the pending waits. Do it only after
        // acquiring the semaphores for the last time, since the abandoned waits must never be granted.
        _disposeTaskCompletionSource.TrySetResult();

        _streamProvider.Dispose();
        GetSequencesSnapshot().ForEach(sequence => sequence.Dispose());
        _addSemaphoreSlim.Dispose();
        _addCancellationTokenSource.Dispose();
        _completeSemaphoreSlim.Dispose();

        // If necessary, cancel the SequencerBehaviorsTask (if an error occurs between the two behaviors)
        if (!SequencerBehaviorsTask.IsCompleted)
            _sequencerBehaviorsTaskCompletionSource.TrySetCanceled();

        _logger.LogSequenceDisposed(this);

        DisposeContext();
    }

    /// <summary>
    ///     Called when the timout is elapsed. If not overridden in a derived class, the default implementation
    ///     aborts the sequence.
    /// </summary>
    /// <returns>
    ///     A <see cref="Task" /> representing the asynchronous operation.
    /// </returns>
    protected virtual Task OnTimeoutElapsedAsync() => AbortAsync(SequenceAbortReason.IncompleteSequence);

    /// <summary>
    ///     Disposes the <see cref="Context" />, which the sequence owns.
    /// </summary>
    private protected virtual void DisposeContext() => Context.Dispose();

    // Rounded up to the millisecond resolution of the timers, not to wake up before the timeout elapsed
    private TimeSpan GetTimeoutCheckInterval()
    {
        TimeSpan remaining = _timeoutExpiration - _timeProvider.GetUtcNow().UtcDateTime;
        double milliseconds = Math.Ceiling((remaining > TimeSpan.Zero ? remaining : _timeout).TotalMilliseconds);

        return TimeSpan.FromMilliseconds(Math.Clamp(milliseconds, 1, MaxTimeoutCheckIntervalMilliseconds));
    }

    // Invoked by each stream pulling the envelope being pushed
    private void OnPushedEnvelopePulled()
    {
        _lastPulledEnvelope = _pushedEnvelope;
        ActivitySources.UpdateConsumeActivity(_pushedEnvelope!);
    }

    private void CompleteLinkedSequence(ISequenceImplementation sequence)
    {
        sequence.NotifyProcessingCompleted();

        if (_identifiersTracker == null)
        {
            lock (_sequencesLock)
            {
                _sequences.Remove(sequence);
            }

            sequence.Dispose();
        }
    }

    private ISequence[] GetSequencesSnapshot()
    {
        lock (_sequencesLock)
        {
            return [.. _sequences];
        }
    }

    private void WaitAddAndCompleteSemaphores()
    {
        _logger.LogSequenceDisposeAwaitingAddSemaphore(this);
        _addSemaphoreSlim.Wait();
        _logger.LogSequenceDisposeAwaitingCompleteSemaphore(this);
        _completeSemaphoreSlim.Wait();
    }

    private bool IsTimeoutElapsed() => _timeProvider.GetUtcNow().UtcDateTime >= _timeoutExpiration;

    // The sequence aborted by the error policies (e.g. skipped) or because the subscriber stopped enumerating is committed, unless its
    // transaction was rolled back (e.g. to be retried). The other aborts (e.g. the incomplete sequences or the consumer stop) aren't
    // affected by the messages they refused.
    private void RemoveChildSequence(ISequence? sequence)
    {
        if (sequence == null || sequence == this)
            return;

        lock (_sequencesLock)
        {
            _sequences.Remove(sequence);
        }

        (sequence as ISequenceImplementation)?.SetParentSequence(null);
    }

    // IsAborted is read first, since the completion source, the abort reason and the abort exception are set before the state is switched
    // to aborted
    private bool IsCommittedOnAbort() =>
        IsAborted &&
        AbortReason is SequenceAbortReason.Error or SequenceAbortReason.EnumerationAborted &&
        Context.TransactionManager is not ConsumerTransactionManager { IsConsumerRolledBack: true };

    // The refused message isn't committed with the sequence: fail without aborting, so that the message is added to a new sequence
    // instead of being lost, unless the sequence was rolled back (consuming the message again). The abort task tells the sequencer that
    // the sequence was aborted anyway (see SequencerConsumerBehaviorBase). Must be called once the abort completed.
    // The message that started the new sequence shares its outcome instead, also when the sequence was completed in the meantime (see
    // IsRefusedMessageAddedToNextSequence), since it must never be retried on its context.
    private AddToSequenceResult GetRefusedResult(bool isAddedToNextSequenceIfCommitted)
    {
        if (IsNew && IsMessageRefusedByAbortAddedToNextSequence)
            return AddToSequenceResult.Aborted(_abortingTaskCompletionSource?.Task);

        return isAddedToNextSequenceIfCommitted && IsCommittedOnAbort()
            ? new AddToSequenceResult(false, AbortTask: AbortingTaskCompletionSource.Task)
            : AddToSequenceResult.AbortedOrFailed(IsAborted, _abortingTaskCompletionSource?.Task);
    }

    // Completed, or being completed (e.g. by the max wait time), as opposed to aborted
    private bool IsBeingCompleted() => !IsAborted && (IsCompleting || IsComplete);

    // Checks the timeout again, since a message added concurrently might have extended the sliding timeout since the timer loop checked it
    [ExcludeFromCodeCoverage(Justification = "The timeout is no longer elapsed when checked again only when a message added concurrently extends it in between, which the tests can't interleave deterministically")]
    private ValueTask EnforceTimeoutIfStillElapsedAsync() => IsTimeoutElapsed() ? EnforceTimeoutAsync() : ValueTask.CompletedTask;

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Exception logged")]
    private async ValueTask EnforceTimeoutAsync()
    {
        try
        {
            _logger.LogSequenceTimeoutElapsed(this);
            await OnTimeoutElapsedAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogSequenceTimeoutError(this, ex);
        }
    }

    private async ValueTask CompleteCoreAsync(CancellationToken cancellationToken = default)
    {
        if (!IsPending)
            return;

        _logger.LogSequenceCompleting(this, Length);

        _isCompleting = true;

        try
        {
            await _streamProvider.CompleteAsync(cancellationToken).ConfigureAwait(false);
            await _addCancellationTokenSource.CancelAsync().ConfigureAwait(false);
            _completeState = CompleteState.Complete;
        }
        finally
        {
            _isCompleting = false;
        }
    }

    // Doesn't extend the timeout of the sequence aborted concurrently, since the message was checked for being pending
    [ExcludeFromCodeCoverage(Justification = "The sequence is no longer pending here only when it's aborted or completed concurrently after the check at the beginning of the add, which the tests can't interleave deterministically")]
    private void ResetTimeoutIfPending()
    {
        if (IsPending)
            ResetTimeout();
    }

    // Called only when the timeout is enforced
    private void ResetTimeout()
    {
        if (TimeoutMode == SequenceTimeoutMode.Absolute && _timeoutExpiration != DateTime.MaxValue)
            return;

        _timeoutExpiration = _timeProvider.GetUtcNow().UtcDateTime.Add(_timeout);
    }

    private void InitTimeoutTimer()
    {
        if (_isTimeoutTimerInitialized)
            return;

        _isTimeoutTimerInitialized = true;

        // Canceled only once the sequence is being completed or was aborted or disposed
        CancellationToken cancellationToken = _addCancellationTokenSource.Token;

        Context.Incarnation.RunAsync(() => RunTimeoutLoopAsync(cancellationToken)).FireAndForget();
    }

    private async Task RunTimeoutLoopAsync(CancellationToken cancellationToken)
    {
        // The token also covers the child sequence disposed by its parent while still pending
        while (IsPending && !cancellationToken.IsCancellationRequested)
        {
            DateTime expiration = _timeoutExpiration;
            bool isElapsed = IsTimeoutElapsed();

            if (isElapsed && !IsCompleting)
            {
                await EnforceTimeoutIfStillElapsedAsync().ConfigureAwait(false);

                if (!IsPending)
                    return;
            }

            // Wake up when the timeout elapses, re-reading the expiration that each message may have moved forward, but at least every
            // second: once elapsed, the timeout is enforced again at that interval, if the sequence is still pending (e.g. waiting for
            // its other subscribers after a failure)
            TimeSpan interval = GetTimeoutCheckInterval();
            Task wakeUpTask = _timeProvider.DelayAsync(interval, cancellationToken);

            // If the clock advanced before the delay started, the delay elapses after the expiration, or never when the clock of an
            // injected TimeProvider is frozen again: start over
            if (_timeoutExpiration != expiration || !isElapsed && (GetTimeoutCheckInterval() < interval || IsTimeoutElapsed()))
                continue;

            await wakeUpTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private async Task AbortAsync(SequenceAbortReason reason, Exception? exception, bool isAbortedWithParent)
    {
        if (reason == SequenceAbortReason.None)
            throw new ArgumentOutOfRangeException(nameof(reason), reason, "Reason not specified.");

        if (reason == SequenceAbortReason.Error && exception == null)
            throw new ArgumentNullException(nameof(exception), "The exception must be specified if the reason is Error.");

        if (!await WaitIfNotDisposedAsync(_completeSemaphoreSlim).ConfigureAwait(false))
            return;

        bool isAbortStarted;

        try
        {
            // The child sequence completed in the meantime (e.g., its last message was read just before the parent was completed): it's
            // complete and committed with the parent, which doesn't decide its outcome anymore
            if (isAbortedWithParent && IsComplete)
                return;

            isAbortStarted = BeginAbortCore(reason, exception, isAbortedWithParent);
        }
        finally
        {
            _completeSemaphoreSlim.Release();
        }

        // Multiple calls to AbortAsync should wait until the sequence is aborted for real; otherwise the TransactionHandlerConsumerBehavior
        // could continue before the abort is done, preventing the error policies to be correctly and successfully applied.
        await (isAbortStarted ? AbortCoreAsync(exception) : AbortingTaskCompletionSource.Task).ConfigureAwait(false);
    }

    // Must be called holding the complete semaphore. Returns false if the sequence was already aborted, otherwise the caller has to
    // complete the abort calling AbortCoreAsync after releasing the complete semaphore.
    private bool BeginAbortCore(SequenceAbortReason reason, Exception? exception, bool isAbortedWithParent = false)
    {
        if (IsAborted)
            return false;

        _isAbortedWithParent = isAbortedWithParent;

        // The subscribers may have returned without processing the messages, because their token was canceled or because the consumer is
        // being stopped or reconnected (e.g. by the subscribers themselves), which cancels their token only later. The sequence is then
        // rolled back, as when they throw the cancellation, instead of being committed. The unbounded sequence leaves it to the message
        // being added.
        if (reason == SequenceAbortReason.EnumerationAborted &&
            CompletesTransactionOnAbort &&
            (Context.StoppingToken.IsCancellationRequested || Context.Incarnation.IsStopRequested))
        {
            reason = SequenceAbortReason.ConsumerAborted;
        }

        // Set the completion source, the reason and the exception before switching the state, for the readers checking IsAborted
        // without the complete semaphore
        _abortingTaskCompletionSource = new TaskCompletionSource<bool>();
        AbortReason = reason;
        AbortException = exception;
        _completeState = CompleteState.Aborted;

        _logger.LogSequenceAborting(this, AbortReason, AbortException);

        // Abort pending processing (if still pending), to let AddAsync gracefully complete
        _streamProvider.AbortIfPending();

        return true;
    }

    // Must be called after releasing the complete semaphore, since AddAsync and Dispose acquire the add semaphore first
    private async Task AbortCoreAsync(Exception? exception)
    {
        // Wait for AddAsync to gracefully complete, ensuring that the identifiers are properly tracked in all cases (enumeration
        // aborted included). Unlike WaitIfNotDisposedAsync, don't stop when disposing: Dispose waits for the started abort (releasing
        // the semaphores if needed) before disposing the semaphores.
        _logger.LogSequenceAbortAwaitingAddSemaphore(this);

        try
        {
            await _addSemaphoreSlim.WaitAsync().ConfigureAwait(false);

            try
            {
                bool isRemovedAfterTransaction =
                    IsRemovedFromStoreOnAbort && IsRemovedFromStoreAfterTransaction &&
                    AbortReason is SequenceAbortReason.Error or SequenceAbortReason.EnumerationAborted;

                if (IsRemovedFromStoreOnAbort && !isRemovedAfterTransaction)
                    await Context.SequenceStore.RemoveAsync(SequenceId).ConfigureAwait(false);

                if (await RollbackTransactionAndNotifyProcessingCompletedAsync(exception).ConfigureAwait(false))
                    LogAbort();

                // Removed before completing the abort, which the next messages wait for before starting a new sequence
                if (isRemovedAfterTransaction)
                    await Context.SequenceStore.RemoveAsync(SequenceId).ConfigureAwait(false);
            }
            finally
            {
                _addSemaphoreSlim.Release();
            }

            await _addCancellationTokenSource.CancelAsync().ConfigureAwait(false);

            await AbortPendingChildSequencesAsync(AbortReason, AbortException).ConfigureAwait(false);
        }
        finally
        {
            // Complete the abort even if it failed, not to block forever the callers waiting for it (e.g. Dispose)
            AbortingTaskCompletionSource.TrySetResult(true);
        }
    }

    // A child sequence can still be pending when the parent is aborted or disposed (e.g., the chunk sequence of a binary message, which is
    // added to the batch with its first chunk and isn't complete if the subscriber didn't read the whole message). It shares the outcome of
    // the parent, whose abort or completion committed or rolled back its messages as well: abort it before it's disposed with this
    // sequence, so that the message being added to it is handled as aborted, instead of being added to a new sequence created on the
    // context that the dispose releases while its pipeline still runs, or its push waiting forever for a reader. Its next messages (e.g.,
    // the remaining chunks, when the parent was skipped or committed) are then skipped as incomplete.
    // The snapshot is taken once the message being added to this sequence (if any) was added or refused, since the add links the child
    // sequence before pushing the message and unlinks it if the message is refused (e.g., when this sequence is being completed): the
    // callers acquire the add semaphore first (the abort, the disposal and the completed sequence whose subscribers returned). It is never
    // held by the push of the next message to the child sequence, which only holds the add semaphore of the child sequence.
    // Its processing is notified as completed first, as the parent notifies its linked sequences when its own processing completes (see
    // CompleteLinkedSequence), so that the pipeline of the message being added to it doesn't resume synchronously within its abort.
    // A child sequence being completed (e.g., its last message was read to the end, completing its streams and therefore possibly letting
    // the subscribers of this sequence return) isn't aborted: it completes on its own, and is committed with this sequence. IsCompleting is
    // checked first, since it's reset only after the state is switched to complete. The abort is skipped as well if it starts completing
    // after this check (see AbortAsync).
    private async Task AbortPendingChildSequencesAsync(SequenceAbortReason reason, Exception? exception)
    {
        foreach (ISequenceImplementation sequence in GetSequencesSnapshot().OfType<ISequenceImplementation>())
        {
            if (sequence.IsCompleting || !sequence.IsPending)
                continue;

            sequence.NotifyProcessingCompleted();
            await sequence.AbortWithParentAsync(reason, exception).ConfigureAwait(false);
        }
    }

    // The child sequences still pending when this sequence is disposed weren't aborted with it, because it completed (e.g., a batch whose
    // subscriber returned without reading the whole binary message added to it) or was disposed while pending: nothing will read them
    // anymore. They share the outcome of this sequence: committed with it if complete (as when the subscriber stops enumerating, the
    // message being added to them counts as processed), otherwise rolled back with it.
    private void AbortPendingChildSequencesBeforeDispose()
    {
        if (IsAborted)
            AbortPendingChildSequencesAsync(AbortReason, AbortException).SafeWait();
        else if (IsComplete)
            AbortPendingChildSequencesAsync(SequenceAbortReason.EnumerationAborted, null).SafeWait();
        else
            AbortPendingChildSequencesAsync(SequenceAbortReason.Disposing, null).SafeWait();
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Exception notified")]
    private async Task<bool> RollbackTransactionAndNotifyProcessingCompletedAsync(Exception? exception)
    {
        bool done = true;

        try
        {
            // The abort of the parent sequence completed the transaction, which covers the messages of this sequence as well. The child
            // sequence aborted on its own as incomplete (e.g., the chunk sequence of a binary message that the batch subscriber skipped,
            // timing out while the batch is pending) shares the outcome of the parent as well, whose commit or rollback covers its
            // messages: committing it here would commit the parent (the sequence of the shared context) before it's processed.
            if (_isAbortedWithParent || AbortReason == SequenceAbortReason.IncompleteSequence && ParentSequence != null)
            {
                ((ISequenceImplementation)this).NotifyProcessingCompleted();
                return true;
            }

            switch (AbortReason)
            {
                case SequenceAbortReason.Error:
                    if (!CompletesTransactionOnAbort)
                        break;

                    // The commit of the completed sequence might have failed after the consumer was committed (e.g., a Committed handler
                    // threw): the error policies aren't applied then and the consumer is just stopped, as for a single message
                    if (!await ErrorPoliciesHelper.ApplyErrorPoliciesAsync(Context, exception!, isStopIfRollbackPrevented: true)
                            .ConfigureAwait(false))
                    {
                        await ErrorPoliciesHelper.RollbackOrStopConsumerAsync(Context, exception!).ConfigureAwait(false);

                        ((ISequenceImplementation)this).NotifyProcessingFailed(exception!);
                        return true;
                    }

                    break;
                case SequenceAbortReason.EnumerationAborted:
                    if (CompletesTransactionOnAbort && await TryCommitAsync().ConfigureAwait(false) is { } commitException)
                        return await HandleCommitFailureAsync(commitException).ConfigureAwait(false);

                    done = false;
                    break;
                case SequenceAbortReason.IncompleteSequence:
                    await Context.TransactionManager.RollbackAsync(exception, true).ConfigureAwait(false);
                    break;
                case SequenceAbortReason.ConsumerAborted:
                case SequenceAbortReason.Disposing:
                    if (!CompletesTransactionOnAbort)
                        break;

                    done = await Context.TransactionManager.RollbackAsync(
                            exception,
                            throwIfAlreadyCommitted: false,
                            stopConsuming: false)
                        .ConfigureAwait(false);
                    break;
                default:
                    await Context.TransactionManager.RollbackAsync(exception).ConfigureAwait(false);
                    break;
            }

            ((ISequenceImplementation)this).NotifyProcessingCompleted();
        }
        catch (Exception newException)
        {
            ((ISequenceImplementation)this).NotifyProcessingFailed(newException);
        }

        return done;
    }

    // The subscribers stopped enumerating the sequence: commit it, returning the exception if the commit fails
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Handled by the caller")]
    private async Task<Exception?> TryCommitAsync()
    {
        try
        {
            await Context.TransactionManager.CommitAsync().ConfigureAwait(false);
            return null;
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

    // The commit of the sequence whose subscribers stopped enumerating it failed (e.g., a Committing handler threw): handle it like the
    // failed commit of a completed sequence, which aborts it because of the error (see TransactionHandlerConsumerBehavior), switching the
    // abort reason to Error, applying the error policies (e.g., retrying it) and logging the error (see LogAbort). The reason is switched
    // holding the add semaphore, before the processing is notified, so that the message being added sees it once the abort completed.
    // If the error policies don't handle the error, the transaction is rolled back without committing the consumer and the consumer is
    // stopped, like when the error handling fails (see ErrorPoliciesHelper), since the transaction may have been committed to the consumer
    // already (e.g., a Committed handler threw): the error policies aren't applied and the consumer is just stopped then, as for a single
    // message (see TransactionHandlerConsumerBehavior). The commit exception is notified, and therefore rethrown to the reader awaiting the
    // sequence (if any).
    // The cancellation requested by the consumer stop or by the end of the incarnation (see StopCancellationHelper) isn't a failure, as for
    // the completed sequence, which is then aborted as ConsumerAborted (see StopCancellationHelper.GetSequenceAbortReason): the sequence is
    // rolled back as when the consumer aborts it, without applying the error policies, logging the error or stopping the consumer. Like
    // that abort, it returns false if the transaction was already committed to the consumer.
    private async Task<bool> HandleCommitFailureAsync(Exception exception)
    {
        if (Context.TransactionManager is ConsumerTransactionManager stoppingTransactionManager &&
            stoppingTransactionManager.IsStopCancellation(exception))
        {
            AbortReason = SequenceAbortReason.ConsumerAborted;
            AbortException = exception;

            bool isRolledBack = await stoppingTransactionManager.RollbackAsync(
                    exception,
                    throwIfAlreadyCommitted: false,
                    stopConsuming: false)
                .ConfigureAwait(false);

            ((ISequenceImplementation)this).NotifyProcessingCompleted();
            return isRolledBack;
        }

        AbortReason = SequenceAbortReason.Error;
        AbortException = exception;

        if (await ErrorPoliciesHelper.ApplyErrorPoliciesAsync(Context, exception, isStopIfRollbackPrevented: true).ConfigureAwait(false))
        {
            ((ISequenceImplementation)this).NotifyProcessingCompleted();
            return true;
        }

        if (Context.TransactionManager is ConsumerTransactionManager transactionManager)
            await transactionManager.RollbackAndStopConsumerAfterFailureAsync(exception).ConfigureAwait(false);
        else
            await Context.TransactionManager.RollbackAsync(exception).ConfigureAwait(false);

        ((ISequenceImplementation)this).NotifyProcessingFailed(exception);
        return true;
    }

    private void LogAbort()
    {
        // The error or the incomplete sequence was logged by the parent sequence
        if (_isAbortedWithParent)
        {
            _logger.LogSequenceAborted(this, AbortReason);
            return;
        }

        switch (AbortReason)
        {
            case SequenceAbortReason.Error:
                _logger.LogSequenceProcessingError(this, AbortException!);
                break;
            case SequenceAbortReason.IncompleteSequence:
                _logger.LogIncompleteSequenceAborted(this);
                break;
            default:
                _logger.LogSequenceAborted(this, AbortReason);
                break;
        }
    }

    private async Task<bool> WaitIfNotDisposedAsync(SemaphoreSlim semaphore)
    {
        if (_isDisposed)
        {
            _logger.LogSemaphoreWaitSkippedSequenceDisposed();
            return false;
        }

        try
        {
            _logger.LogSemaphoreWaiting();

            Task waitTask = semaphore.WaitAsync(CancellationToken.None);

            // Stop waiting when the sequence is disposed, abandoning the wait instead of canceling it: a canceled waiter might not be
            // removed if the semaphore is disposed in the meantime and would then never complete
            if (!waitTask.IsCompleted &&
                await Task.WhenAny(waitTask, _disposeTaskCompletionSource.Task).ConfigureAwait(false) != waitTask)
            {
                _logger.LogSemaphoreWaitInterruptedSequenceDisposed();
                return false;
            }

            _logger.LogSemaphoreAcquired();
            return true;
        }
        catch (ObjectDisposedException)
        {
            _logger.LogSemaphoreObjectDisposed();
            return false;
        }
    }
}
