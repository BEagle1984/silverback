// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Silverback.Util;

namespace Silverback.Messaging.Sequences.Chunking;

/// <summary>
///     The incomplete messages of a channel incarnation.
/// </summary>
/// <remarks>
///     Used only by the reading loop: it isn't synchronized.
/// </remarks>
internal sealed class BufferedChunkedMessages
{
    private readonly Dictionary<ChunkedMessageKey, BufferedChunkedMessage> _messages = [];

    public bool IsEmpty => _messages.Count == 0;

    /// <summary>
    ///     Gets a value indicating whether the next chunk of any message was waited for too long.
    /// </summary>
    public bool HasTimedOut => _messages.Values.Any(IsTimedOut);

    public BufferedChunkedMessage? Find(ChunkedMessageKey key) => _messages.GetValueOrDefault(key);

    /// <summary>
    ///     Gets the incomplete message of the specified source, assuming that the source can have only one (see
    ///     <see cref="RawSequencerConsumerBehavior" />).
    /// </summary>
    /// <param name="source">
    ///     The source that the chunks were received from.
    /// </param>
    /// <returns>
    ///     The message, or <c>null</c> if the source doesn't have any.
    /// </returns>
    public BufferedChunkedMessage? FindBySource(string source) => _messages.Values.FirstOrDefault(message => message.Key.Source == source);

    public void Add(BufferedChunkedMessage message) => _messages.Add(message.Key, message);

    public void Remove(BufferedChunkedMessage message) => _messages.Remove(message.Key);

    /// <summary>
    ///     Waits until the specified task, which represents the wait for the next message to be read, completes or the first timeout
    ///     elapses. The waited time is deducted from the remaining time of all the messages.
    /// </summary>
    /// <param name="task">
    ///     The task to wait for. It isn't observed.
    /// </param>
    /// <param name="cancellationToken">
    ///     The token releasing the timer. Its cancellation doesn't interrupt the wait unless it completes the task.
    /// </param>
    /// <returns>
    ///     A <see cref="Task{TResult}" /> representing the asynchronous operation. The task result contains <c>true</c> if the specified
    ///     task completed, or <c>false</c> if a timeout elapsed.
    /// </returns>
    public async Task<bool> WaitAsync(Task task, CancellationToken cancellationToken)
    {
        BufferedChunkedMessage nextToTimeOut = _messages.Values.MinBy(message => message.RemainingTime)!;
        TimeProvider timeProvider = nextToTimeOut.TimeProvider;
        TimeSpan remainingTime = nextToTimeOut.RemainingTime;

        long startTimestamp = timeProvider.GetTimestamp();

        // Rounded up, since the timer ignores the fractions of a millisecond
        Task delayTask = timeProvider.DelayAsync(TimeSpan.FromMilliseconds(Math.Ceiling(remainingTime.TotalMilliseconds)), cancellationToken);

        // The clock might have advanced before the timer was started, which would then elapse too late (or never, with the clock of an
        // injected TimeProvider)
        if (timeProvider.GetElapsedTime(startTimestamp) < remainingTime)
            await Task.WhenAny(task, delayTask).ConfigureAwait(false);

        TimeSpan waitedTime = timeProvider.GetElapsedTime(startTimestamp);
        _messages.Values.ForEach(message => message.ReduceRemainingTime(waitedTime));

        return task.IsCompleted;
    }

    public Task SkipTimedOutAsync() => RemoveAllAsync(IsTimedOut, message => message.SkipAsync());

    public Task AbortAllAsync() => RemoveAllAsync(_ => true, message => message.AbortAsync());

    private static bool IsTimedOut(BufferedChunkedMessage message) => message.RemainingTime <= TimeSpan.Zero;

    private async Task RemoveAllAsync(Func<BufferedChunkedMessage, bool> predicate, Func<BufferedChunkedMessage, Task> action)
    {
        foreach (BufferedChunkedMessage message in _messages.Values.Where(predicate).ToArray())
        {
            Remove(message);
            await action.Invoke(message).ConfigureAwait(false);
        }
    }
}
