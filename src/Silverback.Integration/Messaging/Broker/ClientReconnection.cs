// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Silverback.Util;

namespace Silverback.Messaging.Broker;

/// <summary>
///     A reconnection, whose connect must be repeated until it succeeds. Guarded by the <see cref="BrokerClient.ConnectionLock" />.
/// </summary>
[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "The token source has no timer and its wait handle isn't used: there's nothing to release")]
internal sealed class ClientReconnection
{
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private CancellationTokenSource? _delayTokenSource;

    /// <summary>
    ///     Gets the <see cref="Task" /> that completes when the reconnection succeeds or is superseded. It never fails.
    /// </summary>
    public Task Task => _completion.Task;

    /// <summary>
    ///     Ends the reconnection once the specified task has completed, whatever its outcome.
    /// </summary>
    /// <param name="task">
    ///     The <see cref="Task" /> of the connect or disconnect that the callers still have to wait for.
    /// </param>
    public void CompleteAfter(Task task) =>
        task.ContinueWith(
                _ => _completion.SetResult(),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default)
            .FireAndForget();

    /// <summary>
    ///     Begins the delay that precedes the next connect.
    /// </summary>
    /// <returns>
    ///     The <see cref="CancellationToken" /> that ends the delay (see <see cref="EndDelay" />).
    /// </returns>
    public CancellationToken BeginDelay()
    {
        _delayTokenSource = new CancellationTokenSource();

        return _delayTokenSource.Token;
    }

    /// <summary>
    ///     Ends the delay, if it's running.
    /// </summary>
    public void EndDelay() => _delayTokenSource?.CancelAsync().FireAndForget();
}
