// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Collections.Concurrent;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Messaging.Configuration;
using Silverback.Tests.Integration.E2E.TestTypes.Messages;
using Xunit;

namespace Silverback.Tests.Integration.E2E.Mqtt;

public partial class BrokerClientCallbacksTests
{
    [Fact]
    public async Task ClientCallbacks_ShouldBeInvokedForOwnClientAfterBrokerWideOnes()
    {
        ConcurrentQueue<(string Handler, string Client)> invocations = [];

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedMqtt()
                .AddMqtt(mqtt => mqtt
                    .OnConnected(context => RecordAsync("broker-wide connected", context.Client))
                    .OnDisconnecting(context => RecordAsync("broker-wide disconnecting", context.Client))))
            .AddMqttClients(clients => clients
                .ConnectViaTcp("e2e-mqtt-broker")
                .AddClient("client1", client => client
                    .WithClientId("id1")
                    .OnConnected(context => RecordAsync("client1 connected", context.Client))
                    .OnDisconnecting(context => RecordAsync("client1 disconnecting", context.Client))
                    .Produce<TestEventOne>(endpoint => endpoint.ProduceTo(DefaultTopicName)))
                .AddClient("client2", client => client
                    .WithClientId("id2")
                    .OnConnected(context => RecordAsync("client2 connected", context.Client))
                    .OnDisconnecting(context => RecordAsync("client2 disconnecting", context.Client))
                    .Consume<TestEventOne>(endpoint => endpoint.ConsumeFrom(DefaultTopicName)))));

        await AsyncTestingUtil.WaitAsync(() => invocations.Count == 4);

        foreach (IBrokerClient client in Host.ServiceProvider.GetRequiredService<IBrokerClientCollection>())
        {
            await client.DisconnectAsync();
        }

        GetHandlers("client1/id1").ShouldBe(
        [
            "broker-wide connected",
            "client1 connected",
            "broker-wide disconnecting",
            "client1 disconnecting"
        ]);
        GetHandlers("client2/id2").ShouldBe(
        [
            "broker-wide connected",
            "client2 connected",
            "broker-wide disconnecting",
            "client2 disconnecting"
        ]);

        Task RecordAsync(string handler, MqttClientInfo client)
        {
            invocations.Enqueue((handler, $"{client.Name}/{client.Configuration.ClientId}"));
            return Task.CompletedTask;
        }

        string[] GetHandlers(string client) =>
            [.. invocations.Where(invocation => invocation.Client == client).Select(invocation => invocation.Handler)];
    }
}
