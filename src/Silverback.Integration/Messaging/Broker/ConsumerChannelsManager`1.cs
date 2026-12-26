// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Silverback.Diagnostics;
using Silverback.Messaging.Diagnostics;
using Silverback.Util;

namespace Silverback.Messaging.Broker;

internal abstract class ConsumerChannelsManager<TChannel> : IDisposable
    where TChannel : IConsumerChannel
{
    private readonly IConsumer _consumer;

    private readonly ISilverbackLogger _logger;

    private bool _isDisposed;

    protected ConsumerChannelsManager(IConsumer consumer, ISilverbackLogger logger)
    {
        _consumer = Check.NotNull(consumer);
        _logger = Check.NotNull(logger);
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected abstract IEnumerable<TChannel> GetChannels();

    /// <summary>
    ///     Ends the current incarnation of the channel, if it isn't ending yet, without waiting for its processing. Called when the consumer
    ///     is disposed and when the reader exits for any reason, before the pending sequences and the incomplete chunked messages are
    ///     aborted. In this case the stop is already requested, if the reader failed.
    /// </summary>
    /// <param name="channel">
    ///     The channel.
    /// </param>
    protected abstract void EndChannel(TChannel channel);

    /// <summary>
    ///     Starts the reader even if the specified incarnation was already requested to stop: it then exits at once.
    /// </summary>
    /// <param name="channel">
    ///     The channel, whose previous incarnation must be dead.
    /// </param>
    /// <param name="incarnation">
    ///     The new incarnation.
    /// </param>
    protected void StartReading(TChannel channel, ChannelIncarnation incarnation)
    {
        channel.StartReading(incarnation);

        // The loop outlives the caller, which may be processing the message being rolled back: it must not inherit its async context,
        // or the objects stored in the SilverbackContext would leak into the messages read by the new loop
        using (ExecutionContext.SuppressFlow())
        {
            incarnation.RunAsync(() => ReadChannelAsync(channel, incarnation)).FireAndForget();
        }
    }

    protected virtual void Dispose(bool disposing)
    {
        if (_isDisposed)
            return;

        TChannel[] channels = [.. GetChannels()];
        channels.ForEach(EndChannel);
        Task.WhenAll(channels.Select(channel => channel.Incarnation?.Dead ?? Task.CompletedTask)).SafeWait();
        channels.OfType<IDisposable>().ForEach(channel => channel.Dispose());

        _logger.LogAllChannelsDisposed(_consumer);

        _isDisposed = true;
    }

    protected abstract Task ReadChannelOnceAsync(TChannel channel);

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Exception logged")]
    private async Task ReadChannelAsync(TChannel channel, ChannelIncarnation incarnation)
    {
        bool hasThrown = false;

        try
        {
            _logger.LogChannelProcessingLoopStarting(_consumer, channel);

            while (!channel.ReadCancellationToken.IsCancellationRequested && !incarnation.IsStopRequested)
            {
                _logger.LogChannelReading(_consumer, channel);

                await ReadChannelOnceAsync(channel).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogChannelProcessingLoopCanceled(_consumer, channel);
        }
        catch (ChannelClosedException)
        {
            // Ignore the ChannelClosedException as it might be thrown because of a race condition during retry and in any case
            // it means that operation is being canceled
            _logger.LogChannelProcessingLoopClosed(_consumer, channel);
        }
        catch (Exception ex)
        {
            if (ex is not ConsumerPipelineFatalException)
                _logger.LogConsumerFatalError(_consumer, ex);

            hasThrown = true;
        }

        _logger.LogChannelProcessingLoopExited(_consumer, channel);

        // Request the stop before ending the channel, for it not to be started again
        if (hasThrown)
            incarnation.RequestStop();

        EndChannel(channel);

        await channel.AbortPendingAsync().ConfigureAwait(false);
    }
}
