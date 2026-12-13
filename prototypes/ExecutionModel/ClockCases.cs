// PROTOTYPE - throwaway code for silverback-backlog#350, not production code
namespace ExecutionModelPrototype;

/// <summary>
///     The clock rules side by side, with realistic settings: a timeout of 2 minutes, a max wait time of 5 seconds. X is a chunked message of
///     two chunks: alive (its second chunk is published, always within the timeout) or dead (its publisher died after the first one).
/// </summary>
public static class ClockCases
{
    private const long Second = 1000;
    private const long Minute = 60 * Second;
    private const int Seeds = 12;

    private static readonly Config Kafka = new() { Timeout = 2 * Minute, BatchMaxWait = 5 * Second, BatchSize = 100, QueueCapacity = 2 };
    private static readonly Config Mqtt = Kafka with { IsKafka = false, Channels = 2, Window = 20 };

    private static readonly (string Name, bool IsAlive, Config Config, Func<World, Task> Run)[] All =
    [
        ("Kafka: another partition blocks the poll thread for 5 min (full queue)", true, Kafka, async world =>
        {
            world.Subscribers.MessageTime = message => message.Partition == "P0" ? 100 * Second : 0;
            await StartKafkaAsync(world);
            await world.PublishAsync("X", "P1", "batch", 2, upTo: 1);
            await world.Sim.Delay(Second);

            for (int i = 0; i < 6; i++)
            {
                await world.PublishAsync($"slow{i}", "P0", "single");
            }

            await world.Sim.Delay(30 * Second);
            world.Consumer.Publish(new Message("X", "P1", "batch", 1, 2));
        }),
        ("Kafka: a revoked callback waits 5 min for a subscriber", true, Kafka, async world =>
        {
            world.Subscribers.IgnoresCancellation = () => true;
            world.Subscribers.MessageTime = message => message.Partition == "P0" ? 5 * Minute : 0;
            await StartKafkaAsync(world);
            await world.PublishAsync("X", "P1", "batch", 2, upTo: 1);
            await world.PublishAsync("slow", "P0", "single");
            await world.Sim.Delay(Second);
            world.Kafka!.Rebalance(false, "P0");
            await world.Sim.Delay(30 * Second);
            world.Consumer.Publish(new Message("X", "P1", "batch", 1, 2));
        }),
        ("Kafka, shared channel: the next chunk is queued behind a 5 min message", true, Kafka with { SharedChannel = true, QueueCapacity = 10 }, async world =>
        {
            world.Subscribers.MessageTime = message => message.Partition == "P0" ? 5 * Minute : 0;
            await StartKafkaAsync(world);
            await world.PublishAsync("X", "P1", "batch", 2, upTo: 1);
            await world.Sim.Delay(Second);
            await world.PublishAsync("slow", "P0", "single");
            await world.Sim.Delay(30 * Second);
            world.Consumer.Publish(new Message("X", "P1", "batch", 1, 2));
        }),
        ("Kafka, shared channel: a batch is processed for 10 min", false, Kafka with { SharedChannel = true }, async world =>
        {
            world.Subscribers.BatchTime = _ => 10 * Minute;
            await StartKafkaAsync(world);
            await world.PublishAsync("a", "P0", "batch");
            await world.PublishAsync("X", "P1", "batch", 2, upTo: 1);
        }),
        ("Kafka: quiet consumer", false, Kafka, async world =>
        {
            await StartKafkaAsync(world);
            await world.PublishAsync("X", "P1", "batch", 2, upTo: 1);
        }),
        ("MQTT: a closed batch fills the window for 5 min", true, Mqtt with { BatchSize = 19 }, async world =>
        {
            world.Subscribers.BatchTime = _ => 5 * Minute;
            world.Mqtt!.StartConsumer();
            await world.PublishAsync("X", "T1", "single", 2, upTo: 1);
            await PublishManyAsync(world, 38, 0);
            world.Consumer.Publish(new Message("X", "T1", "single", 1, 2));
        }),
        ("MQTT: backlog of 900, batches too large for the window", true, Mqtt with { Channels = 1 }, async world =>
        {
            await world.PublishAsync("X", "T1", "batch", 2, upTo: 1);
            await PublishManyAsync(world, 900, 0);
            world.Consumer.Publish(new Message("X", "T1", "batch", 1, 2));
            world.Mqtt!.StartConsumer();
        }),
        ("MQTT: quiet client", false, Mqtt, async world =>
        {
            world.Mqtt!.StartConsumer();
            await world.PublishAsync("X", "T1", "batch", 2, upTo: 1);
        }),
        ("MQTT: 1 message/s, no batch", false, Mqtt, async world =>
        {
            world.Subscribers.MessageTime = _ => 20;
            world.Mqtt!.StartConsumer();
            await world.PublishAsync("X", "T1", "single", 2, upTo: 1);
            await PublishManyAsync(world, 3600, Second, "single");
        }),
        ("MQTT: 1 message/s in batches closed by the max wait time", false, Mqtt with { Channels = 1 }, async world =>
        {
            world.Subscribers.BatchTime = _ => 100;
            world.Mqtt!.StartConsumer();
            await world.PublishAsync("X", "T1", "batch", 2, upTo: 1);
            await PublishManyAsync(world, 3600, Second);
        }),
        ("MQTT: constant backlog, batches too large for the window", false, Mqtt with { Channels = 1 }, async world =>
        {
            world.Subscribers.BatchTime = _ => 100;
            world.Mqtt!.StartConsumer();
            await world.PublishAsync("X", "T1", "batch", 2, upTo: 1);
            await PublishManyAsync(world, 15000, 0);
        }),
        ("Kafka, static assignment: the brokers are unreachable for 3 min", true, Kafka, async world =>
        {
            await StartKafkaAsync(world);
            await world.PublishAsync("X", "P1", "batch", 2, upTo: 1);
            await world.Sim.Delay(Second);
            world.Kafka!.IsUnreachable = true;
            world.Consumer.Publish(new Message("X", "P1", "batch", 1, 2));
            await world.Sim.Delay(3 * Minute);
            world.Kafka!.IsUnreachable = false;
            await world.PublishAsync("next", "P0", "single");
        }),
        ("Kafka: the user pauses the partition for 5 min, idle consumer", true, Kafka, async world =>
        {
            await StartKafkaAsync(world);
            await world.PublishAsync("X", "P1", "batch", 2, upTo: 1);
            await world.Sim.Delay(Second);
            await PauseAsync(world);
        }),
        ("Kafka: a batch subscriber pauses its partition for 5 min", true, Kafka, async world =>
        {
            world.Subscribers.BatchTime = _ => 5 * Minute;
            await StartKafkaAsync(world);
            await world.PublishAsync("a", "P1", "batch");
            await world.PublishAsync("X", "P1", "batch", 2, upTo: 1);
            await world.Sim.Delay(6 * Second);
            await PauseAsync(world);
        }),
        ("Kafka, shared channel: a subscriber pauses another partition for 5 min", true, Kafka with { SharedChannel = true }, async world =>
        {
            world.Subscribers.MessageTime = message => message.Partition == "P0" ? 5 * Minute : 0;
            await StartKafkaAsync(world);
            await world.PublishAsync("X", "P1", "batch", 2, upTo: 1);
            await world.PublishAsync("slow", "P0", "single");
            await world.Sim.Delay(Second);
            await PauseAsync(world);
        }),
        ("MQTT: backlog of 15,000, window of 20, round trip of 200 ms", true, Mqtt with { RoundTrip = 200 }, async world =>
        {
            await world.PublishAsync("X", "T1", "single", 2, upTo: 1);
            await PublishManyAsync(world, 15000, 0, "single");
            world.Consumer.Publish(new Message("X", "T1", "single", 1, 2));
            world.Mqtt!.StartConsumer();
        }),
        ("MQTT: 1 message/s, its chunk was delivered twice", false, Mqtt, async world =>
        {
            world.Mqtt!.StartConsumer();
            world.Consumer.Publish(new Message("X", "T1", "single", 0, 3));
            world.Consumer.Publish(new Message("X", "T1", "single", 1, 3));
            world.Consumer.Publish(new Message("X", "T1", "single", 1, 3));
            await PublishManyAsync(world, 3600, Second, "single");
        }),
        ("MQTT: a message fails every 60 s on another channel", false, Mqtt with { RetryDelay = Minute }, async world =>
        {
            for (int i = 0; i < 1000; i++)
            {
                world.Subscribers.FailOnce("poison");
            }

            world.Mqtt!.StartConsumer();
            await world.PublishAsync("X", "T1", "single", 2, upTo: 1);
            await world.PublishAsync("first", "T0", "single"); // the plain messages alternate, X goes to channel 0
            await world.PublishAsync("poison", "T0", "single");
        })
    ];

    public static void Print()
    {
        Console.WriteLine($"{"",-82}{string.Concat(Enum.GetNames<ClockRule>().Select(name => $"{name,-23}"))}");

        foreach ((string name, bool isAlive, Config config, Func<World, Task> run) in All)
        {
            Console.Write($"{(isAlive ? "ALIVE" : "DEAD ")} {name,-76}");

            foreach (ClockRule rule in Enum.GetValues<ClockRule>())
            {
                Console.Write($"{Evaluate(isAlive, config, rule, run),-23}");
            }

            Console.WriteLine();
        }
    }

    private static string Evaluate(bool isAlive, Config config, ClockRule rule, Func<World, Task> run)
    {
        List<(bool IsSkipped, long At, string? Error)> results =
            [.. Enumerable.Range(0, Seeds).AsParallel().Select(seed => RunOne(config, rule, run, seed))];

        if (results.FirstOrDefault(result => result.Error != null).Error is { } error)
            return error[..Math.Min(22, error.Length)];

        long worst = results.Max(result => result.At);

        if (isAlive)
        {
            int skipped = results.Count(result => result.IsSkipped);
            int unresolved = results.Count(result => result.At == long.MaxValue);

            if (unresolved > 0)
                return $"UNRESOLVED ({unresolved}/{Seeds})";

            return skipped == 0 ? "delivered" : $"LOST ({skipped}/{Seeds})";
        }

        return worst == long.MaxValue ? "held for over 1 h" : $"expires after {worst / (double)Minute:0.0} min";
    }

    private static (bool IsSkipped, long At, string? Error) RunOne(Config config, ClockRule rule, Func<World, Task> run, int seed)
    {
        Sim sim = new(seed, stepLimit: 5_000_000);
        World world = new(sim, config, rule);

        string? error = sim.Run(
            async () =>
            {
                Task publisher = sim.Spawn(() => run(world));

                while (!world.Subscribers.Outcomes.ContainsKey("X") && sim.Now < 61 * Minute)
                {
                    await sim.Delay(Second);
                }
            });

        return world.Subscribers.Outcomes.TryGetValue("X", out (Outcome Outcome, long At, string Transaction) outcome)
            ? (outcome.Outcome == Outcome.Skipped, outcome.At, error)
            : (false, long.MaxValue, error);
    }

    private static async Task PauseAsync(World world)
    {
        world.Kafka!.SetUserPaused("P1", true);
        world.Consumer.Publish(new Message("X", "P1", "batch", 1, 2));
        await world.Sim.Delay(5 * Minute);
        world.Kafka.SetUserPaused("P1", false);
    }

    private static async Task StartKafkaAsync(World world)
    {
        await world.Kafka!.StartConsumerAsync();
        world.Kafka.Rebalance(true, "P0", "P1");
    }

    private static async Task PublishManyAsync(World world, int count, long interval, string endpoint = "batch")
    {
        for (int i = 0; i < count; i++)
        {
            world.Consumer.Publish(new Message($"m{i}", "T0", endpoint));

            if (interval > 0)
                await world.Sim.Delay(interval);
        }
    }
}
