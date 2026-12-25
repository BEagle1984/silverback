// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Silverback.Messaging.Sequences.Chunking;
using Silverback.Util;

namespace Silverback.Messaging.Broker;

/// <summary>
///     One life of a channel, from the start of its reading until all its processing has completed, which can be after the reading is
///     stopped. It holds the processing token of the consumer, to recognize the outdated requests, and tracks the background tasks started
///     by the processing. It also marks the code that these tasks execute (see <see cref="Current" />), for the lifecycle calls of the
///     consumer and its client not to make the processing wait for itself.
/// </summary>
[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "The token source has no timer and its wait handle isn't used: there's nothing to release")]
internal sealed class ChannelIncarnation
{
    private static readonly AsyncLocal<ChannelIncarnation?> CurrentIncarnation = new();

    private readonly IConsumer _consumer;

    private readonly IConsumerRequestHandler? _requestHandler;

    private readonly CancellationToken _processingToken;

    private readonly System.Threading.Lock _tasksLock = new();

    private readonly HashSet<Task> _pendingTasks = [];

    private readonly TaskCompletionSource _deadTaskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);

    [SuppressMessage("Blocker Bug", "S2930:\"IDisposables\" should be disposed", Justification = "Can be canceled after the processing completed and holds no resources")]
    private readonly CancellationTokenSource _delaysCancellationTokenSource = new();

    public ChannelIncarnation(IConsumer consumer)
        : this(consumer, (consumer as IConsumerRequestHandler)?.ProcessingToken ?? CancellationToken.None)
    {
    }

    public ChannelIncarnation(IConsumer consumer, CancellationToken processingToken)
    {
        _consumer = Check.NotNull(consumer);
        _requestHandler = consumer as IConsumerRequestHandler;
        _processingToken = processingToken;
    }

    /// <summary>
    ///     Gets the incarnation that the calling code belongs to: the one whose task (see <see cref="RunAsync" />) executes it or started
    ///     it, or <c>null</c>. The code can outlive the incarnation (see <see cref="HasPendingTasks" />).
    /// </summary>
    public static ChannelIncarnation? Current => CurrentIncarnation.Value;

    /// <summary>
    ///     Gets a value indicating whether any of the tracked tasks, including the reading, isn't completed yet.
    /// </summary>
    public bool HasPendingTasks
    {
        get
        {
            lock (_tasksLock)
            {
                return _pendingTasks.Count > 0;
            }
        }
    }

    /// <summary>
    ///     Gets a <see cref="Task" /> that completes when the last tracked task is completed. The reading is the first task to be tracked
    ///     and only the tracked tasks start other ones: no task can follow.
    /// </summary>
    public Task Dead => _deadTaskCompletionSource.Task;

    /// <summary>
    ///     Gets a value indicating whether the consumer was requested to stop or reconnect, or stopped for any other reason. After a
    ///     request, the reading and the subscribers are canceled later: no further message must be processed, nor committed with the failed
    ///     one, in the meantime.
    /// </summary>
    public bool IsStopRequested => _processingToken.IsCancellationRequested;

    /// <summary>
    ///     Gets a value indicating whether the reading was stopped (e.g. by a stop, a rollback or a revocation) or exited on its own. The
    ///     messages that aren't processed yet are consumed again by the next incarnation. Unlike <see cref="IsStopRequested" />, it isn't
    ///     set by a request alone and it doesn't imply that the consumer is stopping.
    /// </summary>
    /// <remarks>
    ///     It's the same signal that stops the reader, so that it never processes another message after a cancellation was attributed to
    ///     the ending and the canceled message rolled back.
    /// </remarks>
    public bool IsEnding => ReadCancellationToken.IsCancellationRequested || IsReadingStopped;

    /// <summary>
    ///     Gets or sets the <see cref="CancellationToken" /> that stops the reader of the channel. Set before the reader is started.
    /// </summary>
    public CancellationToken ReadCancellationToken { get; set; }

    /// <summary>
    ///     Gets the <see cref="CancellationToken" /> that is canceled when the processing must not wait for a delay to elapse anymore (see
    ///     <see cref="CancelDelays" />).
    /// </summary>
    public CancellationToken DelaysCancellationToken => _delaysCancellationTokenSource.Token;

    /// <summary>
    ///     Gets a value indicating whether the processing disconnected or reconnected the client. The state that it uses must then be left
    ///     untouched until all the tracked tasks are completed, since it didn't wait for the disconnection.
    /// </summary>
    public bool IsDisconnectRequested { get; private set; } // Set before the disconnection begins: read later by its handlers

    /// <summary>
    ///     Gets the chunked messages that are being collected in memory. Used only by the reading loop.
    /// </summary>
    public BufferedChunkedMessages ChunkedMessages { get; } = new();

    private bool IsReadingStopped { get; set; }

    /// <summary>
    ///     Gets the incarnation that the calling code belongs to (see <see cref="Current" />), if it's one of the consumer that uses the
    ///     specified client and it isn't dead yet (see <see cref="HasPendingTasks" />). The stop and the disconnection of the client wait
    ///     for the processing of this incarnation, which therefore must not wait for its lifecycle calls.
    /// </summary>
    /// <param name="client">
    ///     The client.
    /// </param>
    /// <returns>
    ///     The incarnation, or <c>null</c>.
    /// </returns>
    public static ChannelIncarnation? GetCallingProcessing(IBrokerClient client) =>
        Current is { HasPendingTasks: true } incarnation && incarnation._consumer.Client == client ? incarnation : null;

    /// <summary>
    ///     Carries out a lifecycle call of a consumer or client, without the current incarnation, which must not reach the code of the call
    ///     (e.g. the client event handlers). If made by the processing (see <see cref="GetCallingProcessing" />), the call is started on
    ///     the calling thread but not awaited.
    /// </summary>
    /// <param name="callingProcessing">
    ///     The incarnation whose processing makes the call, or <c>null</c>.
    /// </param>
    /// <param name="call">
    ///     The function carrying out the call.
    /// </param>
    /// <returns>
    ///     A <see cref="ValueTask" /> representing the asynchronous operation.
    /// </returns>
    public static async ValueTask CarryOutCallAsync(ChannelIncarnation? callingProcessing, Func<Task> call)
    {
        // The processing can't wait for its own call, which waits for the processing
        if (callingProcessing != null)
        {
            ExecuteAsync(null, call).FireAndForget();
            return;
        }

        // Restored for the caller when this method returns
        CurrentIncarnation.Value = null;

        await call.Invoke().ConfigureAwait(false);
    }

    /// <summary>
    ///     Gets the background tasks that aren't completed yet.
    /// </summary>
    /// <returns>
    ///     A copy of the pending tasks.
    /// </returns>
    public IReadOnlyCollection<Task> GetPendingTasks()
    {
        lock (_tasksLock)
        {
            return [.. _pendingTasks];
        }
    }

    /// <summary>
    ///     Tracks a background task and starts it on another thread, as part of this incarnation (see <see cref="Current" />).
    /// </summary>
    /// <param name="function">
    ///     The function to be executed.
    /// </param>
    /// <returns>
    ///     The started <see cref="Task" />.
    /// </returns>
    public Task RunAsync(Func<Task> function)
    {
        // Not Task.Run, which could execute the function before the task is tracked
        Task<Task> functionTask = new(() => ExecuteAsync(this, function), CancellationToken.None, TaskCreationOptions.DenyChildAttach);
        Task task = functionTask.Unwrap();
        Track(task);
        functionTask.Start(TaskScheduler.Default);

        return task;
    }

    /// <summary>
    ///     Marks the incarnation as ending (see <see cref="IsEnding" />) because the reader exited, even if it wasn't stopped.
    /// </summary>
    public void NotifyReadingStopped() => IsReadingStopped = true;

    /// <summary>
    ///     Interrupts the delays of the processing (e.g. of the retry policy), for the thread revoking the partitions not to wait for them.
    ///     The delays must be awaited using <see cref="TimeProviderExtensions.DelayAsync" />, which never resumes the processing on the
    ///     calling thread.
    /// </summary>
    public void CancelDelays() => _delaysCancellationTokenSource.Cancel();

    /// <summary>
    ///     Requests the consumer to stop and its client to disconnect, without waiting (see
    ///     <see cref="IConsumerRequestHandler.RequestStop" />).
    /// </summary>
    /// <param name="brokerMessageIdentifier">
    ///     The identifier of the message whose processing requests the stop, or <c>null</c> if the request isn't related to a message.
    /// </param>
    public void RequestStop(IBrokerMessageIdentifier? brokerMessageIdentifier = null) =>
        GetRequestHandler().RequestStop(brokerMessageIdentifier, _processingToken);

    /// <summary>
    ///     Requests the client to reconnect, without waiting (see <see cref="IConsumerRequestHandler.RequestReconnect" />).
    /// </summary>
    public void RequestReconnect() => GetRequestHandler().RequestReconnect(_processingToken);

    /// <summary>
    ///     Prevents any further message from being processed, before the processing stops the consumer (see
    ///     <see cref="IConsumerRequestHandler.CancelProcessing" />).
    /// </summary>
    public void CancelProcessing() => _requestHandler?.CancelProcessing(_processingToken);

    /// <summary>
    ///     Prevents any further message from being processed, before the processing disconnects or reconnects the client (see
    ///     <see cref="IsDisconnectRequested" />).
    /// </summary>
    public void PrepareToDisconnect()
    {
        IsDisconnectRequested = true;
        CancelProcessing();
    }

    [SuppressMessage("Usage", "VSTHRD202:Return Task directly instead of awaiting", Justification = "The async method restores the current incarnation of the caller")]
    private static async Task ExecuteAsync(ChannelIncarnation? incarnation, Func<Task> function)
    {
        CurrentIncarnation.Value = incarnation;

        await function.Invoke().ConfigureAwait(false);
    }

    private IConsumerRequestHandler GetRequestHandler() =>
        _requestHandler ??
        throw new NotSupportedException("Only the consumers derived from Consumer<TIdentifier> can be stopped or reconnected by the processing.");

    // Requires a task that isn't started yet, or it could be executing without being tracked
    private void Track(Task task)
    {
        lock (_tasksLock)
        {
            _pendingTasks.Add(task);
        }

        _ = task.ContinueWith(
            Untrack,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private void Untrack(Task task)
    {
        lock (_tasksLock)
        {
            _pendingTasks.Remove(task);

            if (_pendingTasks.Count == 0)
                _deadTaskCompletionSource.TrySetResult();
        }
    }
}
