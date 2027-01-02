// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Threading;
using System.Threading.Tasks;

namespace Silverback.Util;

internal static partial class TaskExtensions
{
    /// <summary>
    ///     Observes the exception of a task that might not be awaited, for it not to be raised by
    ///     <see cref="TaskScheduler.UnobservedTaskException" />. To be used only if the failure is handled elsewhere (e.g. logged).
    /// </summary>
    /// <param name="task">
    ///     The <see cref="Task" /> whose failure is ignored. Whoever awaits it still gets the exception.
    /// </param>
    public static void IgnoreFailure(this Task task) =>
        task.ContinueWith(
                static failedTask => failedTask.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default)
            .FireAndForget();
}
