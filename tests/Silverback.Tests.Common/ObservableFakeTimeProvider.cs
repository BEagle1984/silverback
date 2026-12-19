// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Silverback.Tests;

/// <summary>
///     Records the started timers (delays and timeouts), for the tests to advance the clock only once the tested code is waiting.
/// </summary>
public class ObservableFakeTimeProvider : FakeTimeProvider
{
    private readonly System.Threading.Lock _lock = new();

    private readonly List<TimeSpan> _startedTimers = [];

    private readonly List<ObservableTimer> _timers = [];

    /// <summary>
    ///     Gets the due times of the timers started so far.
    /// </summary>
    public IReadOnlyList<TimeSpan> StartedTimers
    {
        get
        {
            lock (_lock)
            {
                return [.. _startedTimers];
            }
        }
    }

    public async Task WaitForStartedTimersAsync(int count)
    {
        await AsyncTestingUtil.WaitAsync(() => StartedTimers.Count >= count);

        StartedTimers.Count.ShouldBeGreaterThanOrEqualTo(count);
    }

    /// <summary>
    ///     Waits until a timer is pending and advances the clock to when the first one elapses.
    /// </summary>
    /// <param name="dueTime">
    ///     The due time of the timer to be elapsed, if several ones can be pending.
    /// </param>
    /// <returns>
    ///     The due time of the timer.
    /// </returns>
    public async Task<TimeSpan> ElapseNextTimerAsync(TimeSpan? dueTime = null)
    {
        (TimeSpan DueTime, TimeSpan Remaining)? nextTimer = null;
        await AsyncTestingUtil.WaitAsync(() => (nextTimer = GetNextTimer(dueTime)) != null);

        nextTimer.ShouldNotBeNull();
        Advance(nextTimer.Value.Remaining);

        return nextTimer.Value.DueTime;
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        ObservableTimer timer = new(base.CreateTimer(callback, state, dueTime, period), this);

        lock (_lock)
        {
            _timers.Add(timer);
        }

        OnScheduled(timer, dueTime);

        return timer;
    }

    private (TimeSpan DueTime, TimeSpan Remaining)? GetNextTimer(TimeSpan? dueTime)
    {
        lock (_lock)
        {
            DateTimeOffset now = GetUtcNow();

            ObservableTimer? nextTimer = _timers
                .Where(timer => timer.DueAt > now && (dueTime == null || timer.DueTime == dueTime))
                .MinBy(timer => timer.DueAt);

            return nextTimer == null ? null : (nextTimer.DueTime, nextTimer.DueAt!.Value - now);
        }
    }

    // Must be called once the timer is running, so that advancing the clock afterward elapses it
    private void OnScheduled(ObservableTimer timer, TimeSpan dueTime)
    {
        lock (_lock)
        {
            if (dueTime == Timeout.InfiniteTimeSpan)
            {
                timer.DueAt = null;
                return;
            }

            timer.DueTime = dueTime;
            timer.DueAt = GetUtcNow() + dueTime;
            _startedTimers.Add(dueTime);
        }
    }

    private void OnDisposed(ObservableTimer timer)
    {
        lock (_lock)
        {
            _timers.Remove(timer);
        }
    }

    private sealed class ObservableTimer : ITimer
    {
        private readonly ITimer _timer;

        private readonly ObservableFakeTimeProvider _timeProvider;

        public ObservableTimer(ITimer timer, ObservableFakeTimeProvider timeProvider)
        {
            _timer = timer;
            _timeProvider = timeProvider;
        }

        public TimeSpan DueTime { get; set; }

        public DateTimeOffset? DueAt { get; set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            bool changed = _timer.Change(dueTime, period);

            if (changed)
                _timeProvider.OnScheduled(this, dueTime);

            return changed;
        }

        public void Dispose()
        {
            _timeProvider.OnDisposed(this);
            _timer.Dispose();
        }

        public ValueTask DisposeAsync()
        {
            _timeProvider.OnDisposed(this);

            return _timer.DisposeAsync();
        }
    }
}
