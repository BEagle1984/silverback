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

    private TaskCompletionSource<bool> _readTaskCompletionSource = new();

    private CancellationTokenSource _readCancellationTokenSource = new();

    private SequenceStore _sequenceStore;

    private int _isReading; // Using an integer instead of a bool to be able to use it with Interlocked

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

    // Unlike the token, it can be read by other threads while the reading is restarted (and the previous source disposed)
    public bool IsReadCanceled => _readCancellationTokenSource.IsCancellationRequested;

    public Task ReadTask => _readTaskCompletionSource.Task;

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

    // The reader is about to stop (e.g. a restart is pending): the messages being processed are consumed again and must not start new
    // sequences
    public virtual bool IsReadingStopping => IsReadCanceled || IsStopRequested;

    // A reader restarted after a stop gets a new sequence store when the channel is reused (as MQTT does): the work still pending on the
    // sequences of the stopped reader (e.g., a late abort) must not affect the new sequences with the same id (e.g., the chunk sequence of
    // a replayed message). Kafka creates a new channel instead.
    protected virtual bool IsSequenceStoreReplacedOnRestart => false;

    public void Complete()
    {
        lock (_channelLock)
            _channel.Writer.TryComplete();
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
            _channel = Channel.CreateBounded<T>(_capacity);
        }

        _sequenceStore.Dispose();
        _sequenceStore = CreateSequenceStore();
        InstanceId = Guid.NewGuid();
    }

    public bool StartReading(ChannelIncarnation incarnation)
    {
        if (Interlocked.CompareExchange(ref _isReading, 1, 0) == 1)
            return false;

        if (_readCancellationTokenSource.IsCancellationRequested)
        {
            _readCancellationTokenSource.Dispose();
            _readCancellationTokenSource = new CancellationTokenSource();

            // The stopped reader aborted its pending sequences already (see NotifyReadingStoppedAsync) and the new one isn't started yet.
            // The previous store isn't disposed, not to break the work still pending on its sequences.
            if (IsSequenceStoreReplacedOnRestart)
                _sequenceStore = CreateSequenceStore();
        }

        incarnation.ReadCancellationToken = ReadCancellationToken;
        Incarnation = incarnation;
        _sequenceStore.Incarnation = incarnation;

        if (_readTaskCompletionSource.Task.IsCompleted)
        {
            _readTaskCompletionSource = new TaskCompletionSource<bool>();
        }

        return true;
    }

    /// <summary>
    ///     Stops the reading for good, without waiting: the reader is canceled and no further message can be written.
    /// </summary>
    public void CancelReading()
    {
        // The callbacks registered on the token don't run on the calling thread, which can be holding a lock
        _readCancellationTokenSource.CancelAsync().FireAndForget();
        Complete();
    }

    public async Task StopReadingAsync()
    {
        if (!_readCancellationTokenSource.IsCancellationRequested)
            await _readCancellationTokenSource.CancelAsync().ConfigureAwait(false);

        await SequenceStore.AwaitAllProcessingAsync().ConfigureAwait(false);

        if (_isReading == 0)
            _readTaskCompletionSource.TrySetResult(true);

        // Completed only after the sequences stored by the read loop in the meantime are aborted (see NotifyReadingStoppedAsync)
        await _readTaskCompletionSource.Task.ConfigureAwait(false);
    }

    public async Task NotifyReadingStoppedAsync(bool hasThrown)
    {
        if (_isReading == 0)
            return;

        // The reader may have exited on its own, without being stopped
        Incarnation!.NotifyReadingStopped();

        // Abort the pending sequences before completing the read task, since StopReadingAsync can't await the sequences added after its
        // snapshot (e.g., a batch started by the message being handled when the stop was requested). The channel is still reading until
        // then, so that it can't be restarted while its sequences are being aborted.
        try
        {
            await SequenceStore.AbortAllAsync(SequenceAbortReason.ConsumerAborted).ConfigureAwait(false);
        }
        finally
        {
            await Incarnation.ChunkedMessages.AbortAllAsync().ConfigureAwait(false);

            OnReadingEnded();

            if (hasThrown || IsStopRequested)
                OnReadingInterrupted();

            // Reset the flag before completing the task, to allow the read task continuations to restart reading
            if (Interlocked.CompareExchange(ref _isReading, 0, 1) == 1)
                _readTaskCompletionSource.TrySetResult(!hasThrown);
        }
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    ///     Called when the reading ended for any reason, after the pending sequences and the incomplete chunked messages are aborted and
    ///     before the reading can be started again.
    /// </summary>
    protected virtual void OnReadingEnded()
    {
    }

    /// <summary>
    ///     Called when the reading ended because it failed or because the consumer is stopped or was requested to stop or reconnect, after
    ///     the pending sequences are aborted and before the reading can be started again. It isn't called when only this channel is stopped.
    /// </summary>
    protected virtual void OnReadingInterrupted()
    {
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

    private Channel<T> GetChannel()
    {
        lock (_channelLock)
            return _channel;
    }
}
