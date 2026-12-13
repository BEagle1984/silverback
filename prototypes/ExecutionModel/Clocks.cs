// PROTOTYPE - throwaway code for silverback-backlog#350, not production code
namespace ExecutionModelPrototype;

/// <summary>
///     The idle clock of the buffered chunked messages. The transitions are posted by the loops, the transactions and the broker's delivery
///     thread. <see cref="Remaining" /> returns null when the clock is paused and only a wake-up can make the wait worth recomputing.
/// </summary>
public abstract class IdleClock(Sim sim)
{
    public Action<string>? Wake { get; set; }

    public long WakeUps { get; protected set; }

    protected Sim Sim { get; } = sim;

    public virtual void ChannelAdded(string channel)
    {
    }

    public virtual void ChannelRemoved(string channel)
    {
    }

    public virtual void LoopIdle(string channel)
    {
    }

    public virtual void LoopBusy(string channel)
    {
    }

    public virtual void BatchOpened()
    {
    }

    public virtual void BatchClosed(string channel)
    {
    }

    public virtual void BatchCompleted(string channel)
    {
    }

    public virtual void DeliveryBlocked()
    {
    }

    /// <summary>The number of messages received and not acknowledged yet (MQTT).</summary>
    public virtual void Unacknowledged(int count)
    {
    }

    /// <summary>Messages entering the input queues (received or replayed, MQTT), or done with by a loop (negative).</summary>
    public virtual void Pending(int count)
    {
    }

    /// <summary>The user paused or resumed a partition (Kafka).</summary>
    public virtual void UserPaused(string partition, bool isPaused)
    {
    }

    /// <summary>The clock reading, when the rule has one (oracle).</summary>
    public virtual long? Reading => null;

    /// <summary>Another delivery of a buffered message, possibly a duplicate that doesn't restart its timeout.</summary>
    public virtual void DeliveryAdded(ConsumedMessage message)
    {
    }

    public virtual void DeliveryWaiting()
    {
    }

    public abstract void Arm(ConsumedMessage message, string channel);

    public virtual void Disarm(ConsumedMessage message)
    {
    }

    public abstract long? Remaining(ConsumedMessage message);
}

/// <summary>
///     The rule as decided (Q21, Q24, Q25): a budget per message, the three pause conditions, a wake-up of the affected loops at every
///     transition. The state needs a consumer-wide lock, since the conditions span the incarnations (each with its own gate).
/// </summary>
public sealed class BudgetClock(Sim sim, bool clientWide, long timeout) : IdleClock(sim)
{
    private readonly Gate _lock = new(sim, "clock", 5);
    private readonly Dictionary<string, (bool Idle, int Closed)> _channels = [];
    private readonly Dictionary<ConsumedMessage, (string Channel, long Budget)> _budgets = [];
    private bool _deliveryBlocked = true;
    private long _lastTick;

    public override void ChannelAdded(string channel) => Transition(() => _channels[channel] = (false, 0));

    public override void ChannelRemoved(string channel) => Transition(() => _channels.Remove(channel));

    public override void LoopIdle(string channel) => Set(channel, state => (true, state.Closed));

    public override void LoopBusy(string channel) => Set(channel, state => (false, state.Closed));

    public override void BatchClosed(string channel) => Set(channel, state => (state.Idle, state.Closed + 1));

    public override void BatchCompleted(string channel) => Set(channel, state => (state.Idle, state.Closed - 1));

    public override void DeliveryBlocked() => Transition(() => _deliveryBlocked = true);

    public override void DeliveryWaiting() => Transition(() => _deliveryBlocked = false);

    public override void Arm(ConsumedMessage message, string channel)
    {
        using (_lock.Enter())
        {
            Advance();
            _budgets[message] = (channel, timeout);
        }
    }

    public override void Disarm(ConsumedMessage message)
    {
        using (_lock.Enter())
            _budgets.Remove(message);
    }

    public override long? Remaining(ConsumedMessage message)
    {
        using (_lock.Enter())
        {
            Advance();
            (string channel, long budget) = _budgets[message];
            return budget <= 0 ? 0 : IsRunning(channel) ? budget : null;
        }
    }

    private void Set(string channel, Func<(bool Idle, int Closed), (bool Idle, int Closed)> change) =>
        Transition(() => _channels[channel] = change(_channels[channel]));

    private void Transition(Action change)
    {
        List<string> affected;

        using (_lock.Enter())
        {
            Advance();
            HashSet<string> before = [.. _channels.Keys.Where(IsRunning)];
            change();
            affected = [.. _channels.Keys.Where(channel => IsRunning(channel) && !before.Contains(channel))];
            WakeUps += affected.Count;
        }

        // Only a resumed clock needs the wake-up: a paused one only makes the wait end too early
        affected.ForEach(channel => Wake?.Invoke(channel));
    }

    private void Advance()
    {
        long elapsed = Sim.Now - _lastTick;
        _lastTick = Sim.Now;

        if (elapsed == 0)
            return;

        foreach ((ConsumedMessage message, (string channel, long budget)) in _budgets.ToList())
        {
            if (IsRunning(channel))
                _budgets[message] = (channel, budget - elapsed);
        }
    }

    private bool IsRunning(string channel)
    {
        if (_deliveryBlocked || !_channels.ContainsKey(channel))
            return false;

        return clientWide
            ? _channels.Values.All(state => state.Idle && state.Closed == 0)
            : _channels[channel] is { Idle: true, Closed: 0 };
    }
}

/// <summary>
///     The simplification: one clock per consumer, stopped while anything holds it. A message only keeps the clock reading at which it
///     expires. No wake-ups: the idle time never runs faster than the wall time, so waiting for the remaining idle time can end too early
///     (and is then repeated), never too late.
/// </summary>
public sealed class HoldClock(Sim sim, bool isKafka, long timeout, bool openBatchesHold = false, bool fullWindowHolds = false, bool deliveriesRestart = false) : IdleClock(sim)
{
    private const long Floor = 250; // the poll interval while held

    private readonly Gate _lock = new(sim, "clock", 5);
    private readonly HashSet<string> _idleChannels = [];
    private int _holds = 1; // the delivery thread isn't waiting yet
    private long _elapsed;
    private long _runningSince;
    private long _lastDelivery;

    // The window: full means that the count is at its limit, which is unknown but never below the highest count seen so far
    private readonly Dictionary<ConsumedMessage, int> _partialChunks = [];
    private int _unacknowledged;
    private int _highestUnacknowledged;

    private bool IsRunning =>
        _holds == 0 &&
        !(fullWindowHolds && _unacknowledged >= _highestUnacknowledged && _unacknowledged > _partialChunks.Values.Sum());

    public override void ChannelAdded(string channel) => Change(isKafka ? 0 : 1);

    public override void ChannelRemoved(string channel)
    {
        bool wasIdle;

        using (_lock.Enter())
            wasIdle = _idleChannels.Remove(channel);

        Change(isKafka || wasIdle ? 0 : -1);
    }

    public override void LoopIdle(string channel)
    {
        bool changed;

        using (_lock.Enter())
            changed = _idleChannels.Add(channel);

        if (changed && !isKafka)
            Change(-1);
    }

    public override void LoopBusy(string channel)
    {
        bool changed;

        using (_lock.Enter())
            changed = _idleChannels.Remove(channel);

        if (changed && !isKafka)
            Change(1);
    }

    public override void BatchOpened() => Change(openBatchesHold && !isKafka ? 1 : 0);

    public override void BatchClosed(string channel) => Change(openBatchesHold || isKafka ? 0 : 1);

    public override void BatchCompleted(string channel) => Change(isKafka ? 0 : -1);

    // Posted when the delivery thread gets something, so it's also the time of the last delivery
    public override void DeliveryBlocked()
    {
        Change(1);
        _lastDelivery = _elapsed;
    }

    public override void DeliveryWaiting() => Change(-1);

    public override void DeliveryAdded(ConsumedMessage message)
    {
        using (_lock.Enter())
        {
            Tick();
            _partialChunks[message] = message.Deliveries.Count;
        }
    }

    public override void Unacknowledged(int count)
    {
        using (_lock.Enter())
        {
            Tick();
            _unacknowledged = count;
            _highestUnacknowledged = Math.Max(_highestUnacknowledged, count);
        }
    }

    public override void Arm(ConsumedMessage message, string channel)
    {
        using (_lock.Enter())
        {
            Tick();
            _partialChunks[message] = message.Deliveries.Count;
            message.ExpiresAt = _elapsed + timeout;
        }
    }

    public override void Disarm(ConsumedMessage message)
    {
        using (_lock.Enter())
        {
            Tick();
            _partialChunks.Remove(message);
        }
    }

    public override long? Remaining(ConsumedMessage message)
    {
        using (_lock.Enter())
        {
            Tick();
            long expiresAt = deliveriesRestart && !isKafka ? Math.Max(message.ExpiresAt, _lastDelivery + timeout) : message.ExpiresAt;
            long remaining = Math.Max(0, expiresAt - _elapsed);
            return remaining == 0 || IsRunning ? remaining : Math.Max(remaining, Floor);
        }
    }

    private void Change(int holds)
    {
        if (holds == 0)
            return;

        using (_lock.Enter())
        {
            Tick();
            _holds += holds;

            if (_holds < 0)
                throw Sim.Fail("clock released more than held");
        }
    }

    private void Tick()
    {
        if (IsRunning)
            _elapsed += Sim.Now - _runningSince;

        _runningSince = Sim.Now;
    }
}

/// <summary>
///     The baseline: plain wall time since the last chunk, checked by the loop only once its queue is empty.
/// </summary>
public sealed class WallClock(Sim sim, long timeout) : IdleClock(sim)
{
    public override void Arm(ConsumedMessage message, string channel) => message.ExpiresAt = Sim.Now + timeout;

    public override long? Remaining(ConsumedMessage message) => Math.Max(0, message.ExpiresAt - Sim.Now);
}

/// <summary>
///     The chosen rule, with the smallest state: one clock per consumer (Hold, Release, reading). Kafka holds it whenever the poll thread isn't
///     waiting in Consume. MQTT holds it for each message between its receipt (or its replay) and the end of its handling by the loop, and for
///     each closed batch until it's completed. A message keeps the reading at which it expires. No wake-ups.
/// </summary>
public sealed class SingleClock(Sim sim, bool isKafka, long timeout, bool pauseFreezes) : IdleClock(sim)
{
    private const long MinWait = 250; // while held, or a short remaining time would become a hot loop

    private readonly Gate _lock = new(sim, "clock", 5);
    private readonly HashSet<string> _pausedPartitions = [];
    private readonly Dictionary<string, long> _resumedAt = [];
    private int _holds = isKafka ? 1 : 0;
    private long _elapsed;
    private long _changedAt;

    public override long? Reading => Change(0);

    public override void DeliveryBlocked() => Change(isKafka ? 1 : 0);

    public override void DeliveryWaiting() => Change(isKafka ? -1 : 0);

    public override void Pending(int count) => Change(isKafka ? 0 : count);

    public override void BatchClosed(string channel) => Change(isKafka ? 0 : 1);

    public override void BatchCompleted(string channel) => Change(isKafka ? 0 : -1);

    public override void Arm(ConsumedMessage message, string channel) => message.ExpiresAt = Change(0) + timeout;

    public override void UserPaused(string partition, bool isPaused)
    {
        if (!pauseFreezes)
            return;

        using (_lock.Enter())
        {
            Tick();

            if (isPaused)
                _pausedPartitions.Add(partition);
            else if (_pausedPartitions.Remove(partition))
                _resumedAt[partition] = _elapsed; // the timeout restarts in full
        }
    }

    public override long? Remaining(ConsumedMessage message)
    {
        using (_lock.Enter())
        {
            Tick();

            if (_pausedPartitions.Contains(message.Partition))
                return MinWait;

            if (_resumedAt.TryGetValue(message.Partition, out long resumedAt))
                message.ExpiresAt = Math.Max(message.ExpiresAt, resumedAt + timeout);

            long remaining = message.ExpiresAt - _elapsed;
            return remaining <= 0 ? 0 : _holds > 0 ? Math.Max(remaining, MinWait) : remaining;
        }
    }

    private long Change(int holds)
    {
        using (_lock.Enter())
        {
            Tick();
            _holds += holds;

            if (_holds < 0)
                throw Sim.Fail("clock released more than held");

            return _elapsed;
        }
    }

    private void Tick()
    {
        if (_holds == 0)
            _elapsed += Sim.Now - _changedAt;

        _changedAt = Sim.Now;
    }
}
