// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Threading.Tasks;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Networks;

namespace Silverback.Tests.Extended.Benchmarks.VersionComparison.Scenarios.Common;

/// <summary>
///     Starts the real brokers in Docker containers, on a network of their own, and runs the benchmark process in a container on the
///     same network.
/// </summary>
/// <remarks>
///     The benchmark process doesn't connect from the host, since the port forwarding of Docker Desktop adds about 40 ms to every round
///     trip (e.g. to every awaited message), which would hide everything else. The broker images have the same tags as in the
///     repository's <c>docker-compose.yaml</c> (update both together), but each broker is a single node, without the replication and the
///     state of the shared Compose services.
/// </remarks>
internal static class RealBrokersEnvironment
{
    /// <summary>
    ///     The path of the artifacts folder in the container of the benchmark process.
    /// </summary>
    public const string ContainerArtifactsPath = "/artifacts";

    private const string KafkaImage = "apache/kafka-native:4.3.2";

    private const string KafkaHost = "kafka";

    private const int KafkaPort = 9092;

    private const string MqttImage = "emqx/emqx:5.8.8";

    private const string MqttHost = "emqx";

    private const int MqttPort = 1883;

    // The image of the extended tests, which is usually cached already
    private const string BenchmarkImage = "mcr.microsoft.com/dotnet/sdk:10.0";

    private const string ContainerApplicationPath = "/app";

    /// <summary>
    ///     Gets the endpoint of the broker, as reachable from the container of the benchmark process.
    /// </summary>
    /// <param name="broker">
    ///     The broker.
    /// </param>
    /// <returns>
    ///     The endpoint of the broker.
    /// </returns>
    public static DnsEndPoint GetEndpoint(BrokerType broker) => broker switch
    {
        BrokerType.Kafka => new DnsEndPoint(KafkaHost, KafkaPort),
        BrokerType.Mqtt => new DnsEndPoint(MqttHost, MqttPort),
        _ => throw new ArgumentOutOfRangeException(nameof(broker), broker, "The scenario doesn't connect to a broker.")
    };

    /// <summary>
    ///     Starts the brokers and runs the entry assembly with the specified arguments in a container on their network, forwarding its
    ///     output to the console.
    /// </summary>
    /// <param name="args">
    ///     The command line arguments of the benchmark process, which writes its results to <see cref="ContainerArtifactsPath" />.
    /// </param>
    /// <param name="artifactsPath">
    ///     The artifacts folder on the host, which is mounted as <see cref="ContainerArtifactsPath" />.
    /// </param>
    /// <returns>
    ///     The exit code of the benchmark process.
    /// </returns>
    public static async Task<long> RunAsync(IEnumerable<string> args, string artifactsPath)
    {
        string entryAssemblyPath = VersionComparisonRunner.EntryAssemblyPath;
        string artifactsFullPath = Path.GetFullPath(artifactsPath);
        Directory.CreateDirectory(artifactsFullPath);

        await using INetwork network = new NetworkBuilder().Build();
        await network.CreateAsync();

        await using IContainer kafka = BuildKafka(network);
        await using IContainer mqtt = BuildMqtt(network);
        await Task.WhenAll(kafka.StartAsync(), mqtt.StartAsync());

        await using IContainer benchmark = new ContainerBuilder(BenchmarkImage)
            .WithNetwork(network)
            .WithBindMount(Path.GetDirectoryName(entryAssemblyPath)!, ContainerApplicationPath, AccessMode.ReadOnly)
            .WithBindMount(artifactsFullPath, ContainerArtifactsPath)
            .WithEntrypoint("dotnet")
            .WithCommand([$"{ContainerApplicationPath}/{Path.GetFileName(entryAssemblyPath)}", .. args])
            .WithOutputConsumer(Consume.RedirectStdoutAndStderrToConsole())
            .Build();
        await benchmark.StartAsync();

        return await benchmark.GetExitCodeAsync();
    }

    private static IContainer BuildKafka(INetwork network) =>
        new ContainerBuilder(KafkaImage)
            .WithNetwork(network)
            .WithNetworkAliases(KafkaHost)
            .WithEnvironment("CLUSTER_ID", "e5c01dc4-72a6-499c-ba33-397e57cf48de")
            .WithEnvironment("KAFKA_NODE_ID", "1")
            .WithEnvironment("KAFKA_PROCESS_ROLES", "broker,controller")
            .WithEnvironment("KAFKA_LISTENERS", $"PLAINTEXT://:{KafkaPort},CONTROLLER://:9093")
            .WithEnvironment("KAFKA_ADVERTISED_LISTENERS", $"PLAINTEXT://{KafkaHost}:{KafkaPort}")
            .WithEnvironment("KAFKA_LISTENER_SECURITY_PROTOCOL_MAP", "CONTROLLER:PLAINTEXT,PLAINTEXT:PLAINTEXT")
            .WithEnvironment("KAFKA_CONTROLLER_LISTENER_NAMES", "CONTROLLER")
            .WithEnvironment("KAFKA_INTER_BROKER_LISTENER_NAME", "PLAINTEXT")
            .WithEnvironment("KAFKA_CONTROLLER_QUORUM_VOTERS", "1@localhost:9093")
            .WithEnvironment("KAFKA_OFFSETS_TOPIC_REPLICATION_FACTOR", "1")
            .WithEnvironment("KAFKA_TRANSACTION_STATE_LOG_REPLICATION_FACTOR", "1")
            .WithEnvironment("KAFKA_TRANSACTION_STATE_LOG_MIN_ISR", "1")
            .WithEnvironment("KAFKA_GROUP_INITIAL_REBALANCE_DELAY_MS", "0")

            // The files of a deleted topic are removed right away, during the cleanup of its host, rather than a minute later, during
            // another measurement
            .WithEnvironment("KAFKA_LOG_SEGMENT_DELETE_DELAY_MS", "0")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Kafka Server started"))
            .Build();

    private static IContainer BuildMqtt(INetwork network) =>
        new ContainerBuilder(MqttImage)
            .WithNetwork(network)
            .WithNetworkAliases(MqttHost)

            // By default, EMQX queues up to 1000 messages per client beyond its in-flight window and drops the older ones, and shuts down
            // the session of a client whose queue grows beyond 32 MB, while the consume scenario produces all its messages before the
            // consumer starts
            .WithEnvironment("EMQX_MQTT__MAX_MQUEUE_LEN", "infinity")
            .WithEnvironment("EMQX_FORCE_SHUTDOWN__ENABLE", "false")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("is running now"))
            .Build();
}
