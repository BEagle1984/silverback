// PROTOTYPE - throwaway code for silverback-backlog#350, not production code
namespace ExecutionModelPrototype;

public sealed class ViolationException(string message) : Exception(message);

/// <summary>
///     Controlled scheduler: one thread runs at a time, the next one is picked at random (seeded) at every gate entry, await and
///     explicit point. Time is virtual. A run is fully determined by its seed, and a state with nothing left to run is a deadlock.
/// </summary>
public sealed class Sim(int seed, bool trace = false, int stepLimit = 60_000) : TaskScheduler
{
    private const long TimerSlack = 3; // a timer due within this many ms can fire while other work is still runnable

    private static readonly System.Collections.Concurrent.ConcurrentBag<Worker> IdleWorkers = [];

    private readonly Random _random = new(seed);
    private readonly bool _prioritized = seed % 2 == 1; // odd seeds: PCT-like priorities, even seeds: uniform
    private readonly List<Fiber> _ready = [];
    private readonly PriorityQueue<SimTimer, (long, long)> _timers = new();
    private readonly SemaphoreSlim _baton = new(0);
    private readonly List<string> _trace = [];

    private readonly HashSet<Fiber> _parked = [];

    private Fiber? _current;
    private bool _isOver;
    private int _driverThreadId;
    private int _steps;
    private long _timerSequence;

    public long Now { get; private set; }

    public int Steps => _steps;

    public IReadOnlyList<string> TraceLines => _trace;

    public List<string> Violations { get; } = [];

    public Dictionary<string, int> Coverage { get; } = [];

    public int HeldGates { get; set; }

    public int HeldLevel { get; set; }

    public int Next(int max) => _random.Next(max);

    /// <summary>A thread can lose the CPU for up to this long (virtual ms) at any switch point. 0 disables the stalls.</summary>
    public int MaxStall { get; set; }

    public void Cover(string point) => Coverage[point] = Coverage.GetValueOrDefault(point) + 1;

    public void Log(string message)
    {
        if (trace)
            _trace.Add($"{Now,7} {message}");
    }

    public void Violation(string message)
    {
        Violations.Add(message);
        Log("!!! " + message);
    }

    public Task Spawn(Func<Task> work) =>
        Task.Factory.StartNew(work, CancellationToken.None, TaskCreationOptions.DenyChildAttach, this).Unwrap();

    public Task Spawn(Action work) => Task.Factory.StartNew(work, CancellationToken.None, TaskCreationOptions.DenyChildAttach, this);

    public SimTimer Timer(long delay)
    {
        SimTimer timer = new(Now + Math.Max(0, delay));
        _timers.Enqueue(timer, (timer.Due, _timerSequence++));
        return timer;
    }

    public async Task Delay(long delay, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        SimTimer timer = Timer(delay);
        await using CancellationTokenRegistration registration = token.Register(timer.Cancel);
        await timer.Task;
        token.ThrowIfCancellationRequested();
    }

    public ViolationException Fail(string message)
    {
        Violation(message);
        return new ViolationException(message);
    }

    // Task.WhenAny and Task.WhenAll complete on the thread pool when their tasks run the continuations asynchronously
    public Task WhenAny(params Task[] tasks)
    {
        TaskCompletionSource source = new(TaskCreationOptions.RunContinuationsAsynchronously);

        foreach (Task task in tasks)
        {
            task.ContinueWith(_ => source.TrySetResult(), this);
        }

        return source.Task;
    }

    public Task WhenAll(IEnumerable<Task> tasks)
    {
        List<Task> all = [.. tasks];
        return Spawn(
            async () =>
            {
                foreach (Task task in all)
                {
                    await task;
                }
            });
    }

    // A possible thread switch
    public void Point()
    {
        if (_current is not { } fiber || HeldGates > 0 || _isOver)
            return;

        _steps++;

        if (MaxStall > 0 && _random.Next(250) == 0)
        {
            Cover("a thread stalls");
            Block(Timer(1 + _random.Next(MaxStall)).Task);
            return;
        }

        if (_prioritized)
        {
            if (_random.Next(40) == 0)
                fiber.Priority = -_random.NextDouble();

            if (_ready.All(other => other.Priority <= fiber.Priority))
                return;
        }
        else if (_random.Next(_ready.Count + 1) == 0)
        {
            return;
        }

        _ready.Add(fiber);
        Park(fiber);
    }

    // Blocks the current thread synchronously, as the Kafka poll thread does
    public void Block(Task task)
    {
        AssertNoGate("a synchronous wait");

        if (_isOver)
            throw new OperationCanceledException("the run is over");

        if (task.IsCompleted)
            return;

        Fiber fiber = _current!;
        Spawn(async () =>
        {
            await task.ContinueWith(_ => { }, this);
            _ready.Add(fiber);
        });
        Park(fiber);
    }

    public void AssertNoGate(string what)
    {
        if (HeldGates > 0)
            throw Fail($"{what} under a gate");
    }

    public string? Run(Func<Task> main)
    {
        string? error = RunCore(main);

        // Unwinds the threads still parked (e.g. the poll thread), or they would leak
        _isOver = true;

        while (_parked.Count > 0)
        {
            Resume(_parked.First());
        }

        return error;
    }

    private string? RunCore(Func<Task> main)
    {
        _driverThreadId = Environment.CurrentManagedThreadId;
        Task mainTask = Spawn(main);

        while (!mainTask.IsCompleted)
        {
            if (Violations.Count > 0)
                return Violations[0];

            if (_steps++ > stepLimit)
                return "LIVELOCK (step limit)";

            while (_timers.TryPeek(out SimTimer? canceled, out _) && canceled.Task.IsCompleted)
            {
                _timers.Dequeue();
            }

            bool fireEarly = _timers.TryPeek(out SimTimer? next, out _) && next.Due - Now <= TimerSlack && _random.Next(12) == 0;

            if (_ready.Count == 0 || fireEarly)
            {
                if (!FireNextTimer() && _ready.Count == 0)
                    return "DEADLOCK (nothing left to run)";

                continue;
            }

            Resume(Pick());
        }

        return Violations.FirstOrDefault() ?? mainTask.Exception?.GetBaseException().ToString();
    }

    protected override void QueueTask(Task task)
    {
        if (_isOver)
            return;

        if (_current == null && Environment.CurrentManagedThreadId != _driverThreadId)
            Environment.FailFast("work queued from outside the controlled scheduler: the run isn't deterministic");

        _ready.Add(new Fiber { Work = () => TryExecuteTask(task), Priority = _random.NextDouble() });
    }

    protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => false;

    protected override IEnumerable<Task> GetScheduledTasks() => [];

    private bool FireNextTimer()
    {
        while (_timers.TryDequeue(out SimTimer? timer, out _))
        {
            if (timer.Task.IsCompleted)
                continue;

            Now = Math.Max(Now, timer.Due);
            timer.Fire();
            return true;
        }

        return false;
    }

    private Fiber Pick()
    {
        int index = 0;

        if (_prioritized)
        {
            for (int i = 1; i < _ready.Count; i++)
            {
                if (_ready[i].Priority > _ready[index].Priority)
                    index = i;
            }
        }
        else
        {
            index = _random.Next(_ready.Count);
        }

        Fiber fiber = _ready[index];
        _ready.RemoveAt(index);
        return fiber;
    }

    private void Resume(Fiber fiber)
    {
        _current = fiber;

        if (fiber.Worker == null)
        {
            fiber.Worker = IdleWorkers.TryTake(out Worker? worker) ? worker : new Worker();
            fiber.Worker.Start(() =>
            {
                fiber.Work!();
                Worker own = fiber.Worker!;
                fiber.Worker = null;
                return () =>
                {
                    IdleWorkers.Add(own);
                    _baton.Release();
                };
            });
        }
        else
        {
            fiber.Resume.Release();
        }

        _baton.Wait();
        _current = null;
    }

    private void Park(Fiber fiber)
    {
        _parked.Add(fiber);
        _baton.Release();
        fiber.Resume.Wait();
        _parked.Remove(fiber);

        if (_isOver)
            throw new OperationCanceledException("the run is over");
    }

    private sealed class Fiber
    {
        public Func<bool>? Work { get; init; }

        public double Priority { get; set; }

        public Worker? Worker { get; set; }

        public SemaphoreSlim Resume { get; } = new(0);
    }

    private sealed class Worker
    {
        private readonly SemaphoreSlim _go = new(0);
        private Func<Action>? _work;

        public Worker()
        {
            new Thread(Loop, 2 * 1024 * 1024) { IsBackground = true }.Start();
        }

        public void Start(Func<Action> work)
        {
            _work = work;
            _go.Release();
        }

        private void Loop()
        {
            while (true)
            {
                _go.Wait();
                _work!()();
            }
        }
    }
}

public sealed class SimTimer(long due)
{
    private readonly TaskCompletionSource _source = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public long Due { get; } = due;

    public Task Task => _source.Task;

    public void Fire() => _source.TrySetResult();

    public void Cancel() => _source.TrySetResult();
}

/// <summary>
///     A short lock. Entering it is a possible thread switch, waiting inside it is a violation, and the levels enforce the lock order.
/// </summary>
public sealed class Gate(Sim sim, string name, int level)
{
    private bool _held;

    public Scope Enter()
    {
        sim.Point();

        if (_held)
            throw sim.Fail($"gate '{name}' entered twice");

        if (sim.HeldLevel >= level)
            throw sim.Fail($"lock order: '{name}' (level {level}) entered while holding level {sim.HeldLevel}");

        Scope scope = new(this, sim.HeldLevel);
        _held = true;
        sim.HeldGates++;
        sim.HeldLevel = level;
        return scope;
    }

    public void AssertHeld()
    {
        if (!_held)
            throw sim.Fail($"state of '{name}' touched outside its gate");
    }

    public readonly struct Scope(Gate gate, int previousLevel) : IDisposable
    {
        public void Dispose()
        {
            gate._held = false;
            gate.Release(previousLevel);
        }
    }

    private void Release(int previousLevel)
    {
        sim.HeldGates--;
        sim.HeldLevel = previousLevel;
        sim.Point(); // the state can change right after the gate is released
    }
}
