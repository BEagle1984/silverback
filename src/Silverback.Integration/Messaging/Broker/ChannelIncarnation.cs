// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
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

    private readonly Func<IReadOnlyCollection<Delivery>>? _getReplayedDeliveries;

    private readonly Action<string>? _onCheckFailed;

    private readonly TaskCompletionSource _deadTaskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);

    [SuppressMessage("Blocker Bug", "S2930:\"IDisposables\" should be disposed", Justification = "Can be canceled after the processing completed and holds no resources")]
    private readonly CancellationTokenSource _delaysCancellationTokenSource = new();

    private int _pendingTasksCount;

    public ChannelIncarnation(IConsumer consumer)
        : this(consumer, (consumer as IConsumerRequestHandler)?.ProcessingToken ?? CancellationToken.None)
    {
    }

    /// <summary>
    ///     Initializes a new instance of the <see cref="ChannelIncarnation" /> class.
    /// </summary>
    /// <param name="consumer">
    ///     The consumer.
    /// </param>
    /// <param name="processingToken">
    ///     The processing token of the current start of the consumer.
    /// </param>
    /// <param name="subscribersTokenSource">
    ///     The source of the token passed to the subscribers, or <c>null</c> if they get the one of the consumer.
    /// </param>
    /// <param name="onResolved">
    ///     The function to be called with the messages that the ledger doesn't track anymore (see <see cref="DeliveryLedger" />).
    /// </param>
    /// <param name="getReplayedDeliveries">
    ///     The function that returns the deliveries whose message would be read again by an incarnation started now, or <c>null</c> if the
    ///     unresolved deliveries can't be checked against them. Called right before the incarnation is dead, since the next one can then
    ///     resolve the same messages.
    /// </param>
    /// <param name="onCheckFailed">
    ///     The function to be called once the incarnation is dead, with the description of each check of the ledger that failed.
    /// </param>
    public ChannelIncarnation(
        IConsumer consumer,
        CancellationToken processingToken,
        CancellationTokenSource? subscribersTokenSource = null,
        Action<IReadOnlyCollection<BrokerMessage>>? onResolved = null,
        Func<IReadOnlyCollection<Delivery>>? getReplayedDeliveries = null,
        Action<string>? onCheckFailed = null)
    {
        _consumer = Check.NotNull(consumer);
        _requestHandler = consumer as IConsumerRequestHandler;
        _processingToken = processingToken;
        SubscribersTokenSource = subscribersTokenSource;
        Ledger = new DeliveryLedger(onResolved);
        _getReplayedDeliveries = getReplayedDeliveries;
        _onCheckFailed = onCheckFailed;
    }

    /// <summary>
    ///     Gets the incarnation that the calling code belongs to: the one whose task (see <see cref="RunAsync" />) executes it or started
    ///     it, or <c>null</c>. The code can outlive the incarnation (see <see cref="Dead" />).
    /// </summary>
    public static ChannelIncarnation? Current => CurrentIncarnation.Value;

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
    ///     Gets a value indicating whether the reading was canceled (e.g. by a stop, a rollback or a revocation, or by the reader exiting). The
    ///     messages that aren't processed yet are consumed again by the next incarnation. Unlike <see cref="IsStopRequested" />, it isn't
    ///     set by a request alone and it doesn't imply that the consumer is stopping.
    /// </summary>
    /// <remarks>
    ///     It's the same signal that stops the reader, so that it never processes another message after a cancellation was attributed to
    ///     the ending and the canceled message rolled back.
    /// </remarks>
    public bool IsEnding => ReadCancellationToken.IsCancellationRequested;

    /// <summary>
    ///     Gets or sets a value indicating whether the incarnation was ended by the rollback of a message, instead of by a stop or by the end
    ///     of the connection. Set before the reading is canceled, only with MQTT: with Kafka a rollback never ends the stream of another
    ///     endpoint.
    /// </summary>
    public bool IsEndedByRollback { get; set; }

    /// <summary>
    ///     Gets a value indicating whether the reading was moved to another position while the incarnation was alive (see
    ///     <see cref="NotifyRepositioned" />).
    /// </summary>
    public bool IsRepositioned { get; private set; }

    /// <summary>
    ///     Gets a value indicating whether any partition read by the incarnation was revoked or lost while it was alive (see
    ///     <see cref="NotifyPartitionTakenAway" />). Only with Kafka.
    /// </summary>
    public bool IsPartitionTakenAway { get; private set; }

    /// <summary>
    ///     Gets the source of the token passed to the subscribers of this incarnation, or <c>null</c> if they get the one of the consumer
    ///     (see <see cref="SubscribersCancellation" />). The incarnations of the same channel share it until it's canceled.
    /// </summary>
    public CancellationTokenSource? SubscribersTokenSource { get; }

    /// <summary>
    ///     Gets the token passed to the subscribers of this incarnation, or <c>null</c> if they get the one of the consumer.
    /// </summary>
    public CancellationToken? SubscribersToken => SubscribersTokenSource?.Token;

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
    ///     Gets the deliveries of this incarnation that aren't resolved yet.
    /// </summary>
    public DeliveryLedger Ledger { get; }

    /// <summary>
    ///     Gets the chunked messages that are being collected in memory. Used only by the reading loop.
    /// </summary>
    public BufferedChunkedMessages ChunkedMessages { get; } = new();

    /// <summary>
    ///     Gets the incarnation that the calling code belongs to (see <see cref="Current" />), if it's one of the consumer that uses the
    ///     specified client and it isn't dead yet (see <see cref="Dead" />). The stop and the disconnection of the client wait
    ///     for the processing of this incarnation, which therefore must not wait for its lifecycle calls.
    /// </summary>
    /// <param name="client">
    ///     The client.
    /// </param>
    /// <returns>
    ///     The incarnation, or <c>null</c>.
    /// </returns>
    public static ChannelIncarnation? GetCallingProcessing(IBrokerClient client) =>
        Current is { Dead.IsCompleted: false } incarnation && incarnation._consumer.Client == client ? incarnation : null;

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
    ///     Marks the incarnation as repositioned: the sequences that aren't complete yet must not be completed and committed anymore, not
    ///     even if their last message was received or their max wait time elapsed. Unlike the end of the reading alone (e.g. a stop), after
    ///     which the subscriber can still complete the sequence that it received entirely. Must be called before the reading and the
    ///     subscribers are canceled.
    /// </summary>
    public void NotifyRepositioned() => IsRepositioned = true;

    /// <summary>
    ///     Notifies the incarnation that a partition is revoked or lost: the messages that aren't processed yet are consumed again, possibly by
    ///     another consumer. Must be called before the reading is canceled.
    /// </summary>
    public void NotifyPartitionTakenAway() => IsPartitionTakenAway = true;

    /// <summary>
    ///     Interrupts the delays of the processing (e.g. of the retry policy), for the thread revoking the partitions, or for the next reader
    ///     of the lost ones, not to wait for them. The delays must be awaited using <see cref="TimeProviderExtensions.DelayAsync" />, which never
    ///     resumes the processing on the calling thread.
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
    ///     Prevents any further message from being processed, before the processing stops the consumer, or disconnects or
    ///     reconnects its client (see <see cref="IConsumerRequestHandler.CancelProcessing" />).
    /// </summary>
    public void CancelProcessing() => _requestHandler?.CancelProcessing(_processingToken);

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
        Interlocked.Increment(ref _pendingTasksCount);

        _ = task.ContinueWith(
            _ => Untrack(),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private void Untrack()
    {
        if (Interlocked.Decrement(ref _pendingTasksCount) > 0)
            return;

        // Before completing the task, since the next incarnation can then resolve the same messages
        IReadOnlyList<BrokerMessage> unexplainedMessages = Ledger.GetUnexplained();
        BrokerMessage? lostMessage = _getReplayedDeliveries == null
            ? null
            : Ledger.GetUnresolved().Except(_getReplayedDeliveries.Invoke()).FirstOrDefault()?.Message;

        _deadTaskCompletionSource.TrySetResult();

        // After completing the task, since the function can run code that waits for it (e.g. a logging provider)
        if (unexplainedMessages.Count > 0)
        {
            _onCheckFailed?.Invoke(
                $"The message {unexplainedMessages[0].Identifier.ToVerboseLogString()}, and maybe others after it, was processed by " +
                $"{_consumer.DisplayName} without an outcome.");
        }

        if (lostMessage != null)
        {
            _onCheckFailed?.Invoke(
                $"The message {lostMessage.Identifier.ToVerboseLogString()}, and maybe others after it, is unresolved but isn't " +
                $"processed again by {_consumer.DisplayName}.");
        }
    }
}
