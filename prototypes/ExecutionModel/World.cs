// PROTOTYPE - throwaway code for silverback-backlog#350, not production code
namespace ExecutionModelPrototype;

public enum ClockRule
{
    AsDecided, // budgets, three pause conditions, wake-ups (Q21, Q24, Q25)
    OneClock, // one clock per consumer, no wake-ups
    OneClockOpenBatches, // the same, also held by the open batches on MQTT
    OneClockFullWindow, // the same, also held while the MQTT in-flight window may be full
    OneClockQuiet, // the same, and every MQTT delivery restarts the timeout of every buffered message
    SingleClock, // OneClock with a bare hold counter, frozen for the partitions paused by the user (the chosen rule)
    SingleClockNoFreeze, // the same, not frozen
    WallTime // the baseline
}

/// <summary>The user code and the ground truth.</summary>
public sealed class Subscribers(Sim sim) : ISubscribers
{
    private readonly HashSet<(string Partition, long Offset)> _resolved = [];
    private readonly Dictionary<string, int> _failuresLeft = [];
    private readonly HashSet<string> _inProgress = [];

    public HashSet<string> SkippedByPolicy { get; } = [];

    public Func<bool> SwallowsAbort { get; set; } = () => false;

    public Func<ConsumedMessage, long> MessageTime { get; set; } = _ => 0;

    public Func<int, long> BatchTime { get; set; } = _ => 0;

    public Func<bool> IgnoresCancellation { get; set; } = () => false;

    public Func<bool> LeavesEarly { get; set; } = () => false;

    public Func<bool> CommitCallbackFails { get; set; } = () => false;

    public Func<PolicyDecision> Policy { get; set; } = () => PolicyDecision.Retry;

    public Dictionary<string, (Outcome Outcome, long At, string Transaction)> Outcomes { get; } = [];

    public void FailOnce(string id) => _failuresLeft[id] = _failuresLeft.GetValueOrDefault(id) + 1;

    public async Task HandleAsync(ConsumedMessage message, CancellationToken token)
    {
        Begin(message);

        try
        {
            await WorkAsync(MessageTime(message), token);
            ThrowIfFailing(message);
        }
        finally
        {
            _inProgress.Remove(message.Id);
        }
    }

    public async Task HandleBatchAsync(BatchStream stream, CancellationToken token)
    {
        List<ConsumedMessage> messages = [];

        try
        {
            await HandleBatchCoreAsync(stream, messages, token);
        }
        catch (StreamAbortedException) when (SwallowsAbort())
        {
            sim.Cover("a subscriber swallows the abort");
        }
        finally
        {
            messages.ForEach(message => _inProgress.Remove(message.Id));
        }
    }

    private void Begin(ConsumedMessage message)
    {
        if (!_inProgress.Add(message.Id))
            sim.Violation($"{message.Id} is processed twice at the same time");
    }

    private async Task HandleBatchCoreAsync(BatchStream stream, List<ConsumedMessage> messages, CancellationToken token)
    {
        while (await stream.NextAsync() is { } message)
        {
            Begin(message);

            if (messages.LastOrDefault(other => other.Partition == message.Partition) is { } last &&
                last.Deliveries[^1].ReceiveOrder > message.Deliveries[^1].ReceiveOrder)
            {
                sim.Violation("a batch got its messages out of order");
            }

            messages.Add(message);
            await WorkAsync(MessageTime(message), token);
            ThrowIfFailing(message);

            if (LeavesEarly())
                return;
        }

        await WorkAsync(BatchTime(messages.Count), token);
    }

    public async Task OnCommitAsync(ConsumerTransaction transaction)
    {
        await sim.Delay(sim.Next(2));

        if (CommitCallbackFails())
            throw new InvalidOperationException("commit callback");
    }

    public PolicyDecision OnFailure(ConsumerTransaction transaction)
    {
        if (transaction.Failure is OperationCanceledException or StreamAbortedException)
            sim.Violation($"the error policies got a cancellation ({transaction.Failure.GetType().Name})");

        if (transaction.CancelReason == CancelReason.Revoked)
            sim.Violation("the error policies run on a revoked partition");

        PolicyDecision decision = Policy();

        if (decision == PolicyDecision.Skip)
            SkippedByPolicy.UnionWith(transaction.Members.Select(member => member.Id));

        return decision;
    }

    public void OnResolved(ConsumerTransaction transaction, Outcome outcome)
    {
        if (outcome == Outcome.Committed && transaction.Stream is { } stream)
        {
            foreach (ConsumedMessage member in transaction.Members.Where(member => !member.IsPulled))
            {
                if (!stream.Offered.Contains(member))
                    sim.Violation("a batch commits a message it refused");
                else if (stream.HasEnded)
                    sim.Violation("a batch commits a message that its subscriber never got, although it didn't leave early");
            }
        }

        foreach (ConsumedMessage member in transaction.Members)
        {
            foreach (Delivery delivery in member.Deliveries)
            {
                _resolved.Add((delivery.Message.Partition, delivery.Message.Offset));
            }

            // An outcome of the complete message wins over the ones of its orphan chunks and its earlier deliveries
            if (!Outcomes.TryGetValue(member.Id, out (Outcome Outcome, long At, string Transaction) known) || known.Transaction.Contains("partial") || !transaction.IsIncomplete)
                Outcomes[member.Id] = (outcome, sim.Now, transaction.Name);
        }
    }

    public void CheckCommit(string partition, long committed, List<Message> log)
    {
        for (long offset = 0; offset < committed; offset++)
        {
            if (!_resolved.Contains((partition, offset)))
                sim.Violation($"LOST: the commit of {partition}@{committed} passes the unresolved {log[(int)offset]}@{offset}");
        }
    }

    private async Task WorkAsync(long time, CancellationToken token)
    {
        if (IgnoresCancellation())
            await sim.Delay(time);
        else
            await sim.Delay(time, token);
    }

    private void ThrowIfFailing(ConsumedMessage message)
    {
        if (_failuresLeft.GetValueOrDefault(message.Id) == 0)
            return;

        _failuresLeft[message.Id]--;
        throw new InvalidOperationException($"{message.Id} fails");
    }
}

public sealed class World
{
    private readonly List<(string Id, string Partition, int Chunks, bool IsComplete, long MaxGap)> _published = [];

    public World(Sim sim, Config config, ClockRule rule)
    {
        Sim = sim;
        Config = config;
        Subscribers = new Subscribers(sim);
        Clock = rule switch
        {
            ClockRule.AsDecided => new BudgetClock(sim, clientWide: !config.IsKafka, config.Timeout),
            ClockRule.OneClock => new HoldClock(sim, config.IsKafka, config.Timeout),
            ClockRule.OneClockOpenBatches => new HoldClock(sim, config.IsKafka, config.Timeout, openBatchesHold: true),
            ClockRule.OneClockFullWindow => new HoldClock(sim, config.IsKafka, config.Timeout, fullWindowHolds: true),
            ClockRule.OneClockQuiet => new HoldClock(sim, config.IsKafka, config.Timeout, deliveriesRestart: true),
            ClockRule.SingleClock => new SingleClock(sim, config.IsKafka, config.Timeout, pauseFreezes: true),
            ClockRule.SingleClockNoFreeze => new SingleClock(sim, config.IsKafka, config.Timeout, pauseFreezes: false),
            _ => new WallClock(sim, config.Timeout)
        };

        if (config.IsKafka)
            Consumer = Kafka = new KafkaModel(sim, config, Subscribers, Clock);
        else
            Consumer = Mqtt = new MqttModel(sim, config, Subscribers, Clock);
    }

    public Sim Sim { get; }

    public Config Config { get; }

    public Subscribers Subscribers { get; }

    public IdleClock Clock { get; }

    public KafkaModel? Kafka { get; }

    public MqttModel? Mqtt { get; }

    public IConsumer Consumer { get; }

    /// <summary>The chunks are published right before the timeout, so a message can expire legitimately.</summary>
    public bool IsNearTimeout { get; set; }

    public long DrainLimit { get; set; } = 300_000;

    /// <summary>Publishes a message, chunk by chunk when it's chunked. The publisher dies after <paramref name="upTo" /> chunks, if set.</summary>
    public async Task PublishAsync(string id, string partition, string endpoint, int chunks = 0, Func<long>? gap = null, int? upTo = null, int? missing = null, int? repeated = null)
    {
        if (chunks == 0)
        {
            Consumer.Publish(new Message(id, partition, endpoint));
            _published.Add((id, partition, 0, true, 0));
            return;
        }

        long maxGap = 0;
        Sim.Log($"publishing {id} ({upTo ?? chunks} of {chunks} chunks)");

        for (int i = 0; i < (upTo ?? chunks); i++)
        {
            if (i > 0)
            {
                long wait = gap?.Invoke() ?? 0;
                maxGap = Math.Max(maxGap, wait);
                await Sim.Delay(wait);
            }

            if (i == missing)
                continue;

            Consumer.Publish(new Message(id, partition, endpoint, i, chunks));

            if (i == repeated)
                Consumer.Publish(new Message(id, partition, endpoint, i, chunks));
        }

        Sim.Log($"published {id}");
        _published.Add((id, partition, chunks, (upTo == null || upTo == chunks) && missing == null, maxGap));
    }

    /// <summary>The oracles: everything drains, and every complete message is processed.</summary>
    public async Task VerifyAsync()
    {
        long limit = Sim.Now + DrainLimit;
        string? pending;

        while ((pending = Consumer.GetPending()) != null)
        {
            if (Sim.Now > limit)
            {
                Sim.Violation($"STUCK: {pending}");
                return;
            }

            await Sim.Delay(500);

            // The user starts the consumer again after an error policy stopped it
            if (Kafka is { IsStarted: false })
                await Kafka.StartConsumerAsync();
        }

        await Sim.Delay(2000); // the last outcomes are recorded right after their commit

        foreach ((string id, _, _, bool isComplete, long maxGap) in _published)
        {
            if (!Subscribers.Outcomes.TryGetValue(id, out (Outcome Outcome, long At, string Transaction) known))
            {
                Sim.Violation($"NEVER RESOLVED: {id}");
                continue;
            }

            (Outcome outcome, _, string transaction) = known;

            if (IsNearTimeout && transaction.Contains("partial"))
                continue;

            if (isComplete && outcome != Outcome.Committed && transaction.Contains("partial"))
                Sim.Violation($"FALSE SKIP: {id} {transaction}, although its publisher was never silent for longer than {(maxGap < Config.Timeout ? "the timeout" : "?")}");
            else if (isComplete && outcome != Outcome.Committed && !Subscribers.SkippedByPolicy.Contains(id))
                Sim.Violation($"a complete message ended as {outcome}");
            else if (!isComplete && outcome != Outcome.Skipped)
                Sim.Violation($"an incomplete message ended as {outcome}");
        }
    }
}
