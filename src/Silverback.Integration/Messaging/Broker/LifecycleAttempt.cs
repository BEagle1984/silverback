// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Threading.Tasks;

namespace Silverback.Messaging.Broker;

/// <summary>
///     A connect or disconnect that was requested or is running, to be awaited by all the callers that requested it. The reference of a
///     completed connect also identifies the connection that it established.
/// </summary>
internal sealed class LifecycleAttempt
{
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    ///     Gets the <see cref="Task" /> that completes when the attempt ends, or when it's superseded, and fails with the failure of the
    ///     attempt.
    /// </summary>
    public Task Task => _completion.Task;

    /// <summary>
    ///     Ends the attempt.
    /// </summary>
    /// <param name="failure">
    ///     The failure, or <c>null</c> if the attempt succeeded or was superseded.
    /// </param>
    public void Complete(Exception? failure = null)
    {
        if (failure == null)
        {
            _completion.SetResult();
            return;
        }

        _completion.SetException(failure);

        // Mark it as observed: it's logged already, and there might be no caller waiting for it
        _ = _completion.Task.Exception;
    }
}
