// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Silverback.Util;

internal static class DetachedTask
{
    /// <summary>
    ///     Executes the function on another thread, without the execution context of the caller: neither its activity nor any other
    ///     <see cref="AsyncLocal{T}" /> value flows into it.
    /// </summary>
    /// <remarks>
    ///     To be used instead of invoking an async function while the flow is suppressed: its awaits wouldn't capture any context, and a
    ///     continuation executed synchronously would inherit the one of the thread that completes the awaited task.
    /// </remarks>
    /// <param name="function">
    ///     The function to be executed.
    /// </param>
    /// <returns>
    ///     The started <see cref="Task" />.
    /// </returns>
    public static Task RunAsync(Func<Task> function)
    {
        using (ExecutionContext.SuppressFlow())
        {
            return Task.Run(function);
        }
    }
}
