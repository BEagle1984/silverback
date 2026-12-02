// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using Silverback.Messaging.Diagnostics;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Diagnostics;

public class CurrentActivitySnapshotTests
{
    [Fact]
    public void Restore_ShouldRestoreCapturedActivity()
    {
        using Activity previousActivity = new Activity("Previous").Start();
        CurrentActivitySnapshot snapshot = CurrentActivitySnapshot.Capture();
        using Activity activity = new Activity("Produce").Start();

        snapshot.Restore();

        Activity.Current.ShouldBeSameAs(previousActivity);
    }

    [Fact]
    public void Restore_ShouldClearCurrentActivity_WhenNoActivityWasCaptured()
    {
        CurrentActivitySnapshot snapshot = CurrentActivitySnapshot.Capture();
        using Activity activity = new Activity("Produce").Start();

        snapshot.Restore();

        Activity.Current.ShouldBeNull();
    }

    [Fact]
    public async Task Restore_ShouldRestoreCapturedActivity_WhenCapturedActivityIsStopped()
    {
        // The current activity of a flow whose activity was stopped in another flow, like the consume activity of the first message of a
        // streamed sequence, which the subscriber keeps as current while processing the next messages
        Activity staleActivity = new Activity("Stale").Start();
        await Task.Run(staleActivity.Stop);
        CurrentActivitySnapshot snapshot = CurrentActivitySnapshot.Capture();
        using Activity activity = new Activity("Produce").Start();

        snapshot.Restore();

        Activity.Current.ShouldBeSameAs(staleActivity);
    }

    [Fact]
    public void Restore_ShouldRestoreCapturedActivity_WhenExecutionContextFlowIsSuppressed()
    {
        using Activity previousActivity = new Activity("Previous").Start();
        using AsyncFlowControl flowControl = ExecutionContext.SuppressFlow();
        CurrentActivitySnapshot snapshot = CurrentActivitySnapshot.Capture();
        using Activity activity = new Activity("Produce").Start();

        snapshot.Restore();

        Activity.Current.ShouldBeSameAs(previousActivity);
    }

    [Fact]
    public async Task Restore_ShouldClearCurrentActivity_WhenExecutionContextFlowIsSuppressedAndCapturedActivityIsStopped()
    {
        Activity staleActivity = new Activity("Stale").Start();
        await Task.Run(staleActivity.Stop);

        Activity? restoredActivity = RestoreWithSuppressedFlow();

        restoredActivity.ShouldBeNull();

        // The flow must be restored on the same thread, so nothing is awaited while it's suppressed. The current activity is returned
        // before the started activity is disposed, which sets its parent as current.
        static Activity? RestoreWithSuppressedFlow()
        {
            using AsyncFlowControl flowControl = ExecutionContext.SuppressFlow();
            CurrentActivitySnapshot snapshot = CurrentActivitySnapshot.Capture();
            using Activity activity = new Activity("Produce").Start();

            snapshot.Restore();

            return Activity.Current;
        }
    }

    [Fact]
    public async Task Restore_ShouldKeepCapturedActivity_WhenExecutionContextFlowIsSuppressedAndStoppedActivityWasRestoredByStop()
    {
        Activity staleActivity = new Activity("Stale").Start();
        await Task.Run(staleActivity.Stop);

        Activity? restoredActivity = RestoreWithSuppressedFlow();

        restoredActivity.ShouldBeSameAs(staleActivity);

        // The flow must be restored on the same thread, so nothing is awaited while it's suppressed
        static Activity? RestoreWithSuppressedFlow()
        {
            using AsyncFlowControl flowControl = ExecutionContext.SuppressFlow();
            CurrentActivitySnapshot snapshot = CurrentActivitySnapshot.Capture();

            // Activity.Stop sets the stale activity, which was current when the activity was started, as current again
            Activity activity = new Activity("Produce").Start();
            activity.Stop();

            snapshot.Restore();

            return Activity.Current;
        }
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The handler is unsubscribed before the activities are disposed")]
    public void Restore_ShouldRaiseCurrentChanged_WhenCapturedActivityIsNotStopped()
    {
        using Activity previousActivity = new Activity("Previous").Start();
        CurrentActivitySnapshot snapshot = CurrentActivitySnapshot.Capture();
        using Activity activity = new Activity("Produce").Start();
        bool isRestoreNotified = false;

        // The event is static: only the changes made by this test are considered, since the tests run in parallel
        void OnCurrentChanged(object? sender, ActivityChangedEventArgs args)
        {
            if (args.Previous == activity && args.Current == previousActivity)
                isRestoreNotified = true;
        }

        Activity.CurrentChanged += OnCurrentChanged;

        try
        {
            snapshot.Restore();
        }
        finally
        {
            Activity.CurrentChanged -= OnCurrentChanged;
        }

        Activity.Current.ShouldBeSameAs(previousActivity);
        isRestoreNotified.ShouldBeTrue();
    }
}
