// PROTOTYPE - throwaway code for silverback-backlog#350, not production code
// Names follow silverback-backlog#347.
namespace ExecutionModelPrototype;

public enum Outcome { None, Committed, Skipped, RolledBack, Stopped, Released }

public enum EndingCause { None, Rollback, Revocation, Stop }

public enum CancelReason { None, EarlierRollback, Stop, Revoked }

public enum PolicyDecision { Retry, Skip, Stop }

/// <summary>Deliberate bugs, to prove that the exploration finds them.</summary>
[Flags]
public enum Bug
{
    None = 0,
    CancelBeforeAbort = 1,
    DecideWithAddsInFlight = 2,
    EffectRunnerLosesWork = 4,
    DeadWithoutLoop = 8,
    NoPollWait = 16,
    UnguardedRestart = 32,
    ExpireBeforeDequeue = 64,
    CauseDoesNotEscalate = 128,
    CommitWithoutPrefix = 256,
    NoWakeUps = 512,
    StopTokenLinked = 1024,
    RevocationWaitsForRestart = 2048,
    RecomputeIsTransition = 4096,
    DequeueBeforeClock = 8192
}

public sealed record Config
{
    public bool IsKafka { get; init; } = true;

    public bool SharedChannel { get; init; }

    public int Channels { get; init; } = 1; // MQTT

    public int QueueCapacity { get; init; } = 2;

    public int BatchSize { get; init; } = 3;

    public long BatchMaxWait { get; init; } = 400;

    public long Timeout { get; init; } = 2000;

    public int Window { get; init; } = 20; // MQTT

    public long RoundTrip { get; init; } // MQTT

    public long RetryDelay { get; init; } = 100;

    public Bug Bug { get; init; }

    /// <summary>
    ///     The restart epoch exactly as written in the execution model ticket: bumped by every revocation and assignment of the channel.
    /// </summary>
    public bool LiteralEpoch { get; init; }

    /// <summary>
    ///     "Later than the rolled back transaction" exactly as written in the tracking model: by the first receive order of the members,
    ///     instead of the order in which the transactions were opened.
    /// </summary>
    public bool LiteralLaterRule { get; init; }

    /// <summary>
    ///     The outcome table exactly as written: a canceled batch whose subscribers returned normally is committed, even if one of them
    ///     swallowed the abort and never got the last messages.
    /// </summary>
    public bool LiteralSwallowedAbort { get; init; }
}

public sealed record Message(string Id, string Partition, string Endpoint, int Chunk = -1, int Chunks = 0)
{
    public long PublishedAt { get; set; }

    public long Offset { get; set; }

    public long? WrittenAt { get; set; } // the clock reading when it was received (oracle)

    public bool IsChunk => Chunk >= 0;

    public bool IsLast => Chunk == Chunks - 1;

    public override string ToString() => IsChunk ? $"{Id}[{Chunk}]" : Id;
}

public sealed class Delivery(Message message, long receiveOrder)
{
    public Message Message { get; } = message;

    public long ReceiveOrder { get; } = receiveOrder;

    public bool IsResolved { get; set; }
}

public sealed class ConsumedMessage(string id, string partition, string endpoint)
{
    public string Id { get; } = id;

    public string Partition { get; } = partition;

    public string Endpoint { get; } = endpoint;

    public List<Delivery> Deliveries { get; } = [];

    public bool IsPulled { get; set; }

    public long ExpiresAt { get; set; }

    public int LastIndex => Deliveries.Max(delivery => delivery.Message.Chunk);
}

public sealed record Decision(Outcome Outcome, bool RunPolicies = false);

public sealed class ConsumerTransaction(string name, bool isBatch)
{
    public string Name { get; } = name;

    public bool IsBatch { get; } = isBatch;

    public List<ConsumedMessage> Members { get; } = [];

    public bool IsMembershipClosed { get; set; }

    public int AddsInFlight { get; set; }

    public bool HaveSubscribersReturned { get; set; }

    public bool IsIncomplete { get; set; }

    public CancelReason CancelReason { get; set; }

    public bool HavePoliciesStarted { get; set; }

    public int PolicyRuns { get; set; } // oracle

    public Exception? Failure { get; set; }

    public bool IsDeciding { get; set; }

    public Outcome Outcome { get; set; }

    public BatchStream? Stream { get; set; }

    public CancellationTokenSource? Cts { get; set; }

    public SimTimer? MaxWaitTimer { get; set; }

    public TaskCompletionSource Completed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public long OpenOrder { get; set; }

    public long GetOrder(bool isLiteral) => isLiteral ? FirstReceiveOrder : OpenOrder;

    private long FirstReceiveOrder => Members.Count == 0 ? long.MaxValue : Members.Min(member => member.Deliveries[0].ReceiveOrder);

    // Pure: the outcome table
    public Decision? TryDecide(Config config)
    {
        if (CancelReason == CancelReason.EarlierRollback)
            return new Decision(Outcome.Released);

        if (IsIncomplete)
            return new Decision(Outcome.Skipped);

        bool noAdds = AddsInFlight == 0 || config.Bug.HasFlag(Bug.DecideWithAddsInFlight);

        if (!HaveSubscribersReturned || (IsBatch && !(IsMembershipClosed && noAdds)))
            return null;

        // A canceled batch can't be told from one left early on purpose: what was never handed over is delivered again
        if (CancelReason != CancelReason.None && !config.LiteralSwallowedAbort && IsBatch && Members.Any(member => !member.IsPulled))
            return new Decision(Outcome.Released);

        if (CancelReason == CancelReason.Revoked)
            return new Decision(Failure == null ? Outcome.Committed : Outcome.Released);

        if (Failure is OperationCanceledException or StreamAbortedException && CancelReason != CancelReason.None)
            return new Decision(Outcome.Released);

        if (Failure != null)
            return new Decision(Outcome.None, RunPolicies: true);

        // Every member, pulled or not: returning early is the subscriber's decision (the unpulled ones are logged as a warning)
        return new Decision(Outcome.Committed);
    }
}

public sealed class StreamAbortedException() : Exception("stream aborted");

/// <summary>The push waits until the subscriber asks for the next message, as MessageStreamEnumerable does.</summary>
public sealed class BatchStream(Sim sim, Action<ConsumedMessage> onPull)
{
    private readonly Gate _lock = new(sim, "stream", 1);
    private ConsumedMessage? _pending;
    private TaskCompletionSource? _pushed;
    private TaskCompletionSource? _pull;
    private bool _isPulled;
    private bool _isCompleted;
    private bool _isAborted;
    private bool _isAbandoned;

    /// <summary>The subscriber saw the end of the stream, instead of leaving it early (oracle).</summary>
    public bool HasEnded { get; private set; }

    public HashSet<ConsumedMessage> Offered { get; } = []; // oracle

    /// <summary>Returns null when the message is refused: the stream ended before the message was offered.</summary>
    public Task? TryPush(ConsumedMessage message)
    {
        Task pushed;

        using (_lock.Enter())
        {
            if (_isAborted || _isAbandoned || _isCompleted)
                return null;

            Offered.Add(message);

            _pending = message;
            _isPulled = false;
            _pushed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            pushed = _pushed.Task;
            _pull?.TrySetResult();
        }

        return pushed;
    }

    public async Task<ConsumedMessage?> NextAsync()
    {
        while (true)
        {
            Task pull;

            using (_lock.Enter())
            {
                if (_isPulled)
                {
                    _isPulled = false;
                    _pending = null;
                    _pushed!.TrySetResult();
                }

                if (_isAborted)
                {
                    HasEnded = true;
                    throw new StreamAbortedException();
                }

                if (_pending != null)
                {
                    _isPulled = true;
                    onPull(_pending);
                    return _pending;
                }

                if (_isCompleted)
                {
                    HasEnded = true;
                    return null;
                }

                _pull = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                pull = _pull.Task;
            }

            await pull;
        }
    }

    public void Complete()
    {
        using (_lock.Enter())
        {
            _isCompleted = true;
            _pull?.TrySetResult();
        }
    }

    public void Abort()
    {
        using (_lock.Enter())
        {
            _isAborted = true;
            _pushed?.TrySetResult();
            _pull?.TrySetResult();
        }
    }

    public void Abandon()
    {
        using (_lock.Enter())
        {
            _isAbandoned = true;
            _pushed?.TrySetResult();
        }
    }
}

public sealed class InputQueue(Sim sim, int capacity)
{
    private readonly Gate _lock = new(sim, "queue", 4);
    private readonly LinkedList<Message> _items = [];
    private TaskCompletionSource _readable = NewSource();
    private TaskCompletionSource _writable = NewSource();
    private bool _isCompleted;

    public async Task<bool> WriteAsync(Message message)
    {
        while (true)
        {
            Task writable;

            using (_lock.Enter())
            {
                if (_isCompleted)
                    return false;

                if (_items.Count < capacity)
                {
                    _items.AddLast(message);
                    _readable.TrySetResult();
                    return true;
                }

                if (_writable.Task.IsCompleted)
                    _writable = NewSource();

                writable = _writable.Task;
                sim.Cover("backpressure: the write waits");
            }

            await writable;
        }
    }

    public bool TryRead(out Message? message)
    {
        using (_lock.Enter())
        {
            message = _items.First?.Value;

            if (message == null)
                return false;

            _items.RemoveFirst();
            _writable.TrySetResult();
            return true;
        }
    }

    public Task WhenReadable()
    {
        using (_lock.Enter())
        {
            if (_items.Count > 0)
                return Task.CompletedTask;

            if (_readable.Task.IsCompleted)
                _readable = NewSource();

            return _readable.Task;
        }
    }

    // Oracle
    public Message? Find(string id)
    {
        using (_lock.Enter())
            return _items.FirstOrDefault(message => message.Id == id);
    }

    public void Prepend(IEnumerable<Message> messages)
    {
        using (_lock.Enter())
        {
            foreach (Message message in messages.Reverse())
            {
                _items.AddFirst(message);
            }

            _readable.TrySetResult();
        }
    }

    public void Complete()
    {
        using (_lock.Enter())
        {
            _isCompleted = true;
            _writable.TrySetResult();
        }
    }

    private static TaskCompletionSource NewSource() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}

public enum StreamEffect { Complete, Abort, Abandon }

/// <summary>What has to run once the gate is released.</summary>
public sealed class EffectBatch
{
    public List<(ConsumerTransaction Transaction, StreamEffect Effect)> Streams { get; } = [];

    public List<CancellationTokenSource> Tokens { get; } = [];

    public List<Func<Task>> Starts { get; } = [];

    public bool IsEnding { get; set; }

    public bool IsEmpty => Streams.Count == 0 && Tokens.Count == 0 && Starts.Count == 0;

    public void MoveTo(EffectBatch target)
    {
        target.Streams.AddRange(Streams);
        target.Tokens.AddRange(Tokens);
        target.Starts.AddRange(Starts);
        Streams.Clear();
        Tokens.Clear();
        Starts.Clear();
    }
}

/// <summary>The broker's side of an incarnation.</summary>
public interface IBroker
{
    Task CommitAsync(ChannelIncarnation incarnation, ConsumerTransaction transaction);

    void OnPrefixAdvanced(ChannelIncarnation incarnation, string partition, long prefix);

    void OnEnding(ChannelIncarnation incarnation);

    void RequestStop(ChannelIncarnation incarnation);
}

/// <summary>The user code.</summary>
public interface ISubscribers
{
    Task HandleAsync(ConsumedMessage message, CancellationToken token);

    Task HandleBatchAsync(BatchStream stream, CancellationToken token);

    Task OnCommitAsync(ConsumerTransaction transaction);

    PolicyDecision OnFailure(ConsumerTransaction transaction);

    void OnResolved(ConsumerTransaction transaction, Outcome outcome);
}

public sealed class ChannelIncarnation
{
    private enum State { Live, Ending, Dead }

    private readonly Sim _sim;
    private readonly Config _config;
    private readonly IBroker _broker;
    private readonly ISubscribers _subscribers;
    private readonly IdleClock _clock;
    private readonly Gate _gate;
    private readonly SemaphoreSlim _commitGate = new(1);
    private readonly CancellationTokenSource _endingCts = new();
    private readonly TaskCompletionSource _ending = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _dead = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Guarded by the gate
    private readonly Dictionary<string, LinkedList<Delivery>> _ledgers = [];
    private readonly Dictionary<string, long> _lastRead = [];
    private readonly Dictionary<string, long> _prefixes = [];
    private readonly List<ConsumerTransaction> _open = [];
    private readonly Dictionary<string, ConsumerTransaction> _batches = [];
    private readonly Dictionary<(string Partition, string Id), ConsumedMessage> _partials = [];
    private readonly EffectBatch _runnerWork = new();
    private State _state;
    private EndingCause _cause;
    private long _rollbackOrder = long.MaxValue;
    private long _nextReceiveOrder;
    private long _nextOpenOrder;
    private int _trackedTasks;
    private bool _hasLoopExited;
    private bool _isRunnerActive;

    private TaskCompletionSource _wake = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ChannelIncarnation(
        Sim sim,
        Config config,
        IBroker broker,
        ISubscribers subscribers,
        IdleClock clock,
        string channel,
        long generation,
        InputQueue queue)
    {
        _sim = sim;
        _config = config;
        _broker = broker;
        _subscribers = subscribers;
        _clock = clock;
        Queue = queue;
        Channel = channel;
        Generation = generation;
        _gate = new Gate(sim, $"{channel}/{generation}", 3);
    }

    public string Channel { get; }

    public long Generation { get; }

    public InputQueue Queue { get; }

    public Task Dead => _dead.Task;

    public long Epoch { get; set; } // captured by the broker at Ending

    /// <summary>The restart plan has nothing left to do (set by the broker under its lock).</summary>
    public TaskCompletionSource RestartPlanOver { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool HasRequestedStop { get; set; }

    public bool HasLoopExited => _hasLoopExited;

    public int RunningUserCode { get; private set; } // oracle

    public bool IsLive
    {
        get
        {
            using (_gate.Enter())
                return _state == State.Live;
        }
    }

    public EndingCause Cause
    {
        get
        {
            using (_gate.Enter())
                return _cause;
        }
    }

    public void Start() => _sim.Spawn(RunLoopAsync);

    // Gate-free on purpose: the clock posts it while the gate of another incarnation is held
    public void Wake() => Volatile.Read(ref _wake).TrySetResult();

    // Injected bug: the roots' tokens linked to the consumer stop token
    public void CancelLinkedTokens()
    {
        List<CancellationTokenSource> sources;

        using (_gate.Enter())
            sources = [_endingCts, .. _open.Where(transaction => transaction.Cts != null).Select(transaction => transaction.Cts!)];

        sources.ForEach(source => source.Cancel());
    }

    // The seek position of each partition (Kafka) and the unresolved deliveries (MQTT)
    public (Dictionary<string, long> Positions, List<Message> Unresolved) GetRestart()
    {
        using (_gate.Enter())
        {
            if (_state != State.Dead)
                throw _sim.Fail("restart computed before Dead");

            Dictionary<string, long> positions = _lastRead.ToDictionary(
                pair => pair.Key,
                pair => _ledgers[pair.Key].First?.Value.Message.Offset ?? pair.Value + 1);

            List<Message> unresolved =
            [
                .. _ledgers.Values
                    .SelectMany(ledger => ledger)
                    .OrderBy(delivery => delivery.ReceiveOrder)
                    .Select(delivery => delivery.Message)
            ];

            return (positions, unresolved);
        }
    }

    /// <summary>
    ///     Posts an ending cause from a flow that isn't an executor (the lifecycle, the poll thread): never waits, never runs an effect.
    /// </summary>
    public Task PostEnding(EndingCause cause)
    {
        EffectBatch effects = new();

        using (_gate.Enter())
        {
            BeginEnding(cause, long.MaxValue, effects);
            HandToRunner(effects);
        }

        FinishHandOver(effects);
        return Dead;
    }

    // ------------------------------------------------------------------------------------------------------------------ the loop

    private async Task RunLoopAsync()
    {
        try
        {
            while (await ReadNextAsync() is { } delivery)
            {
                try
                {
                    await HandleAsync(delivery);
                }
                finally
                {
                    _clock.Pending(-1);
                }
            }
        }
        catch (Exception exception)
        {
            _sim.Violation($"the loop failed: {exception.GetBaseException()}");
        }

        using (_gate.Enter())
        {
            _hasLoopExited = true;
            TryDie();
        }
    }

    private async Task<Delivery?> ReadNextAsync()
    {
        while (true)
        {
            Task readable;
            Task wake;
            long? wait = null;
            ConsumerTransaction? expired = null;
            List<ConsumedMessage> due = [];

            // The clock is read first: what's still missing from the queue afterwards didn't arrive in time. The delivery thread isn't
            // excluded by the gate, so in the other order a chunk could be queued between an empty queue and an elapsed timeout.
            if (!_config.Bug.HasFlag(Bug.DequeueBeforeClock))
            {
                using (_gate.Enter())
                    due = GetDue();
            }
            else if (IsQueueEmpty())
            {
                using (_gate.Enter())
                    expired = TakeExpired(GetDue());
            }

            using (_gate.Enter())
            {
                if (_state != State.Live)
                {
                    _clock.LoopBusy(Channel); // a channel without a running loop isn't idle
                    return null;
                }

                if (_config.Bug.HasFlag(Bug.ExpireBeforeDequeue))
                    expired = TakeExpired(GetDue());

                if (expired == null && Queue.TryRead(out Message? message))
                {
                    _clock.LoopBusy(Channel);
                    _sim.Log($"{Channel}/{Generation} reads {message}@{message!.Offset}");
                    return Append(message!);
                }

                // The injected bug: a loop woken only to recompute its wait reports itself busy, then idle again
                if (_config.Bug.HasFlag(Bug.RecomputeIsTransition))
                    _clock.LoopBusy(Channel);

                expired ??= TakeExpired(due);

                if (expired == null)
                {
                    // Created before the clock is read, not to miss a transition
                    Volatile.Write(ref _wake, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
                    _clock.LoopIdle(Channel);

                    foreach (ConsumedMessage partial in _partials.Values)
                    {
                        if (_clock.Remaining(partial) is { } remaining)
                            wait = Math.Min(wait ?? long.MaxValue, remaining);
                    }
                }

                readable = Queue.WhenReadable();
                wake = _wake.Task;
            }

            if (expired != null)
            {
                await CarryOutAsync(expired, expired.TryDecide(_config)!);
                continue;
            }

            if (wait is { } timeout)
            {
                SimTimer timer = _sim.Timer(timeout);
                await _sim.WhenAny(readable, wake, _ending.Task, timer.Task);
                timer.Cancel();
            }
            else
            {
                await _sim.WhenAny(readable, wake, _ending.Task);
            }
        }
    }

    private List<ConsumedMessage> GetDue() => [.. _partials.Values.Where(partial => _clock.Remaining(partial) == 0)];

    // The injected bug: the queue is checked before the clock
    private bool IsQueueEmpty()
    {
        bool isEmpty = Queue.WhenReadable() is { IsCompleted: false };
        _sim.Point();
        return isEmpty;
    }

    private ConsumerTransaction? TakeExpired(List<ConsumedMessage> due)
    {
        ConsumedMessage? expired = due.FirstOrDefault(_partials.ContainsValue);

        if (expired == null)
            return null;

        if (_clock.Reading != null && Queue.Find(expired.Id) is { WrittenAt: { } writtenAt } && writtenAt < expired.ExpiresAt)
            _sim.Violation("a message expires although its next chunk arrived in time");

        _clock.LoopBusy(Channel);
        _sim.Cover("a buffered message expires");
        return BreakPartial(expired, "expired");
    }

    private ConsumerTransaction BreakPartial(ConsumedMessage partial, string reason)
    {
        _partials.Remove((partial.Partition, partial.Id));
        _clock.Disarm(partial);
        return NewSkipped(partial, reason);
    }

    private ConsumerTransaction NewSkipped(ConsumedMessage message, string reason)
    {
        _gate.AssertHeld();

        ConsumerTransaction transaction = new($"partial ({reason})", false) { IsIncomplete = true, IsDeciding = true };
        transaction.Members.Add(message);
        Open(transaction);
        return transaction;
    }

    private void Open(ConsumerTransaction transaction)
    {
        transaction.OpenOrder = _nextOpenOrder++;
        _open.Add(transaction);
    }

    private ConsumerTransaction NewOrphan(Delivery delivery)
    {
        ConsumedMessage message = new(delivery.Message.Id, delivery.Message.Partition, delivery.Message.Endpoint);
        message.Deliveries.Add(delivery);
        return NewSkipped(message, "orphan");
    }

    private Delivery Append(Message message)
    {
        _gate.AssertHeld();

        Delivery delivery = new(message, _nextReceiveOrder++);
        string key = LedgerKey(message);

        if (!_ledgers.TryGetValue(key, out LinkedList<Delivery>? ledger))
            _ledgers[key] = ledger = [];

        ledger.AddLast(delivery);
        _lastRead[key] = message.Offset;
        return delivery;
    }

    private string LedgerKey(Message message) => _config.IsKafka ? message.Partition : Channel;

    // The raw stage assembles the chunked messages, then the loop continues with the complete message
    private async Task HandleAsync(Delivery delivery)
    {
        List<ConsumerTransaction> skipped = [];
        ConsumedMessage? complete;

        using (_gate.Enter())
        {
            // Dequeued, then overtaken by the ending: the delivery stays unresolved
            if (_state != State.Live)
                return;

            complete = Assemble(delivery, skipped);
        }

        foreach (ConsumerTransaction transaction in skipped)
        {
            await CarryOutAsync(transaction, transaction.TryDecide(_config)!);
        }

        if (complete == null)
            return;

        if (complete.Endpoint.StartsWith("batch", StringComparison.Ordinal))
            await AddToBatchAsync(complete);
        else
            await ProcessSingleAsync(complete);
    }

    private ConsumedMessage? Assemble(Delivery delivery, List<ConsumerTransaction> skipped)
    {
        Message message = delivery.Message;

        // Kafka: any other message of the partition breaks the open one. MQTT: only a chunk 0 with the same identity.
        ConsumedMessage? open = _config.IsKafka
            ? _partials.Values.FirstOrDefault(partial => partial.Partition == message.Partition)
            : message.IsChunk ? _partials.GetValueOrDefault((message.Partition, message.Id)) : null;

        if (open != null && !(message.Chunk > 0 && open.Id == message.Id))
        {
            skipped.Add(BreakPartial(open, "broken"));
            open = null;
        }

        if (!message.IsChunk)
        {
            ConsumedMessage plain = new(message.Id, message.Partition, message.Endpoint);
            plain.Deliveries.Add(delivery);
            return plain;
        }

        if (message.Chunk == 0)
        {
            open = new ConsumedMessage(message.Id, message.Partition, message.Endpoint);
            open.Deliveries.Add(delivery);
            _partials.Add((message.Partition, message.Id), open);
            _clock.Arm(open, Channel);
            return null;
        }

        if (open == null || message.Chunk < open.LastIndex)
        {
            skipped.Add(NewOrphan(delivery));
            return null;
        }

        if (message.Chunk > open.LastIndex + 1)
        {
            skipped.Add(BreakPartial(open, "gap"));
            skipped.Add(NewOrphan(delivery));
            return null;
        }

        bool isDuplicate = message.Chunk == open.LastIndex;
        open.Deliveries.Add(delivery);
        _clock.DeliveryAdded(open);

        if (isDuplicate)
        {
            _sim.Cover("a duplicate chunk");
            return null;
        }

        if (!message.IsLast)
        {
            _clock.Arm(open, Channel);
            return null;
        }

        _partials.Remove((message.Partition, message.Id));
        _clock.Disarm(open);
        return open;
    }

    private async Task ProcessSingleAsync(ConsumedMessage message)
    {
        ConsumerTransaction transaction = new("single", false);
        transaction.Members.Add(message);

        using (_gate.Enter())
        {
            if (_state != State.Live)
                return;

            Open(transaction);
        }

        Exception? failure = await TryAsync(() => _subscribers.HandleAsync(message, _endingCts.Token));
        Decision? decision;

        using (_gate.Enter())
        {
            transaction.Failure = failure;
            transaction.HaveSubscribersReturned = true;
            decision = Decide(transaction);
        }

        await CarryOutAsync(transaction, decision!);
    }

    private async Task AddToBatchAsync(ConsumedMessage message)
    {
        while (true)
        {
            ConsumerTransaction? batch;
            bool isOpened = false;
            bool isAdded = false;

            using (_gate.Enter())
            {
                if (_state != State.Live)
                    return;

                batch = _batches.GetValueOrDefault(message.Endpoint);

                if (batch is { Outcome: not Outcome.None })
                    batch = null;

                if (batch == null)
                {
                    batch = OpenBatch(message.Endpoint);
                    isOpened = true;
                }

                if (!batch.IsMembershipClosed)
                {
                    batch.Members.Add(message);
                    batch.AddsInFlight++;
                    isAdded = true;
                }
            }

            if (!isAdded)
            {
                _sim.Cover("an add waits for the closed batch");
                await batch.Completed.Task;
                continue;
            }

            // The first message is pushed before the subscriber starts, so only the ending can refuse it
            Task? pushed = batch.Stream!.TryPush(message);

            if (isOpened)
                StartBatch(batch);

            if (pushed == null)
            {
                if (!Withdraw(batch, message))
                    return;

                _sim.Cover("a refused message waits for the next batch");
                await batch.Completed.Task;
                continue;
            }

            await pushed;
            EffectBatch effects = new();

            using (_gate.Enter())
            {
                batch.AddsInFlight--;

                if (batch.Members.Count >= _config.BatchSize)
                    CloseBatch(batch, StreamEffect.Complete, effects);

                StartOutcomeTaskIfDue(batch, effects);
            }

            RunEffects(effects);
            return;
        }
    }

    // Returns false when the incarnation is ending: the message stays unresolved
    private bool Withdraw(ConsumerTransaction batch, ConsumedMessage message)
    {
        EffectBatch effects = new();
        bool isLive;

        using (_gate.Enter())
        {
            if (batch.Outcome == Outcome.None)
                batch.Members.Remove(message);

            batch.AddsInFlight--;
            StartOutcomeTaskIfDue(batch, effects);
            isLive = _state == State.Live;
        }

        RunEffects(effects);
        return isLive;
    }

    private ConsumerTransaction OpenBatch(string endpoint)
    {
        ConsumerTransaction batch = new(endpoint, true) { Cts = new CancellationTokenSource() };

        batch.Stream = new BatchStream(
            _sim,
            member =>
            {
                using (_gate.Enter())
                    member.IsPulled = true;
            });

        batch.MaxWaitTimer = _sim.Timer(_config.BatchMaxWait);
        _batches[endpoint] = batch;
        Open(batch);
        _trackedTasks++; // the subscriber
        _clock.BatchOpened();
        return batch;
    }

    private void StartBatch(ConsumerTransaction batch)
    {
        _sim.Spawn(() => RunSubscriberAsync(batch));
        _sim.Spawn(() => CloseAfterMaxWaitAsync(batch));
    }

    // The timer posts a fact, it never runs an effect
    private async Task CloseAfterMaxWaitAsync(ConsumerTransaction batch)
    {
        await batch.MaxWaitTimer!.Task;
        EffectBatch effects = new();

        using (_gate.Enter())
        {
            if (batch.IsMembershipClosed)
                return;

            _sim.Cover(batch.AddsInFlight > 0 ? "max wait closes a batch with an add in flight" : "max wait closes a batch");
            CloseBatch(batch, StreamEffect.Complete, effects);
            StartOutcomeTaskIfDue(batch, effects);
            HandToRunner(effects);
        }

        FinishHandOver(effects);
    }

    private async Task RunSubscriberAsync(ConsumerTransaction batch)
    {
        Exception? failure = await TryAsync(() => _subscribers.HandleBatchAsync(batch.Stream!, batch.Cts!.Token));
        EffectBatch effects = new();

        using (_gate.Enter())
        {
            batch.Failure = failure;
            batch.HaveSubscribersReturned = true;

            if (!batch.IsMembershipClosed)
                _sim.Cover("the subscriber ends an open batch");

            CloseBatch(batch, StreamEffect.Abandon, effects);

            // Frees a push in flight even if the membership was closed already
            effects.Streams.Add((batch, StreamEffect.Abandon));
            StartOutcomeTaskIfDue(batch, effects);
            HandToRunner(effects);
            _trackedTasks--;
            TryDie();
        }

        FinishHandOver(effects);
    }

    private void CloseBatch(ConsumerTransaction batch, StreamEffect effect, EffectBatch effects)
    {
        _gate.AssertHeld();

        if (batch.IsMembershipClosed)
            return;

        batch.IsMembershipClosed = true;
        batch.MaxWaitTimer!.Cancel();
        _clock.BatchClosed(Channel);
        effects.Streams.Add((batch, effect));
    }

    // ------------------------------------------------------------------------------------------------------------------ decision

    private Decision? Decide(ConsumerTransaction transaction)
    {
        _gate.AssertHeld();

        if (transaction.IsDeciding || transaction.TryDecide(_config) is not { } decision)
            return null;

        transaction.IsDeciding = true;
        transaction.HavePoliciesStarted = decision.RunPolicies;
        return decision;
    }

    private void StartOutcomeTaskIfDue(ConsumerTransaction batch, EffectBatch effects)
    {
        if (Decide(batch) is not { } decision)
            return;

        _trackedTasks++;

        effects.Starts.Add(
            async () =>
            {
                Exception? failure = await TryAsync(() => CarryOutAsync(batch, decision));

                if (failure != null)
                    _sim.Violation($"the outcome task failed: {failure}");

                using (_gate.Enter())
                {
                    _trackedTasks--;
                    TryDie();
                }
            });
    }

    // Run by the executor of the transaction: the loop (single, partial message) or the outcome task (batch)
    private async Task CarryOutAsync(ConsumerTransaction transaction, Decision decision)
    {
        Outcome outcome = decision.RunPolicies ? RunPolicies(transaction) : decision.Outcome;

        if (outcome is Outcome.Committed or Outcome.Skipped)
            outcome = await CommitAsync(transaction, outcome);

        // Requested before the incarnation ends, never awaited
        if (outcome == Outcome.Stopped)
            _broker.RequestStop(this);

        EffectBatch effects = new();

        using (_gate.Enter())
        {
            if (outcome == Outcome.RolledBack)
                BeginEnding(EndingCause.Rollback, transaction.GetOrder(_config.LiteralLaterRule), effects);
            else if (outcome == Outcome.Stopped)
                BeginEnding(EndingCause.Stop, transaction.GetOrder(_config.LiteralLaterRule), effects);

            if (transaction.Outcome != Outcome.None)
                throw _sim.Fail($"{transaction.Name} completed twice");

            transaction.Outcome = outcome;
            _open.Remove(transaction);

            if (transaction.IsBatch)
                _clock.BatchCompleted(Channel);

            TryDie();
        }

        _sim.Log($"{Channel}/{Generation} {transaction.Name} [{string.Join(", ", transaction.Members.Select(member => member.Id))}] -> {outcome}");
        transaction.Completed.TrySetResult();
        RunEffects(effects);
    }

    private async Task<Outcome> CommitAsync(ConsumerTransaction transaction, Outcome outcome)
    {
        List<(string Partition, long Prefix)> advanced = [];
        await _commitGate.WaitAsync();

        try
        {
            Exception? failure = await TryAsync(() => _subscribers.OnCommitAsync(transaction));

            // A partial message never reaches the policies: the failure of its callback is only logged
            if (failure != null && !transaction.HavePoliciesStarted && !transaction.IsIncomplete)
                outcome = OnCommitCallbackFailed(transaction, failure);

            if (outcome is not (Outcome.Committed or Outcome.Skipped))
                return outcome;

            await _broker.CommitAsync(this, transaction);

            using (_gate.Enter())
                Resolve(transaction, advanced);

            _subscribers.OnResolved(transaction, outcome);

            foreach ((string partition, long prefix) in advanced)
            {
                _broker.OnPrefixAdvanced(this, partition, prefix);
            }

            return outcome;
        }
        finally
        {
            _commitGate.Release();
        }
    }

    private Outcome OnCommitCallbackFailed(ConsumerTransaction transaction, Exception failure)
    {
        using (_gate.Enter())
        {
            // No policies on a revoked partition, nor on a later transaction of a rolled back incarnation
            if (transaction.CancelReason == CancelReason.Revoked || transaction.GetOrder(_config.LiteralLaterRule) > _rollbackOrder)
            {
                _sim.Cover("a commit callback failure releases the transaction");
                return Outcome.Released;
            }

            transaction.Failure = failure;
            transaction.HavePoliciesStarted = true;
        }

        _sim.Cover("a commit callback failure runs the policies");
        return RunPolicies(transaction);
    }

    private Outcome RunPolicies(ConsumerTransaction transaction)
    {
        _sim.AssertNoGate("an error policy");

        if (++transaction.PolicyRuns > 1)
            throw _sim.Fail("the error policies ran twice for the same failure");

        return _subscribers.OnFailure(transaction) switch
        {
            PolicyDecision.Retry => Outcome.RolledBack,
            PolicyDecision.Skip => Outcome.Skipped,
            _ => Outcome.Stopped
        };
    }

    private void Resolve(ConsumerTransaction transaction, List<(string Partition, long Prefix)> advanced)
    {
        _gate.AssertHeld();

        List<Delivery> deliveries = [.. transaction.Members.SelectMany(member => member.Deliveries)];

        foreach (Delivery delivery in deliveries)
        {
            if (delivery.IsResolved)
                throw _sim.Fail($"{delivery.Message} resolved twice");

            delivery.IsResolved = true;
            _ledgers[LedgerKey(delivery.Message)].Remove(delivery);
        }

        foreach (IGrouping<string, Delivery> group in deliveries.GroupBy(delivery => LedgerKey(delivery.Message)))
        {
            long prefix = _config.Bug.HasFlag(Bug.CommitWithoutPrefix)
                ? group.Max(delivery => delivery.Message.Offset) + 1
                : _ledgers[group.Key].First?.Value.Message.Offset ?? _lastRead[group.Key] + 1;

            if (prefix <= _prefixes.GetValueOrDefault(group.Key, -1))
                continue;

            _prefixes[group.Key] = prefix;
            advanced.Add((group.Key, prefix));
        }
    }

    // ------------------------------------------------------------------------------------------------------------------ ending

    private void BeginEnding(EndingCause cause, long order, EffectBatch effects)
    {
        _gate.AssertHeld();
        _sim.Log($"{Channel}/{Generation} ending: {cause} from {order}, while {_state}, open [{string.Join("; ", _open.Select(transaction => $"{transaction.Name} {string.Join(",", transaction.Members.Select(member => member.Id))} {(transaction.IsDeciding ? "deciding" : "")}"))}]");

        if (_state == State.Dead)
            return;

        if (_state == State.Live)
        {
            _state = State.Ending;
            effects.IsEnding = true;
            effects.Tokens.Add(_endingCts);

            foreach (ConsumedMessage partial in _partials.Values)
            {
                _sim.Cover("a buffered message is released at ending");
                _clock.Disarm(partial);
            }

            _partials.Clear();
        }
        else
        {
            _sim.Cover($"ending causes merge: {_cause} + {cause}");
        }

        if (cause > _cause && !(_config.Bug.HasFlag(Bug.CauseDoesNotEscalate) && _cause != EndingCause.None))
            _cause = cause;

        if (cause == EndingCause.Rollback)
            _rollbackOrder = Math.Min(_rollbackOrder, order);

        // Already decided, but not applied: a failing commit callback must not reach the policies anymore
        foreach (ConsumerTransaction transaction in _open.Where(transaction => cause == EndingCause.Revocation && transaction is { IsDeciding: true, HavePoliciesStarted: false }))
        {
            transaction.CancelReason = CancelReason.Revoked;
        }

        foreach (ConsumerTransaction transaction in _open.Where(transaction => !transaction.IsDeciding).ToList())
        {
            if (cause == EndingCause.Revocation)
                Cancel(transaction, CancelReason.Revoked, effects);
            else if (cause == EndingCause.Stop)
                Cancel(transaction, CancelReason.Stop, effects);
            else if (transaction.GetOrder(_config.LiteralLaterRule) > order)
                Cancel(transaction, CancelReason.EarlierRollback, effects);
            else if (transaction.IsBatch && transaction.GetOrder(_config.LiteralLaterRule) < order)
                CloseStarved(transaction, effects);
        }
    }

    private void CloseStarved(ConsumerTransaction batch, EffectBatch effects)
    {
        _sim.Cover("an earlier batch is closed as starved");
        CloseBatch(batch, StreamEffect.Complete, effects);
        StartOutcomeTaskIfDue(batch, effects);
    }

    private void Cancel(ConsumerTransaction transaction, CancelReason reason, EffectBatch effects)
    {
        if (reason > transaction.CancelReason && transaction.CancelReason != CancelReason.EarlierRollback)
            transaction.CancelReason = reason;

        // A single transaction uses the ending token, and its executor is the loop
        if (!transaction.IsBatch)
            return;

        CloseBatch(transaction, StreamEffect.Abort, effects);
        effects.Streams.Add((transaction, StreamEffect.Abort));
        effects.Tokens.Add(transaction.Cts!);
        StartOutcomeTaskIfDue(transaction, effects);
    }

    private void TryDie()
    {
        _gate.AssertHeld();

        if (_state != State.Ending || _trackedTasks > 0 || _open.Count > 0)
            return;

        if (!_hasLoopExited && !_config.Bug.HasFlag(Bug.DeadWithoutLoop))
            return;

        _state = State.Dead;
        _sim.Log($"{Channel}/{Generation} dead ({_cause})");
        _dead.TrySetResult();
    }

    // ------------------------------------------------------------------------------------------------------------------ effects

    // For the executors (the loop, the outcome tasks) and the effect runner
    private void RunEffects(EffectBatch effects)
    {
        _sim.AssertNoGate("an effect");
        SignalEnding(effects);

        if (_config.Bug.HasFlag(Bug.CancelBeforeAbort))
            CancelTokens(effects);

        foreach ((ConsumerTransaction transaction, StreamEffect effect) in effects.Streams)
        {
            if (effect == StreamEffect.Complete)
                transaction.Stream!.Complete();
            else if (effect == StreamEffect.Abort)
                transaction.Stream!.Abort();
            else
                transaction.Stream!.Abandon();
        }

        if (!_config.Bug.HasFlag(Bug.CancelBeforeAbort))
            CancelTokens(effects);

        effects.Starts.ForEach(start => _sim.Spawn(start));
    }

    private void SignalEnding(EffectBatch effects)
    {
        if (!effects.IsEnding)
            return;

        _ending.TrySetResult();
        _broker.OnEnding(this); // lock-only
    }

    // Stands for CancelAsync: the registrations run on their own, tracked by Dead and awaited by nothing else
    private void CancelTokens(EffectBatch effects)
    {
        foreach (CancellationTokenSource source in effects.Tokens)
        {
            using (_gate.Enter())
                _trackedTasks++;

            _sim.Spawn(
                () =>
                {
                    source.Cancel();

                    using (_gate.Enter())
                    {
                        _trackedTasks--;
                        TryDie();
                    }
                });
        }
    }

    // For the other flows (timers, continuations, broker threads, the lifecycle): moves the effects to the single effect runner
    private void HandToRunner(EffectBatch effects)
    {
        _gate.AssertHeld();

        if (effects.IsEmpty)
            return;

        effects.MoveTo(_runnerWork);

        if (_isRunnerActive)
        {
            _sim.Cover("the effect runner takes more work");
            return;
        }

        _isRunnerActive = true;
        _trackedTasks++;
        effects.Starts.Add(RunEffectRunnerAsync);
    }

    private void FinishHandOver(EffectBatch effects)
    {
        SignalEnding(effects);
        effects.Starts.ForEach(start => _sim.Spawn(start));
    }

    private Task RunEffectRunnerAsync()
    {
        while (true)
        {
            EffectBatch work = new();

            using (_gate.Enter())
            {
                _runnerWork.MoveTo(work);

                if (work.IsEmpty && !_config.Bug.HasFlag(Bug.EffectRunnerLosesWork))
                {
                    ExitRunner();
                    return Task.CompletedTask;
                }
            }

            if (work.IsEmpty)
            {
                // The injected bug: the flag is reset in a second section, so a post in between is lost
                using (_gate.Enter())
                {
                    ExitRunner();
                    return Task.CompletedTask;
                }
            }

            RunEffects(work);
        }

        void ExitRunner()
        {
            _isRunnerActive = false;
            _trackedTasks--;
            TryDie();
        }
    }

    private async Task<Exception?> TryAsync(Func<Task> action)
    {
        _sim.AssertNoGate("user code");

        RunningUserCode++;

        try
        {
            await action();
            return null;
        }
        catch (ViolationException)
        {
            throw;
        }
        catch (Exception exception)
        {
            return exception;
        }
        finally
        {
            RunningUserCode--;
        }
    }
}
