// PROTOTYPE - throwaway code for silverback-backlog#350, not production code
namespace ExecutionModelPrototype;

/// <summary>Randomized workloads (the seed picks the workload and the thread interleaving).</summary>
public static class Scenarios
{
    public static IReadOnlyDictionary<string, Func<Sim, ClockRule, Bug, Task>> All { get; } =
        new Dictionary<string, Func<Sim, ClockRule, Bug, Task>>
        {
            ["kafka-independent"] = (sim, rule, bug) => KafkaAsync(sim, rule, bug, isShared: false, rebalance: false, stop: false),
            ["kafka-independent-rebalance"] = (sim, rule, bug) => KafkaAsync(sim, rule, bug, isShared: false, rebalance: true, stop: false),
            ["kafka-shared"] = (sim, rule, bug) => KafkaAsync(sim, rule, bug, isShared: true, rebalance: false, stop: false),
            ["kafka-shared-rebalance"] = (sim, rule, bug) => KafkaAsync(sim, rule, bug, isShared: true, rebalance: true, stop: false),
            ["kafka-shared-rebalance-stop"] = (sim, rule, bug) => KafkaAsync(sim, rule, bug, isShared: true, rebalance: true, stop: true),
            ["kafka-shared-rebalance-literal"] = (sim, rule, bug) => KafkaAsync(sim, rule, bug, isShared: true, rebalance: true, stop: false, literal: true),
            ["kafka-shared-later-literal"] = (sim, rule, bug) => KafkaAsync(sim, rule, bug, isShared: true, rebalance: false, stop: false, literalLater: true),
            ["kafka-shared-swallow-literal"] = (sim, rule, bug) => KafkaAsync(sim, rule, bug, isShared: true, rebalance: true, stop: false, literalSwallow: true),
            ["kafka-independent-near-timeout"] = (sim, rule, bug) => KafkaAsync(sim, rule, bug, isShared: false, rebalance: false, stop: false, isNearTimeout: true),
            ["kafka-shared-near-timeout"] = (sim, rule, bug) => KafkaAsync(sim, rule, bug, isShared: true, rebalance: false, stop: false, isNearTimeout: true),
            ["kafka-shared-user-pause"] = (sim, rule, bug) => KafkaAsync(sim, rule, bug, isShared: true, rebalance: true, stop: true, pause: true),
            ["mqtt-near-timeout"] = (sim, rule, bug) => MqttAsync(sim, rule, bug, false, isNearTimeout: true),
            ["mqtt"] = (sim, rule, bug) => MqttAsync(sim, rule, bug, false),
            ["mqtt-tight-window"] = (sim, rule, bug) => MqttAsync(sim, rule, bug, false, isWindowTight: true),
            ["mqtt-later-literal"] = (sim, rule, bug) => MqttAsync(sim, rule, bug, true)
        };

    private static async Task KafkaAsync(Sim sim, ClockRule rule, Bug bug, bool isShared, bool rebalance, bool stop, bool literal = false, bool literalLater = false, bool literalSwallow = false, bool isNearTimeout = false, bool pause = false)
    {
        Config config = new()
        {
            SharedChannel = isShared,
            QueueCapacity = 1 + sim.Next(3),
            BatchSize = 1 + sim.Next(4),
            BatchMaxWait = 100 + sim.Next(600),
            Timeout = 1500 + sim.Next(2000),
            RetryDelay = sim.Next(2) * sim.Next(800),
            Bug = bug,
            LiteralEpoch = literal,
            LiteralLaterRule = literalLater,
            LiteralSwallowedAbort = literalSwallow
        };

        World world = new(sim, config, rule);
        SetupSubscribers(sim, world.Subscribers);
        world.IsNearTimeout = isNearTimeout;
        KafkaModel kafka = world.Kafka!;

        if (stop)
            world.Subscribers.Policy = () => sim.Next(3) == 0 ? PolicyDecision.Stop : sim.Next(3) == 0 ? PolicyDecision.Skip : PolicyDecision.Retry;

        string[] partitions = [.. Enumerable.Range(0, 1 + sim.Next(3)).Select(index => $"P{index}")];

        await kafka.StartConsumerAsync();
        kafka.Rebalance(isAssignment: true, partitions);

        Task[] publishers = [.. partitions.Select(partition => sim.Spawn(() => PublishPartitionAsync(world, partition)))];
        Task rebalances = rebalance ? sim.Spawn(() => RebalanceAsync(sim, kafka, partitions)) : Task.CompletedTask;
        Task stops = stop ? sim.Spawn(() => StopAndStartAsync(sim, kafka)) : Task.CompletedTask;

        Task pauses = pause ? sim.Spawn(() => PauseAsync(sim, kafka, partitions, config.Timeout)) : Task.CompletedTask;

        await sim.WhenAll([.. publishers, rebalances, stops, pauses]);
        await world.VerifyAsync();
    }

    private static async Task PublishPartitionAsync(World world, string partition)
    {
        Sim sim = world.Sim;
        int count = 3 + sim.Next(5);
        sim.Log($"publisher {partition}: {count} messages");

        for (int i = 0; i < count; i++)
        {
            string id = $"{partition}-{i}";
            string endpoint = sim.Next(4) switch { 0 => "single", 1 => "batch-b", _ => "batch-a" };

            if (sim.Next(6) == 0)
                world.Subscribers.FailOnce(id);

            int chunks = sim.Next(2) == 0 ? 0 : 2 + sim.Next(3);
            bool dies = chunks > 0 && sim.Next(5) == 0;

            // The chunks of a message are contiguous in their partition, so the publisher waits for the last one
            await PublishChunksAsync(world, id, partition, endpoint, chunks, dies);
            await sim.Delay(sim.Next(3) * sim.Next(300));
        }
    }

    private static Task PublishChunksAsync(World world, string id, string partition, string endpoint, int chunks, bool dies)
    {
        Sim sim = world.Sim;
        int? missing = chunks > 2 && sim.Next(15) == 0 ? 1 + sim.Next(chunks - 2) : null;
        int? repeated = chunks > 0 && sim.Next(8) == 0 ? sim.Next(chunks) : null;
        return world.PublishAsync(id, partition, endpoint, chunks, () => Gap(world), dies ? 1 + sim.Next(chunks - 1) : null, missing, repeated);
    }

    // Mostly in a burst, sometimes just below the timeout (the margin covers the stalls of the consumer's threads)
    private static long Gap(World world) => world.Sim.Next(4) switch
    {
        0 => world.IsNearTimeout ? world.Config.Timeout - world.Sim.Next(20) : world.Config.Timeout - 1000,
        1 => world.Sim.Next(300),
        _ => 0
    };

    private static void SetupSubscribers(Sim sim, Subscribers subscribers)
    {
        sim.MaxStall = sim.Next(2) * 150;
        int swallows = sim.Next(3) == 0 ? 2 : 0;
        bool skips = sim.Next(3) == 0;
        int ignores = sim.Next(3) == 0 ? 4 : 0;
        int leaves = sim.Next(4) == 0 ? 6 : 0;
        int callbackFailures = sim.Next(4) == 0 ? 2 : 0;
        bool isSlow = sim.Next(3) == 0;

        subscribers.MessageTime = _ => sim.Next(3) == 0 ? sim.Next(isSlow ? 1200 : 60) : 0;
        subscribers.BatchTime = _ => sim.Next(2) == 0 ? sim.Next(isSlow ? 4000 : 100) : 0;
        subscribers.SwallowsAbort = () => swallows > 0 && sim.Next(swallows) == 0;
        subscribers.Policy = () => skips && sim.Next(2) == 0 ? PolicyDecision.Skip : PolicyDecision.Retry;
        subscribers.IgnoresCancellation = () => ignores > 0 && sim.Next(ignores) == 0;
        subscribers.LeavesEarly = () => leaves > 0 && sim.Next(leaves) == 0;
        subscribers.CommitCallbackFails = () => callbackFailures > 0 && sim.Next(8) == 0 && callbackFailures-- > 0;
    }

    private static async Task RebalanceAsync(Sim sim, KafkaModel kafka, string[] partitions)
    {
        for (int i = 0; i < 1 + sim.Next(4); i++)
        {
            await sim.Delay(sim.Next(1500));
            string[] revoked = [.. partitions.Where(_ => sim.Next(2) == 0)];

            if (revoked.Length == 0)
                continue;

            kafka.Rebalance(isAssignment: false, revoked);
            await sim.Delay(sim.Next(2) * sim.Next(800));
            kafka.Rebalance(isAssignment: true, revoked);
        }
    }

    private static async Task PauseAsync(Sim sim, KafkaModel kafka, string[] partitions, long timeout)
    {
        for (int i = 0; i < 1 + sim.Next(3); i++)
        {
            await sim.Delay(sim.Next(2000));
            string partition = partitions[sim.Next(partitions.Length)];
            kafka.SetUserPaused(partition, true);
            await sim.Delay(sim.Next((int)timeout * 2));
            kafka.SetUserPaused(partition, false);
        }
    }

    private static async Task StopAndStartAsync(Sim sim, KafkaModel kafka)
    {
        for (int i = 0; i < 1 + sim.Next(2); i++)
        {
            await sim.Delay(sim.Next(2500));
            Task stop = kafka.StopConsumerAsync();

            if (sim.Next(2) == 0)
                await stop;

            await kafka.StartConsumerAsync();
        }
    }

    private static async Task MqttAsync(Sim sim, ClockRule rule, Bug bug, bool literalLater, bool isWindowTight = false, bool isNearTimeout = false)
    {
        int publishersCount = 2 + sim.Next(3);

        Config config = new()
        {
            IsKafka = false,
            Channels = 1 + sim.Next(3),
            QueueCapacity = 1 + sim.Next(3),
            BatchSize = isWindowTight ? 14 + sim.Next(12) : 1 + sim.Next(4),
            BatchMaxWait = 100 + sim.Next(600),
            Timeout = 1500 + sim.Next(2000),
            // Always room for the chunks of all the messages in progress (else only the timeout ends the stall, as documented) and one more
            Window = isWindowTight ? (publishersCount * 6) + 1 + sim.Next(3) : 20,
            RetryDelay = sim.Next(2) * sim.Next(800),
            Bug = bug,
            LiteralLaterRule = literalLater
        };

        World world = new(sim, config, rule);
        SetupSubscribers(sim, world.Subscribers);
        world.IsNearTimeout = isNearTimeout;
        world.Mqtt!.StartConsumer();

        // Publishers interleave on the same topics
        Task[] publishers = [.. Enumerable.Range(0, publishersCount).Select(index => sim.Spawn(() => PublishTopicAsync(world, index, canDie: !isWindowTight)))];
        await sim.WhenAll(publishers);
        await world.VerifyAsync();
    }

    private static async Task PublishTopicAsync(World world, int publisher, bool canDie)
    {
        Sim sim = world.Sim;

        for (int i = 0; i < 3 + sim.Next(4); i++)
        {
            string id = $"{publisher}-{i}";
            string endpoint = sim.Next(4) switch { 0 => "single", 1 => "batch-b", _ => "batch-a" };

            if (sim.Next(6) == 0)
                world.Subscribers.FailOnce(id);

            int chunks = sim.Next(2) == 0 ? 0 : 2 + sim.Next(3);
            bool dies = canDie && chunks > 0 && sim.Next(6) == 0;
            await PublishChunksAsync(world, id, $"T{publisher % 2}", endpoint, chunks, dies);
            await sim.Delay(sim.Next(3) * sim.Next(300));
        }
    }
}
