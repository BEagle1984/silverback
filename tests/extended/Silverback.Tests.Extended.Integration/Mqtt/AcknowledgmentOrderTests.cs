// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using MQTTnet.Protocol;
using Shouldly;
using Silverback.Tests.Extended.Integration.TestHost;
using Silverback.Tests.Extended.Integration.TestHost.Mqtt;
using Xunit;

namespace Silverback.Tests.Extended.Integration.Mqtt;

[Collection(MqttCollection.Name)]
[Trait("Type", "Integration")]
[Trait("Dependency", "Docker")]
[Trait("Broker", "MQTT")]
public class AcknowledgmentOrderTests : BrokerHarnessTests<MqttTestHarness>
{
    // Created before the host, so that it records the deliveries before Silverback handles them
    private readonly MqttClientRecorder _recorder;

    [SuppressMessage("Style", "IDE0060:Remove unused parameter", Justification = "Declares the fixture starting the infrastructure, so that xUnit verifies that the collection provides it")]
    [SuppressMessage("ReSharper", "UnusedParameter.Local", Justification = "Declares the fixture starting the infrastructure, so that xUnit verifies that the collection provides it")]
    public AcknowledgmentOrderTests(MqttFixture fixture, ITestOutputHelper output)
        : base(new MqttTestHarness("order", output, MqttTestBroker.DurableSessions))
    {
        _recorder = new MqttClientRecorder(Harness.NativeClient);
    }

    // The broker ignores an acknowledgment sent before the one of an earlier delivery, and delivers the next batch only once the whole
    // previous one is acknowledged, so with a wrong order it stops delivering
    [Theory]
    [InlineData(MqttQualityOfServiceLevel.AtLeastOnce)]
    [InlineData(MqttQualityOfServiceLevel.ExactlyOnce)]
    public async Task Acknowledgments_ShouldKeepClientConsuming_WhenSessionIsDurableAndLaterMessagesAreProcessedFirst(
        MqttQualityOfServiceLevel qualityOfServiceLevel)
    {
        const int heldRoundCount = 10;
        const int messagesCount = 100;
        TaskCompletionSource releaseFirst = new(TaskCreationOptions.RunContinuationsAsynchronously);
        System.Threading.Lock processedLock = new();
        List<int> processed = [];

        Harness.AddClient(client => client
            .RequestPersistentSession(TimeSpan.FromMinutes(5))
            .EnableParallelProcessing(2)
            .LimitBackpressure(heldRoundCount / 2)
            .Consume<ReconnectMessage>(endpoint => endpoint
                .ConsumeFrom(Harness.Prefix)
                .WithQualityOfServiceLevel(qualityOfServiceLevel)
                .DeserializeJson(deserializer => deserializer.IgnoreMessageTypeHeader())));
        Harness.ConfigureSilverback(silverback => silverback.AddDelegateSubscriber<ReconnectMessage>(async Task (message) =>
        {
            if (message.Number == 1)
                await releaseFirst.Task.WaitAsync(Harness.Timeout);

            lock (processedLock)
            {
                processed.Add(message.Number);
            }
        }));
        Harness.OnDispose(() =>
        {
            releaseFirst.TrySetResult();
            Harness.Output.WriteLine(
                $"Processed: {string.Join(", ", GetProcessed())}; acknowledged: {string.Join(", ", GetAcknowledgedNumbers())}");
        });

        await Harness.InitializeAsync();
        await Harness.ConnectAsync();
        TestMqttClient publisher = await Harness.CreateClientAsync("publisher");

        // The messages are published while the consumer is disconnected, so that the broker delivers the next ones in the same batch as the
        // held one. It decides how many, so wait for the first one only.
        await Harness.DisconnectConsumerAsync();
        await PublishAsync(1, heldRoundCount);
        await Harness.ReconnectAsync();

        // The messages are spread round-robin across the parallel channels, so the even ones aren't behind the held one. The channel of the
        // held one has room for all the odd ones, or the next one would block the client.
        await Harness.WaitUntilAsync(() => GetProcessed().Length > 0, "a later message to be processed");
        GetProcessed().ShouldAllBe(number => number % 2 == 0);
        GetAcknowledgedNumbers().ShouldBeEmpty();

        releaseFirst.SetResult();
        await PublishAsync(heldRoundCount + 1, messagesCount);
        await Harness.WaitUntilAsync(() => GetAcknowledgedNumbers().Length == messagesCount, "all the messages to be acknowledged");

        GetProcessed().Order().ShouldBe(Enumerable.Range(1, messagesCount));
        GetAcknowledgedNumbers().ShouldBe(_recorder.GetDeliveries().Select(delivery => GetNumber(delivery.Payload)));
        _recorder.Disconnections.ShouldBe(1);

        await Harness.DisconnectConsumerAsync();
        SessionReplay replay = await Harness.ResumeAndEndSessionAsync(Harness.Prefix);
        replay.IsSessionPresent.ShouldBeTrue();
        replay.Payloads.Select(GetNumber).ShouldBeEmpty();
        Harness.Logs.Errors.ShouldBeEmpty();

        async Task PublishAsync(int from, int to)
        {
            for (int number = from; number <= to; number++)
            {
                await publisher.PublishJsonAsync(Harness.Prefix, new ReconnectMessage { Number = number }, qualityOfServiceLevel);
            }
        }

        int[] GetProcessed()
        {
            lock (processedLock)
            {
                return [.. processed];
            }
        }
    }

    private static int GetNumber(byte[] payload) => JsonSerializer.Deserialize<ReconnectMessage>(payload)!.Number;

    // The numbers of the acknowledged messages, in the order in which their acknowledgments were sent. The packet identifiers can be reused
    // only once acknowledged, so the n-th acknowledgment of an identifier belongs to its n-th delivery.
    private int[] GetAcknowledgedNumbers()
    {
        // Read before the deliveries, which are recorded first
        IReadOnlyList<MqttClientRecorder.Acknowledgment> acknowledgments = _recorder.GetAcknowledgments();
        Dictionary<ushort, Queue<int>> deliveries = _recorder.GetDeliveries()
            .GroupBy(delivery => delivery.PacketIdentifier)
            .ToDictionary(group => group.Key, group => new Queue<int>(group.Select(delivery => GetNumber(delivery.Payload))));

        return [.. acknowledgments.Select(acknowledgment => deliveries[acknowledgment.PacketIdentifier].Dequeue())];
    }
}
