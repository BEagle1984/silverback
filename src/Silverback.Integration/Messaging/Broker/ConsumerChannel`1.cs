// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Silverback.Diagnostics;
using Silverback.Messaging.Sequences;
using Silverback.Messaging.Sequences.Chunking;
using Silverback.Util;

namespace Silverback.Messaging.Broker;

internal class ConsumerChannel<T> : IConsumerChannel, IDisposable
{
    private readonly int _capacity;

    private readonly ISilverbackLogger _logger;

    private readonly System.Threading.Lock _channelLock = new();

    private Channel<T> _channel;

    private CancellationTokenSource _readCancellationTokenSource = new();

    private SequenceStore _sequenceStore;

    private bool _isCompleted; // Guarded by the channel lock

    private bool _isDisposed;

    public ConsumerChannel(int capacity, string id, ISilverbackLogger logger)
    {
        _capacity = capacity;
        Id = id;
        _logger = logger;

        _channel = Channel.CreateBounded<T>(_capacity);
        _sequenceStore = CreateSequenceStore();
    }

    public string Id { get; }

    public CancellationToken ReadCancellationToken => _readCancellationTokenSource.Token;

    public bool IsReadCanceled => _readCancellationTokenSource.IsCancellationRequested;

    /// <summary>
    ///     Gets the identity of the current channel buffers and processing state. Resetting the channel replaces this identity.
    /// </summary>
    public Guid InstanceId { get; private set; } = Guid.NewGuid();

    public ISequenceStore SequenceStore => _sequenceStore;

    // The current or last life of the channel, or null if the reading was never started
    public ChannelIncarnation? Incarnation { get; private set; }

    // The consumer was requested to stop or reconnect, or stopped for any other reason: the reading is canceled, or about to be, and no
    // further message must be processed
    public bool IsStopRequested => Incarnation is { IsStopRequested: true };

    // The messages being processed are consumed again and must not start new sequences
    public bool IsReadingStopping => IsReadCanceled || IsStopRequested;

    public void Complete()
    {
        lock (_channelLock)
        {
            _channel.Writer.TryComplete();
            _isCompleted = true;
        }
    }

    /// <summary>
    ///     Allows writing again, if the channel is completed. The messages that weren't read yet are kept.
    /// </summary>
    public void ReopenIfCompleted()
    {
        lock (_channelLock)
        {
            if (!_isCompleted)
                return;

            Channel<T> completedChannel = _channel;
            OpenCore();

            // The capacity is the same: all the messages find room
            while (completedChannel.Reader.TryRead(out T? message))
            {
                _channel.Writer.TryWrite(message);
            }
        }
    }

    /// <summary>
    ///     Writes the message, waiting for the reader to make room for it if the buffer is full.
    /// </summary>
    /// <param name="message">
    ///     The message to be written.
    /// </param>
    /// <returns>
    ///     A <see cref="ValueTask{TResult}" /> representing the asynchronous operation. The task result is <c>false</c> if the message wasn't
    ///     written because the channel is completed, or was completed or reset while waiting.
    /// </returns>
    public async ValueTask<bool> WriteAsync(T message)
    {
        ChannelWriter<T> writer = GetChannel().Writer;

        while (await writer.WaitToWriteAsync().ConfigureAwait(false))
        {
            if (writer.TryWrite(message))
                return true;
        }

        return false;
    }

    public async ValueTask<T> ReadAsync()
    {
        ChannelReader<T> reader = GetChannel().Reader;

        while (true)
        {
            ReadCancellationToken.ThrowIfCancellationRequested();

            if (reader.TryRead(out T? message))
                return message;

            // Checked only when there is no message to be read, which could be the awaited chunk
            BufferedChunkedMessages? chunkedMessages = Incarnation?.ChunkedMessages;

            if (chunkedMessages is { HasTimedOut: true })
            {
                // The incomplete messages are consumed again
                if (IsReadingStopping)
                    throw new OperationCanceledException(ReadCancellationToken);

                await chunkedMessages.SkipTimedOutAsync().ConfigureAwait(false);
                continue;
            }

            using CancellationTokenSource waitCancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(ReadCancellationToken);

            try
            {
                Task<bool> messageAvailable = reader.WaitToReadAsync(waitCancellationTokenSource.Token).AsTask();

                if (chunkedMessages is { IsEmpty: false } &&
                    !await chunkedMessages.WaitAsync(messageAvailable, waitCancellationTokenSource.Token).ConfigureAwait(false))
                {
                    continue;
                }

                if (!await messageAvailable.ConfigureAwait(false))
                    throw new ChannelClosedException();
            }
            finally
            {
                // Don't accumulate the waits for a message when a chunked message times out first
                await waitCancellationTokenSource.CancelAsync().ConfigureAwait(false);
            }
        }
    }

    public virtual void Reset()
    {
        lock (_channelLock)
        {
            _channel.Writer.TryComplete();
            OpenCore();
        }

        InstanceId = Guid.NewGuid();
    }

    /// <summary>
    ///     Prepares the channel to be read by the specified incarnation. The previous one, if any, must be dead already.
    /// </summary>
    /// <param name="incarnation">
    ///     The new incarnation.
    /// </param>
    public void StartReading(ChannelIncarnation incarnation)
    {
        // The previous source and store aren't disposed: they hold nothing anymore, but can still be read (e.g. by a subscriber that left a
        // background task behind)
        if (Incarnation != null)
        {
            _readCancellationTokenSource = new CancellationTokenSource();
            _sequenceStore = CreateSequenceStore();
        }

        incarnation.ReadCancellationToken = ReadCancellationToken;
        _sequenceStore.Incarnation = incarnation;
        Incarnation = incarnation;
    }

    /// <summary>
    ///     Cancels the reader without waiting for it, which ends the current incarnation. The messages can still be written.
    /// </summary>
    /// <remarks>
    ///     The callbacks registered on the token don't run on the calling thread, which can be holding a lock.
    /// </remarks>
    public void CancelReading() => _readCancellationTokenSource.CancelAsync().FireAndForget();

    /// <summary>
    ///     Aborts the pending sequences and the incomplete chunked messages, which are consumed again. Called when the reader exited.
    /// </summary>
    /// <returns>
    ///     A <see cref="Task" /> representing the asynchronous operation.
    /// </returns>
    public async Task AbortPendingAsync()
    {
        try
        {
            await SequenceStore.AbortAllAsync(SequenceAbortReason.ConsumerAborted).ConfigureAwait(false);
        }
        finally
        {
            await Incarnation!.ChunkedMessages.AbortAllAsync().ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (_isDisposed)
            return;

        _readCancellationTokenSource.Dispose();
        _sequenceStore.Dispose();

        _isDisposed = true;
    }

    // The store tells the sequencer whether the reading was canceled, not to start new sequences that would be aborted anyway
    private SequenceStore CreateSequenceStore() => new(_logger, () => IsReadingStopping);

    // Must be called while holding the channel lock
    private void OpenCore()
    {
        _channel = Channel.CreateBounded<T>(_capacity);
        _isCompleted = false;
    }

    private Channel<T> GetChannel()
    {
        lock (_channelLock)
            return _channel;
    }
}
