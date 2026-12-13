// PROTOTYPE - throwaway code for silverback-backlog#350, not production code
namespace ExecutionModelPrototype;

public interface IConsumer
{
    void Publish(Message message);

    /// <summary>Returns null once everything published is resolved and committed, else what's missing.</summary>
    string? GetPending();
}

/// <summary>A key whose incarnations run one at a time (the ConsumerChannel of the glossary).</summary>
public sealed class ChannelState(string key)
{
    public string Key { get; } = key;

    public ChannelIncarnation? Current { get; set; }

    public long Epoch { get; set; }

    public CancellationTokenSource DelayCts { get; set; } = new();
}

/// <summary>
///     Kafka: one synchronous poll thread, the assignment lock, pause/seek/resume, the blocking revoked callback and the restart plan.
/// </summary>
public sealed class KafkaModel : IBroker, IConsumer
{
    private const string SharedKey = "*";

    private readonly Sim _sim;
    private readonly Config _config;
    private readonly ISubscribers _subscribers;
    private readonly IdleClock _clock;
    private readonly Gate _lock; // the assignment lock
    private readonly Dictionary<string, Partition> _partitions = [];
    private readonly Dictionary<string, ChannelState> _channels = [];
    private readonly Queue<(bool IsAssignment, string[] Partitions)> _rebalances = [];
    private readonly List<TaskCompletionSource> _pollWaits = [];
    private TaskCompletionSource _pollSignal = NewSource();
    private long _generation;
    private bool _isStarted;
    private bool _isPollStopping;
    private bool _isCommitterActive;
    private Task _pollThread = Task.CompletedTask;
    private Task _lifecycle = Task.CompletedTask;

    public KafkaModel(Sim sim, Config config, ISubscribers subscribers, IdleClock clock)
    {
        _sim = sim;
        _config = config;
        _subscribers = subscribers;
        _clock = clock;
        _lock = new Gate(sim, "assignment lock", 2);

        clock.Wake = key =>
        {
            if (!config.Bug.HasFlag(Bug.NoWakeUps) && _channels.TryGetValue(key, out ChannelState? channel))
                channel.Current?.Wake();
        };
    }

    public bool IsStarted => _isStarted;

    /// <summary>IKafkaConsumer.Pause and Resume.</summary>
    public void SetUserPaused(string name, bool isPaused)
    {
        // In one section: a restart in between would clear the freeze and then get the pause, leaving a paused partition with a running clock
        using (_lock.Enter())
        {
            _clock.UserPaused(name, isPaused);
            GetPartition(name).IsUserPaused = isPaused;
        }

        SignalPoll();
    }

    /// <summary>The leader of every partition is unreachable: the polls return nothing.</summary>
    public bool IsUnreachable { get; set; }

    public void Publish(Message message)
    {
        using (_lock.Enter())
        {
            Partition partition = GetPartition(message.Partition);
            message.PublishedAt = _sim.Now;
            message.Offset = partition.Log.Count;
            partition.Log.Add(message);
        }

        SignalPoll();
    }

    public void Rebalance(bool isAssignment, params string[] partitions)
    {
        using (_lock.Enter())
            _rebalances.Enqueue((isAssignment, partitions));

        SignalPoll();
    }

    // The serialized client lifecycle: the requests run one at a time, in the order they were made
    public Task StartConsumerAsync() => Enqueue(StartCoreAsync);

    public Task StopConsumerAsync() => Enqueue(StopCoreAsync);

    private Task Enqueue(Func<Task> action)
    {
        Task previous = _lifecycle;

        return _lifecycle = _sim.Spawn(
            async () =>
            {
                await previous;
                await action();
            });
    }

    private Task StartCoreAsync()
    {
        using (_lock.Enter())
        {
            if (_isStarted)
                return Task.CompletedTask;

            _isStarted = true;
            _isPollStopping = false;

            foreach (Partition partition in _partitions.Values.Where(partition => partition.IsAssigned))
            {
                partition.Position = partition.Committed;
                partition.FirstPolled = null;
            }

            foreach (ChannelState channel in _channels.Values)
            {
                channel.Epoch++;

                if (GetAssigned(channel).Any())
                    StartIncarnation(channel);
                else
                    channel.Current = null; // a Stopped incarnation no longer holds back the next assignment
            }
        }

        _pollThread = _sim.Spawn(RunPollThread);
        return Task.CompletedTask;
    }

    private async Task StopCoreAsync()
    {
        List<ChannelIncarnation> incarnations;

        using (_lock.Enter())
        {
            if (!_isStarted)
                return;

            _isStarted = false;

            foreach (ChannelState channel in _channels.Values)
            {
                channel.Epoch++;
                channel.DelayCts.Cancel();
            }

            incarnations = [.. _channels.Values.Where(channel => channel.Current != null).Select(channel => channel.Current!)];
        }

        if (_config.Bug.HasFlag(Bug.StopTokenLinked))
            incarnations.ForEach(incarnation => incarnation.CancelLinkedTokens());

        await _sim.WhenAll(incarnations.Select(incarnation => incarnation.PostEnding(EndingCause.Stop)));

        using (_lock.Enter())
            _isPollStopping = true;

        SignalPoll();
        await _pollThread;

        using (_lock.Enter())
            CommitStored(_partitions.Values);
    }

    public string? GetPending()
    {
        using (_lock.Enter())
        {
            Partition? pending = _partitions.Values.FirstOrDefault(partition => partition.Committed < partition.Log.Count);
            return pending == null ? null : $"{pending.Name} committed {pending.Committed} of {pending.Log.Count} (position {pending.Position}, assigned {pending.IsAssigned}, paused {pending.IsPaused})";
        }
    }

    public Task CommitAsync(ChannelIncarnation incarnation, ConsumerTransaction transaction) => Task.CompletedTask;

    // Non-blocking, on the flow advancing the prefix. Only the broker commit goes to the coalescing committer.
    public void OnPrefixAdvanced(ChannelIncarnation incarnation, string partitionName, long prefix)
    {
        bool startCommitter;

        using (_lock.Enter())
        {
            Partition partition = _partitions[partitionName];

            if (partition.Stamp != incarnation.Generation || !partition.IsAssigned)
            {
                _sim.Cover("a store comes back stale");
                return;
            }

            partition.Stored = prefix;
            startCommitter = !_isCommitterActive;
            _isCommitterActive = true;
        }

        if (startCommitter)
        {
            _sim.Spawn(
                () =>
                {
                    using (_lock.Enter())
                    {
                        _isCommitterActive = false;
                        CommitStored(_partitions.Values.Where(partition => partition.IsAssigned));
                    }
                });
        }
    }

    public void OnEnding(ChannelIncarnation incarnation)
    {
        using (_lock.Enter())
        {
            foreach (Partition partition in _partitions.Values.Where(partition => partition.Stamp == incarnation.Generation))
            {
                partition.IsPaused = true;
            }

            incarnation.Epoch = _channels[incarnation.Channel].Epoch;
            incarnation.Queue.Complete();
        }

        _sim.Spawn(() => RunRestartPlanAsync(incarnation));
    }

    public void RequestStop(ChannelIncarnation incarnation)
    {
        incarnation.HasRequestedStop = true;
        StopConsumerAsync();
    }

    // ------------------------------------------------------------------------------------------------------------------ restart plan

    private async Task RunRestartPlanAsync(ChannelIncarnation incarnation)
    {
        ChannelState channel = _channels[incarnation.Channel];

        await incarnation.Dead;

        if (!_config.Bug.HasFlag(Bug.NoPollWait))
            await WaitForCurrentPollAsync();

        Dictionary<string, long> positions = incarnation.GetRestart().Positions;
        EndingCause cause = incarnation.Cause;
        CancellationToken delayToken;

        using (_lock.Enter())
        {
            foreach (Partition partition in _partitions.Values.Where(partition => partition.Stamp == incarnation.Generation && partition.IsAssigned))
            {
                // A record dropped by the closed queue counts as well, or it would be lost
                if (positions.TryGetValue(partition.Name, out long position) || (position = partition.FirstPolled ?? -1) >= 0)
                    partition.Position = position;
            }

            delayToken = channel.DelayCts.Token;
        }

        if (cause == EndingCause.Stop)
        {
            incarnation.RestartPlanOver.TrySetResult();
            return;
        }

        if (cause == EndingCause.Rollback)
        {
            try
            {
                await _sim.Delay(_config.RetryDelay, delayToken);
            }
            catch (OperationCanceledException)
            {
                _sim.Cover("the retry delay is canceled");
            }
        }

        using (_lock.Enter())
        {
            bool isGuarded = _config.LiteralEpoch
                ? channel.Epoch == incarnation.Epoch
                : channel.Current == incarnation; // nothing else started the channel in the meantime

            if (_config.Bug.HasFlag(Bug.UnguardedRestart))
                isGuarded = true;

            if (!isGuarded || !_isStarted || !GetAssigned(channel).Any())
            {
                _sim.Cover("a restart plan is overtaken");
                incarnation.RestartPlanOver.TrySetResult();
                return;
            }

            if (incarnation.HasRequestedStop)
                throw _sim.Fail("a channel restarts after its transaction stopped the consumer");

            incarnation.RestartPlanOver.TrySetResult();
            StartIncarnation(channel);
        }

        SignalPoll();
    }

    private Task WaitForCurrentPollAsync()
    {
        TaskCompletionSource completion = NewSource();

        using (_lock.Enter())
        {
            if (_pollThread.IsCompleted)
                return Task.CompletedTask;

            _pollWaits.Add(completion);
        }

        SignalPoll(); // stands for the timeout of Consume
        return _sim.WhenAny(completion.Task, _pollThread);
    }

    private void StartIncarnation(ChannelState channel)
    {
        if (channel.Current is { } previous && (!previous.Dead.IsCompleted || !previous.HasLoopExited || previous.RunningUserCode > 0))
            throw _sim.Fail($"{channel.Key}: an incarnation starts while the previous one is still running");

        long generation = ++_generation;

        foreach (Partition partition in GetAssigned(channel))
        {
            partition.Stamp = generation;
            partition.IsPaused = false;
            partition.FirstPolled = null;

            // The restart resumes the partitions, the ones paused by the user included (as documented on IKafkaConsumer.Pause)
            _clock.UserPaused(partition.Name, false);
            partition.IsUserPaused = false;
        }

        if (channel.Current == null)
            _clock.ChannelAdded(channel.Key);

        channel.DelayCts = new CancellationTokenSource();
        channel.Current = new ChannelIncarnation(
            _sim,
            _config,
            this,
            _subscribers,
            _clock,
            channel.Key,
            generation,
            new InputQueue(_sim, _config.QueueCapacity));
        channel.Current.Start();
        _sim.Log($"{channel.Key}/{generation} starts ({string.Join(", ", GetAssigned(channel).Select(partition => $"{partition.Name}@{partition.Position}"))})");
    }

    // ------------------------------------------------------------------------------------------------------------------ poll thread

    private void RunPollThread()
    {
        while (true)
        {
            _clock.DeliveryWaiting();
            Message? record = null;
            List<TaskCompletionSource> waits = [];
            (bool IsAssignment, string[] Partitions) rebalance = default;

            while (true)
            {
                Task signal;

                using (_lock.Enter())
                {
                    if (_isPollStopping)
                    {
                        // Left waiting on purpose: balanced by the DeliveryBlocked below
                        _clock.DeliveryBlocked();
                        _pollWaits.ForEach(wait => wait.TrySetResult());
                        _pollWaits.Clear();
                        return;
                    }

                    waits = [.. _pollWaits];
                    _pollWaits.Clear();

                    if (_rebalances.TryDequeue(out rebalance))
                        break;

                    record = TakeRecord();

                    if (record != null || waits.Count > 0)
                        break;

                    if (_pollSignal.Task.IsCompleted)
                        _pollSignal = NewSource();

                    signal = _pollSignal.Task;
                }

                _sim.Block(signal);
            }

            _clock.DeliveryBlocked();

            if (rebalance.Partitions != null)
            {
                if (rebalance.IsAssignment)
                    OnAssigned(rebalance.Partitions);
                else
                    OnRevoked(rebalance.Partitions);
            }

            if (record != null)
                Write(record);

            waits.ForEach(wait => wait.TrySetResult());
        }
    }

    private Message? TakeRecord()
    {
        if (IsUnreachable)
            return null;

        List<Partition> candidates =
            [.. _partitions.Values.Where(partition => partition is { IsAssigned: true, IsPaused: false, IsUserPaused: false } && partition.Position < partition.Log.Count)];

        if (candidates.Count == 0)
            return null;

        Partition partition = candidates[_sim.Next(candidates.Count)];
        Message message = partition.Log[(int)partition.Position++];
        partition.FirstPolled ??= message.Offset;
        return message;
    }

    // Blocks the poll thread while the queue is full, until there's room or the incarnation ends
    private void Write(Message record)
    {
        ChannelIncarnation? incarnation;

        using (_lock.Enter())
            incarnation = _channels[GetKey(record.Partition)].Current;

        if (incarnation == null)
            return;

        record.WrittenAt = _clock.Reading;
        Task<bool> write = incarnation.Queue.WriteAsync(record);
        _sim.Block(write);

        if (!write.Result)
            _sim.Cover("a polled record is dropped by the closed queue");
    }

    private void OnAssigned(string[] names)
    {
        using (_lock.Enter())
        {
            foreach (string name in names)
            {
                Partition partition = GetPartition(name);
                partition.IsAssigned = true;
                partition.Position = partition.Committed;
                partition.Stored = partition.Committed;
                partition.FirstPolled = null;
                partition.IsPaused = true;

                ChannelState channel = GetChannel(name);

                if (_config.LiteralEpoch)
                    channel.Epoch++;

                // After a Stopped transaction the stop is on its way: nothing starts until the next start
                if (!_isStarted || channel.Current?.Cause == EndingCause.Stop)
                    continue;

                if (channel.Current == null || (!_config.SharedChannel && channel.Current.Dead.IsCompleted))
                {
                    StartIncarnation(channel);
                }
                else if (channel.Current.IsLive)
                {
                    partition.Stamp = channel.Current.Generation; // joins the live incarnation with a new ledger
                    partition.IsPaused = false;
                }
                else
                {
                    _sim.Cover("a partition is assigned while the shared channel restarts");

                    if (channel.Current.RestartPlanOver.Task.IsCompleted)
                        StartIncarnation(channel);
                }
            }
        }
    }

    // Runs inside Consume and blocks the poll thread until the touched incarnations are dead, never until they restart
    private void OnRevoked(string[] names)
    {
        List<ChannelIncarnation> touched;

        using (_lock.Enter())
        {
            List<ChannelState> channels = [.. names.Select(GetChannel).Distinct()];

            // A restart plan finishing while the callback waits must not start them again
            foreach (string name in names)
            {
                GetPartition(name).IsBeingRevoked = !_config.LiteralEpoch;
            }

            foreach (ChannelState channel in channels)
            {
                if (_config.LiteralEpoch)
                    channel.Epoch++;

                if (_config.LiteralEpoch || !GetAssigned(channel).Any(partition => !names.Contains(partition.Name)))
                    channel.DelayCts.Cancel();
            }

            touched = [.. channels.Where(channel => channel.Current != null).Select(channel => channel.Current!)];
        }

        List<Task> waits = [.. touched.Select(incarnation => incarnation.PostEnding(EndingCause.Revocation))];

        if (_config.Bug.HasFlag(Bug.RevocationWaitsForRestart))
            waits.AddRange(touched.Select(incarnation => incarnation.RestartPlanOver.Task));

        _sim.Block(_sim.WhenAll(waits));

        using (_lock.Enter())
        {
            List<Partition> revoked = [.. names.Select(GetPartition)];
            CommitStored(revoked);

            foreach (Partition partition in revoked)
            {
                partition.IsAssigned = false;
                partition.IsBeingRevoked = false;
                partition.Stamp = 0;
            }
        }
    }

    // ------------------------------------------------------------------------------------------------------------------ helpers

    private void CommitStored(IEnumerable<Partition> partitions)
    {
        foreach (Partition partition in partitions.Where(partition => partition.Stored > partition.Committed))
        {
            partition.Committed = partition.Stored;
            ((Subscribers)_subscribers).CheckCommit(partition.Name, partition.Committed, partition.Log);
        }
    }

    private IEnumerable<Partition> GetAssigned(ChannelState channel) =>
        _partitions.Values.Where(partition => partition is { IsAssigned: true, IsBeingRevoked: false } && GetKey(partition.Name) == channel.Key);

    private string GetKey(string partition) => _config.SharedChannel ? SharedKey : partition;

    private Partition GetPartition(string name) =>
        _partitions.TryGetValue(name, out Partition? partition) ? partition : _partitions[name] = new Partition(name);

    private ChannelState GetChannel(string partition)
    {
        string key = GetKey(partition);
        return _channels.TryGetValue(key, out ChannelState? channel) ? channel : _channels[key] = new ChannelState(key);
    }

    private void SignalPoll() => Volatile.Read(ref _pollSignal).TrySetResult();

    private static TaskCompletionSource NewSource() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class Partition(string name)
    {
        public string Name { get; } = name;

        public List<Message> Log { get; } = [];

        public long Position { get; set; }

        public long? FirstPolled { get; set; }

        public bool IsAssigned { get; set; }

        public bool IsBeingRevoked { get; set; }

        public bool IsUserPaused { get; set; }

        public bool IsPaused { get; set; }

        public long Stamp { get; set; }

        public long Stored { get; set; }

        public long Committed { get; set; }
    }
}

/// <summary>
///     MQTT: a broker with one queue and an in-flight window, one receive handler at a time, N channels, the replay from the dead ledger.
///     The sessions are left out (the acknowledgment against a reconnect isn't part of the question).
/// </summary>
public sealed class MqttModel : IBroker, IConsumer
{
    private readonly Sim _sim;
    private readonly Config _config;
    private readonly ISubscribers _subscribers;
    private readonly IdleClock _clock;
    private readonly Gate _lock;
    private readonly LinkedList<Message> _brokerQueue = [];
    private readonly List<ChannelState> _channels = [];
    private readonly List<InputQueue> _queues = [];
    private TaskCompletionSource _signal = NewSource();
    private int _inFlight; // as the broker sees it
    private int _received; // as the client sees it
    private int _nextChannel;
    private long _generation;
    private bool _isStarted;

    public MqttModel(Sim sim, Config config, ISubscribers subscribers, IdleClock clock)
    {
        _sim = sim;
        _config = config;
        _subscribers = subscribers;
        _clock = clock;
        _lock = new Gate(sim, "lifecycle lock", 2);

        clock.Wake = key =>
        {
            if (!config.Bug.HasFlag(Bug.NoWakeUps))
                _channels[int.Parse(key)].Current?.Wake();
        };
    }

    public void StartConsumer()
    {
        using (_lock.Enter())
        {
            _isStarted = true;

            for (int i = 0; i < _config.Channels; i++)
            {
                _channels.Add(new ChannelState(i.ToString()));
                _queues.Add(new InputQueue(_sim, _config.QueueCapacity));
                _clock.ChannelAdded(_channels[i].Key);
            }

            _channels.ForEach(StartIncarnation);
        }

        _sim.Spawn(RunReceiveHandlerAsync);
    }

    public void Publish(Message message)
    {
        using (_lock.Enter())
        {
            message.PublishedAt = _sim.Now;
            _brokerQueue.AddLast(message);
        }

        Signal();
    }

    public string? GetPending()
    {
        using (_lock.Enter())
            return _brokerQueue.Count == 0 && _inFlight == 0 ? null : $"{_inFlight} unacknowledged, {_brokerQueue.Count} in the broker";
    }

    public Task CommitAsync(ChannelIncarnation incarnation, ConsumerTransaction transaction)
    {
        int count = transaction.Members.Sum(member => member.Deliveries.Count);

        using (_lock.Enter())
        {
            _received -= count;
            _clock.Unacknowledged(_received);
        }

        if (_config.RoundTrip == 0)
            Release(count);
        else
            _sim.Spawn(() => ReleaseAfterRoundTripAsync(count));

        return Task.CompletedTask;
    }

    // The whole round trip is on the acknowledgment
    private async Task ReleaseAfterRoundTripAsync(int count)
    {
        await _sim.Delay(_config.RoundTrip);
        Release(count);
    }

    private void Release(int count)
    {
        using (_lock.Enter())
            _inFlight -= count;

        Signal();
    }

    public void OnPrefixAdvanced(ChannelIncarnation incarnation, string partition, long prefix)
    {
    }

    public void OnEnding(ChannelIncarnation incarnation) => _sim.Spawn(() => RunRestartPlanAsync(incarnation));

    public void RequestStop(ChannelIncarnation incarnation) => _isStarted = false;

    private async Task RunRestartPlanAsync(ChannelIncarnation incarnation)
    {
        await incarnation.Dead;
        ChannelState channel = _channels[int.Parse(incarnation.Channel)];
        List<Message> unresolved = incarnation.GetRestart().Unresolved;
        _clock.Pending(unresolved.Count);
        _queues[int.Parse(incarnation.Channel)].Prepend(unresolved);
        await _sim.Delay(_config.RetryDelay);

        using (_lock.Enter())
        {
            if (_isStarted && channel.Current == incarnation)
                StartIncarnation(channel);
        }
    }

    private void StartIncarnation(ChannelState channel)
    {
        if (channel.Current is { } previous && (!previous.Dead.IsCompleted || !previous.HasLoopExited || previous.RunningUserCode > 0))
            throw _sim.Fail($"{channel.Key}: an incarnation starts while the previous one is still running");

        channel.Current = new ChannelIncarnation(
            _sim,
            _config,
            this,
            _subscribers,
            _clock,
            channel.Key,
            ++_generation,
            _queues[int.Parse(channel.Key)]);
        channel.Current.Start();
    }

    private async Task RunReceiveHandlerAsync()
    {
        while (true)
        {
            _clock.DeliveryWaiting();
            Message? message;

            while (true)
            {
                Task signal;

                using (_lock.Enter())
                {
                    message = _inFlight < _config.Window ? _brokerQueue.First?.Value : null;

                    if (message != null)
                    {
                        _brokerQueue.RemoveFirst();
                        _inFlight++;
                        _clock.Unacknowledged(++_received);
                        _clock.Pending(1);
                        break;
                    }

                    if (_brokerQueue.Count > 0)
                        _sim.Cover("the window is full");

                    if (_signal.Task.IsCompleted)
                        _signal = NewSource();

                    signal = _signal.Task;
                }

                await signal;
            }

            _clock.DeliveryBlocked();
            message.WrittenAt = _clock.Reading;

            int channel = message.IsChunk
                ? message.Id.Sum(character => character) % _config.Channels
                : _nextChannel++ % _config.Channels;

            await _queues[channel].WriteAsync(message);
        }
    }

    private void Signal() => Volatile.Read(ref _signal).TrySetResult();

    private static TaskCompletionSource NewSource() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
