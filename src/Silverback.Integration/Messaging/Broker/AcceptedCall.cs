// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Threading.Tasks;
using Silverback.Util;

namespace Silverback.Messaging.Broker;

/// <summary>
///     A lifecycle request that was accepted by a client.
/// </summary>
/// <param name="Completion">
///     The <see cref="Task" /> that completes when the request has been carried out, superseded or ignored.
/// </param>
/// <param name="CanWait">
///     A value indicating whether the caller can wait for the completion. It must not if the client can be waiting for the caller (see
///     <see cref="LifecycleCallScope" />).
/// </param>
internal readonly record struct AcceptedCall(Task Completion, bool CanWait)
{
    /// <summary>
    ///     Gets a value indicating whether a connect found the client already connected or connecting, and not about to be disconnected by an
    ///     error policy.
    /// </summary>
    public bool WasConnected { get; init; }

    /// <summary>
    ///     Waits for the completion, if the caller is allowed to.
    /// </summary>
    /// <returns>
    ///     The <see cref="ValueTask" /> to be returned to the caller.
    /// </returns>
    public ValueTask WaitIfAllowedAsync()
    {
        if (CanWait)
            return new ValueTask(Completion);

        Completion.FireAndForget();

        return ValueTask.CompletedTask;
    }
}
