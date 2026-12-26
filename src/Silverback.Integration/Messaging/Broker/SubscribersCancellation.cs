// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Silverback.Messaging.Broker;

/// <summary>
///     The cancellation of the subscribers, from a start of the consumer to the next one. Each channel can have its own token (see
///     <see cref="GetChannelTokenSource" />), to be canceled without affecting the other ones. The subscribers of the other channels use the
///     <see cref="ConsumerToken" />.
/// </summary>
/// <remarks>
///     <para>
///         The token sources aren't linked: canceling a linked source would invoke the callbacks registered by the subscribers one
///         channel after the other, and one of them could wait for the cancellation of the next one.
///     </para>
///     <para>
///         They are never disposed, since a subscriber can still hold its token. They have no timer and their wait handle isn't used:
///         there's nothing to release.
///     </para>
/// </remarks>
[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "Never disposed, see remarks")]
internal sealed class SubscribersCancellation
{
    [SuppressMessage("Blocker Bug", "S2930:\"IDisposables\" should be disposed", Justification = "Never disposed, see remarks")]
    private readonly CancellationTokenSource _consumerTokenSource = new();

    private readonly ConcurrentDictionary<object, CancellationTokenSource> _channelTokenSources = new();

    /// <summary>
    ///     Gets the token of the subscribers whose channel doesn't have its own. It's canceled only by <see cref="CancelAll" />.
    /// </summary>
    public CancellationToken ConsumerToken => _consumerTokenSource.Token;

    /// <summary>
    ///     Gets the token source of the specified channel, which is canceled by <see cref="CancelAll" /> as well. All the incarnations of the
    ///     channel share it until it's canceled, and the next one gets a new source.
    /// </summary>
    /// <remarks>
    ///     It must be called neither concurrently for the same channel nor after <see cref="CancelAll" />: no channel can be started by then.
    /// </remarks>
    /// <param name="channelKey">
    ///     The value that identifies the channel.
    /// </param>
    /// <returns>
    ///     The token source.
    /// </returns>
    public CancellationTokenSource GetChannelTokenSource(object channelKey)
    {
        if (_channelTokenSources.TryGetValue(channelKey, out CancellationTokenSource? tokenSource) && !tokenSource.IsCancellationRequested)
            return tokenSource;

        tokenSource = new CancellationTokenSource();
        _channelTokenSources[channelKey] = tokenSource;

        return tokenSource;
    }

    /// <summary>
    ///     Cancels all the tokens. They are all already canceled when this method returns, while the callbacks registered on them are
    ///     invoked on other threads.
    /// </summary>
    /// <returns>
    ///     The tasks that complete when the callbacks registered on each token were invoked, and fail if any of them does.
    /// </returns>
    public IReadOnlyCollection<Task> CancelAll() =>
    [
        // Enumerated right away: every token must be canceled before any callback is awaited
        _consumerTokenSource.CancelAsync(),
        .. _channelTokenSources.Values.Select(tokenSource => tokenSource.CancelAsync())
    ];
}
