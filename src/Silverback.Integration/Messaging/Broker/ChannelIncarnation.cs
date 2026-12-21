// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Silverback.Util;

namespace Silverback.Messaging.Broker;

/// <summary>
///     One life of a channel, from the start of its reading until all its processing has completed, which can be after the reading is
///     stopped. It holds the processing token of the consumer, to recognize the outdated requests, and tracks the background tasks started
///     by the processing.
/// </summary>
internal sealed class ChannelIncarnation
{
    private readonly IConsumerRequestHandler? _requestHandler;

    private readonly CancellationToken _processingToken;

    private readonly System.Threading.Lock _tasksLock = new();

    private readonly HashSet<Task> _pendingTasks = [];

    public ChannelIncarnation(IConsumer consumer)
    {
        _requestHandler = Check.NotNull(consumer) as IConsumerRequestHandler;
        _processingToken = _requestHandler?.ProcessingToken ?? CancellationToken.None;
    }

    /// <summary>
    ///     Gets a value indicating whether the consumer was requested to stop or reconnect, or stopped for any other reason. After a
    ///     request, the reading and the subscribers are canceled later: no further message must be processed, nor committed with the failed
    ///     one, in the meantime.
    /// </summary>
    public bool IsStopRequested => _processingToken.IsCancellationRequested;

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
    ///     Tracks a background task and starts it on another thread.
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
        Task<Task> functionTask = new(function, CancellationToken.None, TaskCreationOptions.DenyChildAttach);
        Task task = functionTask.Unwrap();
        Track(task);
        functionTask.Start(TaskScheduler.Default);

        return task;
    }

    /// <summary>
    ///     Tracks a background task until it completes.
    /// </summary>
    /// <param name="task">
    ///     The <see cref="Task" /> to be tracked.
    /// </param>
    public void Track(Task task)
    {
        lock (_tasksLock)
        {
            _pendingTasks.Add(task);
        }

        // Added before: a task completed already is removed right away
        _ = task.ContinueWith(
            Untrack,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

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

    private IConsumerRequestHandler GetRequestHandler() =>
        _requestHandler ??
        throw new NotSupportedException("Only the consumers derived from Consumer<TIdentifier> can be stopped or reconnected by the processing.");

    private void Untrack(Task task)
    {
        lock (_tasksLock)
        {
            _pendingTasks.Remove(task);
        }
    }
}
