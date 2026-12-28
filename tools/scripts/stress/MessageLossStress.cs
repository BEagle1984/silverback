// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

// A randomized stress test of the consumer lifecycle, run by tools/scripts/stress-compare.ps1 in a copy of the sources, never compiled
// with the solution. Each round consumes a few messages on the mocked Kafka or MQTT broker while two random plans call the lifecycle
// methods concurrently (start, stop, reconnect, disconnect, connection loss), then recovers as an application would and checks that
// every message was processed. The round's seed decides everything random, so the same seeds run the same scenarios on two versions.
// Only the members that the current major and the next one share are used, so that the same file compiles on both release lines.
#pragma warning disable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MQTTnet;
using Silverback.Configuration;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Mqtt;
using Silverback.Messaging.Broker.Mqtt.Mocks;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Configuration.Mqtt;
using Silverback.Messaging.Publishing;
using Silverback.Testing;
using Silverback.Tests.Integration.E2E.TestTypes.Messages;
using Xunit;

namespace Silverback.Tests.Integration.E2E;

public class MessageLossStress
{
    private const int MessagesCount = 30;

    private static readonly string[] Modes = ["single", "batch", "batchswallow"];

    [Fact]
    public async Task Run()
    {
        bool isKafka = Environment.GetEnvironmentVariable("SILVERBACK_STRESS_BROKER") != "mqtt";
        int rounds = GetSetting("SILVERBACK_STRESS_ROUNDS", 400);
        int firstSeed = GetSetting("SILVERBACK_STRESS_SEED", 0);
        int parallelism = GetSetting("SILVERBACK_STRESS_PARALLELISM", 24);
        string outputPath = Environment.GetEnvironmentVariable("SILVERBACK_STRESS_OUTPUT")
                            ?? throw new InvalidOperationException("SILVERBACK_STRESS_OUTPUT isn't set.");

        ConcurrentQueue<string> details = new();
        Stopwatch stopwatch = Stopwatch.StartNew();

        await Parallel.ForEachAsync(
            Enumerable.Range(firstSeed, rounds),
            new ParallelOptions { MaxDegreeOfParallelism = parallelism },
            async (seed, _) =>
            {
                List<string> log = [];
                string result;

                try
                {
                    result = await RunRoundAsync(isKafka, seed, log).WaitAsync(TimeSpan.FromSeconds(120));
                }
                catch (Exception exception)
                {
                    result = "ERROR " + exception.GetType().Name + " " + exception.Message.Split('\n')[0].Trim();
                }

                details.Enqueue($"seed {seed}: {result} :: {string.Join(" ", log)}");
            });

        // The header, then one line per round
        File.WriteAllText(
            outputPath,
            $"{(isKafka ? "kafka" : "mqtt")} rounds {rounds} from seed {firstSeed} in {stopwatch.Elapsed.TotalSeconds:0}s\n" +
            string.Join("\n", details.OrderBy(line => int.Parse(line.Split(' ', ':')[1], CultureInfo.InvariantCulture))) + "\n");
    }

    private static int GetSetting(string name, int defaultValue) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out int value) ? value : defaultValue;

    private static async Task<string> RunRoundAsync(bool isKafka, int seed, List<string> log)
    {
        Random random = new(seed);
        string mode = Modes[random.Next(Modes.Length)];
        bool retry = random.Next(2) == 0;
        bool multiplePartitions = isKafka && random.Next(2) == 0;
        log.Add(mode + (retry ? "+retry" : "") + (multiplePartitions ? "+3partitions" : ""));

        HashSet<int> failingIds = [.. Enumerable.Range(0, MessagesCount).Where(_ => random.Next(8) == 0)];
        ConcurrentDictionary<int, int> attempts = new();
        ConcurrentDictionary<int, int> processed = new();
        int delaySeed = random.Next();
        RecordingMqttClientFactory? mqttClientFactory = null;

        async Task HandleAsync(int id)
        {
            int delay = (int)((id * 7919L + delaySeed) % 11);

            if (delay < 4)
                await Task.Delay(delay);

            if (failingIds.Contains(id) && attempts.AddOrUpdate(id, 1, (_, count) => count + 1) == 1)
                throw new InvalidOperationException("Processing failed.");
        }

        async Task HandleSingleAsync(TestEventOne message)
        {
            int id = int.Parse(message.ContentEventOne!, CultureInfo.InvariantCulture);
            await HandleAsync(id);
            processed.AddOrUpdate(id, 1, (_, count) => count + 1);
        }

        async Task HandleBatchAsync(IAsyncEnumerable<TestEventOne> batch, CancellationToken cancellationToken)
        {
            List<int> ids = [];

            try
            {
                await foreach (TestEventOne message in batch.WithCancellation(cancellationToken))
                {
                    int id = int.Parse(message.ContentEventOne!, CultureInfo.InvariantCulture);
                    await HandleAsync(id);
                    ids.Add(id);
                }
            }
            catch (OperationCanceledException) when (mode == "batchswallow")
            {
                return;
            }

            foreach (int id in ids)
            {
                processed.AddOrUpdate(id, 1, (_, count) => count + 1);
            }
        }

        using IHost host = new HostBuilder().ConfigureServices(services =>
        {
            SilverbackBuilder builder = services.AddLogging().AddSilverback();

            if (isKafka)
            {
                builder
                    .WithConnectionToMessageBroker(options => options
                        .AddMockedKafka(mock => mock.WithDefaultPartitionsCount(multiplePartitions ? 3 : 1)))
                    .AddKafkaClients(clients => clients
                        .WithBootstrapServers("PLAINTEXT://e2e")
                        .AddProducer(producer => producer.Produce<TestEventOne>(endpoint => endpoint.ProduceTo("topic")))
                        .AddConsumer(consumer => consumer
                            .WithGroupId("group")
                            .CommitOffsetEach(1)
                            .AutoResetOffsetToEarliest()
                            .Consume<TestEventOne>(endpoint =>
                            {
                                endpoint.ConsumeFrom("topic");

                                if (mode != "single")
                                    endpoint.EnableBatchProcessing(4, TimeSpan.FromSeconds(0.04));

                                if (retry)
                                    endpoint.OnError(policy => policy.Retry(1));
                            })));
            }
            else
            {
                builder
                    .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
                    .AddMqttClients(clients => clients
                        .ConnectViaTcp("e2e-mqtt-broker")
                        .AddClient(client => client
                            .WithClientId("consumer")
                            .RequestPersistentSession()
                            .Consume<TestEventOne>(endpoint =>
                            {
                                endpoint.ConsumeFrom("topic").WithAtLeastOnceQoS();

                                if (mode != "single")
                                    endpoint.EnableBatchProcessing(4, TimeSpan.FromSeconds(0.04));

                                if (retry)
                                    endpoint.OnError(policy => policy.Retry(1));
                            }))
                        .AddClient(client => client
                            .WithClientId("producer")
                            .Produce<TestEventOne>(endpoint => endpoint.ProduceTo("topic").WithAtLeastOnceQoS())));

                // Keeps the mocked clients, to make them lose the connection
                services.AddSingleton<IMqttNetClientFactory>(serviceProvider => mqttClientFactory = new RecordingMqttClientFactory(
                    serviceProvider.GetRequiredService<IInMemoryMqttBroker>(),
                    serviceProvider.GetRequiredService<IMockedMqttOptions>()));
            }

            if (mode == "single")
                builder.AddDelegateSubscriber<TestEventOne>(HandleSingleAsync);
            else
                builder.AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>, CancellationToken>(HandleBatchAsync);
        }).Build();

        await host.StartAsync();

        IConsumer consumer = host.Services.GetRequiredService<IConsumerCollection>().Single();

        if (isKafka)
            await host.Services.GetRequiredService<IKafkaTestingHelper>().WaitUntilConnectedAsync(TimeSpan.FromSeconds(20));
        else
            await host.Services.GetRequiredService<IMqttTestingHelper>().WaitUntilConnectedAsync(TimeSpan.FromSeconds(20));

        Task producing = Task.Run(async () =>
        {
            using IServiceScope scope = host.Services.CreateScope();
            IPublisher publisher = scope.ServiceProvider.GetRequiredService<IPublisher>();

            for (int i = 0; i < MessagesCount; i++)
            {
                await publisher.PublishAsync(new TestEventOne { ContentEventOne = i.ToString(CultureInfo.InvariantCulture) });

                if (i % 3 == 0)
                    await Task.Delay(2);
            }
        });

        SortedSet<string> violations = [];

        async Task RunOperationAsync(string name, Func<ValueTask> action, int timeoutSeconds = 15)
        {
            try
            {
                await Task.Run(async () => await action()).WaitAsync(TimeSpan.FromSeconds(timeoutSeconds));
            }
            catch (TimeoutException)
            {
                lock (violations)
                {
                    violations.Add("HANG " + name);
                }
            }
            catch (Exception exception) when (exception.ToString().Contains("not connected", StringComparison.OrdinalIgnoreCase))
            {
                // Expected when the client is disconnected concurrently
            }
        }

        // Kafka has no connection loss to simulate: it draws a stop and start instead, so that the same seed draws the same plans
        string[] operations =
        [
            "start", "stop", "stopnowait", "stopstart", "trigger", "connect", "disconnect", "reconnect", isKafka ? "stopstart" : "lose"
        ];
        List<List<(string Name, int Delay)>> plans = [];

        for (int planIndex = 0; planIndex < 2; planIndex++)
        {
            List<(string Name, int Delay)> plan = [];

            int stepsCount = random.Next(2, 6);

            for (int i = 0; i < stepsCount; i++)
            {
                plan.Add((operations[random.Next(operations.Length)], random.Next(0, 25)));
            }

            plans.Add(plan);
            log.Add("[" + string.Join(",", plan.Select(step => step.Name + step.Delay)) + "]");
        }

        await Task.WhenAll(plans.Select(plan => Task.Run(async () =>
        {
            foreach ((string name, int delay) in plan)
            {
                await Task.Delay(delay);
                await RunOperationAsync(name, async () =>
                {
                    switch (name)
                    {
                        case "start":
                            await consumer.StartAsync();
                            break;
                        case "stop":
                            await consumer.StopAsync();
                            break;
                        case "stopnowait":
                            await consumer.StopAsync(false);
                            break;
                        case "stopstart":
                            await consumer.StopAsync(false);
                            await consumer.StartAsync();
                            break;
                        case "trigger":
                            await consumer.TriggerReconnectAsync();
                            break;
                        case "connect":
                            await consumer.Client.ConnectAsync();
                            break;
                        case "disconnect":
                            await consumer.Client.DisconnectAsync();
                            break;
                        case "reconnect":
                            await consumer.Client.ReconnectAsync();
                            break;
                        case "lose":
                            await LoseConnectionAsync(mqttClientFactory!);
                            break;
                    }
                });
            }
        })));

        await RunOperationAsync("produce", async () => await producing, 30);

        // Recover as an application would: whatever the state, restart the consumer until everything is processed
        bool allProcessed = false;

        for (int recovery = 0; recovery < 12 && !allProcessed && violations.Count == 0; recovery++)
        {
            int processedBefore = processed.Count;

            for (int i = 0; i < 100 && processed.Count < MessagesCount; i++)
            {
                await Task.Delay(10);

                // Stop waiting when nothing was processed in the last 300 ms
                if (i % 30 == 29)
                {
                    if (processed.Count == processedBefore)
                        break;

                    processedBefore = processed.Count;
                }
            }

            allProcessed = processed.Count >= MessagesCount;

            if (allProcessed)
                break;

            if (recovery % 3 == 2 || consumer.Client.Status != ClientStatus.Initialized)
            {
                await RunOperationAsync("final disconnect", () => consumer.Client.DisconnectAsync());

                for (int i = 0; i < 200 && consumer.Client.Status != ClientStatus.Disconnected; i++)
                {
                    await Task.Delay(5);
                }

                await RunOperationAsync("final connect", () => consumer.Client.ConnectAsync());
            }
            else
            {
                await RunOperationAsync("final stop", () => consumer.StopAsync());
                await RunOperationAsync("final start", () => consumer.StartAsync());
            }
        }

        if (!allProcessed && violations.Count == 0)
        {
            log.Add("missing " + string.Join(",", Enumerable.Range(0, MessagesCount).Where(id => !processed.ContainsKey(id))));
            violations.Add("LOST or stuck");
        }

        await RunOperationAsync("host stop", async () => await host.StopAsync(), 20);

        return violations.Count == 0 ? "ok" : string.Join("|", violations);
    }

    // Disconnects the consumer's client on the broker side, like a lost connection: the client notices it and reconnects
    private static async ValueTask LoseConnectionAsync(RecordingMqttClientFactory factory)
    {
        MockedMqttClient? client = factory.Clients.LastOrDefault(client => client.Options?.ClientId == "consumer");

        if (client is { IsConnected: true })
            await client.DisconnectAsync(new MqttClientDisconnectOptions());
    }

    private sealed class RecordingMqttClientFactory : IMqttNetClientFactory
    {
        private readonly IInMemoryMqttBroker _broker;

        private readonly IMockedMqttOptions _options;

        public RecordingMqttClientFactory(IInMemoryMqttBroker broker, IMockedMqttOptions options)
        {
            _broker = broker;
            _options = options;
        }

        public ConcurrentQueue<MockedMqttClient> Clients { get; } = new();

        public IMqttClient CreateClient()
        {
            MockedMqttClient client = new(_broker, _options);
            Clients.Enqueue(client);
            return client;
        }
    }
}
