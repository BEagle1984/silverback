// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Diagnostics;
using System.Threading;

namespace Silverback.Messaging.Diagnostics;

// Captures the current activity of the calling flow, to restore it after synchronous code that changes it (e.g. by starting or stopping
// an activity). The current activity might already be stopped: e.g. the consume activity of the first message of a streamed sequence,
// which the subscriber keeps as current while processing the next messages (see ActivitySources.UpdateConsumeActivity), or the activity
// captured by the execution context of a broker thread. Activity.Current refuses a stopped activity, so in that case the whole execution
// context is restored instead, as an async method would do when returning: the other async local values set in the meantime are reverted
// as well (e.g. the objects first added to the SilverbackContext) and Activity.CurrentChanged isn't raised.
internal readonly struct CurrentActivitySnapshot
{
    private readonly ExecutionContext? _executionContext;

    private readonly Activity? _activity;

    private CurrentActivitySnapshot(ExecutionContext? executionContext, Activity? activity)
    {
        _executionContext = executionContext;
        _activity = activity;
    }

    public static CurrentActivitySnapshot Capture() => new(ExecutionContext.Capture(), Activity.Current);

    // Must be called on the thread that captured the snapshot
    public void Restore()
    {
        // The setter raises Activity.CurrentChanged, unlike restoring the execution context, but refuses a stopped activity, including one
        // stopped by another thread after the check (e.g. the consume activity of the first message of a streamed sequence)
        if (Activity.Current != _activity && _activity is not { IsStopped: true })
            Activity.Current = _activity;

        // Current again, set above or e.g. by Activity.Stop, which restores the activity that was current when the stopped one was started
        if (Activity.Current == _activity)
            return;

        if (_executionContext != null)
        {
            ExecutionContext.Restore(_executionContext);
            return;
        }

        // The flow of the execution context is suppressed, so it couldn't be captured: clear the current activity, since the stopped one
        // cannot be set (otherwise the activity that was set in the meantime would stay current)
        Activity.Current = null;
    }
}
