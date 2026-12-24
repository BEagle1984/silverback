// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Silverback.Messaging.Messages;
using Silverback.Util;

namespace Silverback.Tests.Integration.E2E.TestTypes;

/// <summary>
///     Collects the messages of each batch or custom sequence and then reads their content. The first sequence is held in the specified state
///     until the subscriber is released or canceled.
/// </summary>
public sealed class BlockingSequenceSubscriber
{
    private readonly EndingSequenceState _state;

    private readonly int _firstSequenceMessagesCount;

    private readonly bool _isExceptionSwallowed;

    private readonly TaskCompletionSource _blocked = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly TaskCompletionSource<Exception?> _firstSequenceHandled = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private int _sequencesCount;

    public BlockingSequenceSubscriber(EndingSequenceState state, int firstSequenceMessagesCount, bool isExceptionSwallowed)
    {
        _state = state;
        _firstSequenceMessagesCount = firstSequenceMessagesCount;
        _isExceptionSwallowed = isExceptionSwallowed;
    }

    /// <summary>
    ///     Gets the messages of the sequences that were processed to the end.
    /// </summary>
    public TestingCollection<string> ProcessedMessages { get; } = [];

    /// <summary>
    ///     Gets a <see cref="Task" /> that completes when the subscriber is holding the first sequence.
    /// </summary>
    public Task Blocked => _blocked.Task;

    /// <summary>
    ///     Gets a <see cref="Task" /> that completes when the subscriber returned from the first sequence, with the exception it got.
    /// </summary>
    public Task<Exception?> FirstSequenceHandled => _firstSequenceHandled.Task;

    public void Release() => _released.TrySetResult();

    public async Task HandleAsync(IAsyncEnumerable<BinaryMessage> sequence, CancellationToken cancellationToken)
    {
        bool isFirst = Interlocked.Increment(ref _sequencesCount) == 1;

        try
        {
            await ProcessAsync(sequence, isFirst, cancellationToken);
            _firstSequenceHandled.TrySetResult(null);
        }
        catch (Exception exception)
        {
            _firstSequenceHandled.TrySetResult(exception);

            if (!_isExceptionSwallowed)
                throw;
        }
    }

    private async Task ProcessAsync(IAsyncEnumerable<BinaryMessage> sequence, bool isFirst, CancellationToken cancellationToken)
    {
        List<BinaryMessage> messages = [];

        await foreach (BinaryMessage message in sequence)
        {
            messages.Add(message);

            if (isFirst && messages.Count == _firstSequenceMessagesCount)
                await OnLastMessageReceivedAsync(cancellationToken);
        }

        if (isFirst && _state is EndingSequenceState.CompleteBySize or EndingSequenceState.CompleteByMaxWaitTime)
            await BlockAsync(cancellationToken);

        List<string> contents = [];

        foreach (BinaryMessage message in messages)
        {
            contents.Add(Encoding.UTF8.GetString((await message.Content.ReadAllAsync())!));
        }

        foreach (string content in contents)
        {
            ProcessedMessages.Add(content);
        }
    }

    private Task OnLastMessageReceivedAsync(CancellationToken cancellationToken)
    {
        if (_state is EndingSequenceState.LastMessageBeingProcessed or EndingSequenceState.CompletingByMaxWaitTime)
            return BlockAsync(cancellationToken);

        if (_state == EndingSequenceState.Pending)
            _blocked.TrySetResult();

        return Task.CompletedTask;
    }

    private Task BlockAsync(CancellationToken cancellationToken)
    {
        _blocked.TrySetResult();
        return _released.Task.WaitAsync(cancellationToken);
    }
}
