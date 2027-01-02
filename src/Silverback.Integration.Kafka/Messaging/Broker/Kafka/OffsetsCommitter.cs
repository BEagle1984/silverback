// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading.Tasks;
using Confluent.Kafka;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Util;

namespace Silverback.Messaging.Broker.Kafka;

/// <summary>
///     Commits the stored offsets of a consumer: in the background when requested by the processing, or right away for the final commit of a
///     revocation or a disconnection. With the auto-commit enabled, the client commits them by itself and only the callbacks are invoked.
/// </summary>
/// <remarks>
///     <para>
///         The parameterless commit never lowers an offset: librdkafka skips the partitions whose stored offset isn't greater than the last
///         committed one it knows. So every commit specifies the offsets, but only the ones that aren't committed yet: the others might not
///         be valid anymore, e.g. because the topic was recreated and its offsets started again.
///     </para>
///     <para>
///         The commits run one at a time under the commit lock, which is taken before the assignment lock of the consumer, passed to the
///         constructor. No other lock is held while the broker is awaited, and none at all while the callbacks are invoked. The methods with
///         the <c>Core</c> suffix must be called while holding the assignment lock.
///     </para>
/// </remarks>
internal sealed class OffsetsCommitter
{
    private readonly KafkaConsumer _consumer;

    private readonly IBrokerClientCallbacksInvoker _callbacksInvoker;

    private readonly ISilverbackLogger _logger;

    private readonly System.Threading.Lock _commitLock = new();

    // Guards the fields below
    private readonly System.Threading.Lock _assignmentLock;

    // The last offset stored in each partition, unless it's committed already. Always empty if the commits are left to the client.
    private readonly Dictionary<TopicPartition, TopicPartitionOffset> _uncommittedOffsets = [];

    // The results whose callbacks aren't being invoked yet: the last success of each partition, and the last failure since then
    private readonly Dictionary<(TopicPartition TopicPartition, bool IsError), TopicPartitionOffsetError> _waitingResults = [];

    private bool _isCommitRequested;

    private bool _isCommitLoopRunning;

    private Task _notifications = Task.CompletedTask;

    /// <summary>
    ///     Initializes a new instance of the <see cref="OffsetsCommitter" /> class.
    /// </summary>
    /// <param name="consumer">
    ///     The consumer.
    /// </param>
    /// <param name="callbacksInvoker">
    ///     The <see cref="IBrokerClientCallbacksInvoker" />.
    /// </param>
    /// <param name="assignmentLock">
    ///     The assignment lock of the consumer.
    /// </param>
    /// <param name="logger">
    ///     The <see cref="ISilverbackLogger" />.
    /// </param>
    public OffsetsCommitter(
        KafkaConsumer consumer,
        IBrokerClientCallbacksInvoker callbacksInvoker,
        System.Threading.Lock assignmentLock,
        ISilverbackLogger logger)
    {
        _consumer = consumer;
        _callbacksInvoker = callbacksInvoker;
        _assignmentLock = assignmentLock;
        _logger = logger;
    }

    /// <summary>
    ///     Must be called after passing an offset to the client.
    /// </summary>
    /// <param name="topicPartitionOffset">
    ///     The stored offset.
    /// </param>
    public void OnOffsetStoredCore(TopicPartitionOffset topicPartitionOffset)
    {
        if (_consumer.Configuration.CommitOffsets && !_consumer.Configuration.EnableAutoCommit)
            _uncommittedOffsets[topicPartitionOffset.TopicPartition] = topicPartitionOffset;
    }

    /// <summary>
    ///     Requests to commit the stored offsets in the background. The requests made during a commit are merged into the next one.
    /// </summary>
    public void RequestCommitCore()
    {
        _isCommitRequested = true;

        if (_isCommitLoopRunning)
            return;

        _isCommitLoopRunning = true;
        DetachedTask.RunAsync(CommitRequestedAsync).FireAndForget();
    }

    /// <summary>
    ///     Commits the stored offsets, after the commit in progress, if any. A failure is logged.
    /// </summary>
    public void Commit() => CommitAndRelease([]);

    /// <summary>
    ///     Commits the stored offsets as <see cref="Commit" /> does, then excludes the specified partitions from the following commits.
    /// </summary>
    /// <param name="partitions">
    ///     The released partitions.
    /// </param>
    public void CommitAndRelease(IReadOnlyCollection<TopicPartition> partitions)
    {
        lock (_assignmentLock)
        {
            // This commit takes over the request, or the same offsets would be committed twice, and time out twice if the broker is down
            _isCommitRequested = false;
        }

        // In a single section, or a commit requested by the other partitions could come in between
        lock (_commitLock)
        {
            CommitUncommittedOffsets();

            lock (_assignmentLock)
            {
                ReleaseCore(partitions);
            }
        }
    }

    /// <summary>
    ///     Excludes the specified partitions from the following commits. A commit in progress can still include them.
    /// </summary>
    /// <param name="partitions">
    ///     The released partitions.
    /// </param>
    public void ReleaseCore(IEnumerable<TopicPartition> partitions) =>
        partitions.ForEach(partition => _uncommittedOffsets.Remove(partition));

    /// <summary>
    ///     Forgets the stored offsets, since the whole assignment ended.
    /// </summary>
    public void ResetCore() => _uncommittedOffsets.Clear();

    /// <summary>
    ///     Waits until the commit in progress, if any, is completed.
    /// </summary>
    public void WaitForCommitInProgress()
    {
        lock (_commitLock)
        {
            // Released by the commit in progress
        }
    }

    /// <summary>
    ///     Waits until the <see cref="IKafkaOffsetCommittedCallback" /> have been invoked for all the completed commits.
    /// </summary>
    /// <returns>
    ///     A <see cref="Task" /> representing the asynchronous operation.
    /// </returns>
    public Task WaitForNotificationsAsync()
    {
        // The commit in progress might still have to hand over its result
        lock (_commitLock)
        {
            lock (_assignmentLock)
            {
                return _notifications;
            }
        }
    }

    /// <summary>
    ///     Handles the result of a commit made by the client itself, and invokes the <see cref="IKafkaOffsetCommittedCallback" /> in the
    ///     background.
    /// </summary>
    /// <param name="committedOffsets">
    ///     The result of the commit.
    /// </param>
    public void OnAutoCommitted(CommittedOffsets committedOffsets)
    {
        // The partitions that weren't part of the commit have a special offset
        List<TopicPartitionOffsetError> results = GetResults(
            committedOffsets.Offsets
                .Where(offset => !offset.Offset.IsSpecial)
                .Select(offset => offset.TopicPartitionOffset),
            committedOffsets);

        lock (_assignmentLock)
        {
            NotifyCore(results);
        }
    }

    // The client can report the same error for the request and for its partitions, or for the request only
    private static List<TopicPartitionOffsetError> GetResults(IEnumerable<TopicPartitionOffset> offsets, CommittedOffsets committedOffsets)
    {
        Dictionary<TopicPartition, Error> errors = committedOffsets.Offsets?
            .Where(offset => offset.Error is { IsError: true })
            .ToDictionary(offset => offset.TopicPartition, offset => offset.Error) ?? [];
        Error defaultError = errors.Count == 0 ? committedOffsets.Error : new Error(ErrorCode.NoError);

        return
        [
            .. offsets.Select(offset =>
                new TopicPartitionOffsetError(offset, errors.GetValueOrDefault(offset.TopicPartition, defaultError)))
        ];
    }

    private Task CommitRequestedAsync()
    {
        while (TryCommitRequested())
        {
            // The requests made during the commit are merged into the next one
        }

        return Task.CompletedTask;
    }

    // Returns false if no commit is requested, or a final one took over the request while this one was waiting for the lock
    private bool TryCommitRequested()
    {
        lock (_commitLock)
        {
            lock (_assignmentLock)
            {
                // The loop ends in the same section that finds no request, for the next request to start it again
                _isCommitLoopRunning = _isCommitRequested;
                _isCommitRequested = false;

                if (!_isCommitLoopRunning)
                    return false;
            }

            CommitUncommittedOffsets();

            return true;
        }
    }

    // Must be called while holding the commit lock
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Exception logged")]
    private void CommitUncommittedOffsets()
    {
        List<TopicPartitionOffset> offsets;

        lock (_assignmentLock)
        {
            offsets = [.. _uncommittedOffsets.Values];
        }

        if (offsets.Count == 0)
            return;

        CommittedOffsets committedOffsets;

        try
        {
            committedOffsets = _consumer.Client.Commit(offsets);
        }
        catch (Exception ex)
        {
            // E.g. the client is disconnecting
            _logger.LogConsumerCommitError(_consumer, [], ex);
            return;
        }

        EndCommit(GetResults(offsets, committedOffsets));
    }

    private void EndCommit(List<TopicPartitionOffsetError> results)
    {
        lock (_assignmentLock)
        {
            foreach (TopicPartitionOffsetError result in results.Where(result => !result.Error.IsError))
            {
                // Unless another offset was stored during the commit
                if (_uncommittedOffsets.GetValueOrDefault(result.TopicPartition) == result.TopicPartitionOffset)
                    _uncommittedOffsets.Remove(result.TopicPartition);
            }

            // Before releasing the commit lock, for the callbacks to be invoked in the order of the commits
            NotifyCore(results);
        }

        foreach (TopicPartitionOffsetError result in results)
        {
            if (result.Error.IsError)
                _logger.LogOffsetCommitError(result, _consumer);
            else
                _logger.LogOffsetCommitted(result.TopicPartitionOffset, _consumer);
        }
    }

    // The results are merged into the invocation that hasn't begun yet, if any, for a slow callback not to fall behind
    private void NotifyCore(List<TopicPartitionOffsetError> results)
    {
        bool isNotificationWaiting = _waitingResults.Count > 0;

        foreach (TopicPartitionOffsetError result in results)
        {
            if (!result.Error.IsError)
                _waitingResults.Remove((result.TopicPartition, true));

            _waitingResults[(result.TopicPartition, result.Error.IsError)] = result;
        }

        if (isNotificationWaiting || results.Count == 0)
            return;

        Task previousNotifications = _notifications;
        _notifications = DetachedTask.RunAsync(() => InvokeCallbacksAsync(previousNotifications));
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Logged by the callbacks invoker")]
    private async Task InvokeCallbacksAsync(Task previousNotifications)
    {
        await previousNotifications.ConfigureAwait(false);

        KafkaOffsetCommittedCallbackContext context = new(TakeWaitingResults(), _consumer);

        try
        {
            await _callbacksInvoker.InvokeAsync<IKafkaOffsetCommittedCallback>(callback => callback.OnOffsetsCommittedAsync(context))
                .ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The offsets are committed anyway
        }
    }

    private CommittedOffsets TakeWaitingResults()
    {
        lock (_assignmentLock)
        {
            // The failures are later than the successes of the same partitions
            List<TopicPartitionOffsetError> results = [.. _waitingResults.Values.OrderBy(result => result.Error.IsError)];
            _waitingResults.Clear();

            return new CommittedOffsets(
                results,
                results.TrueForAll(result => result.Error.IsError) ? results[^1].Error : new Error(ErrorCode.NoError));
        }
    }
}
