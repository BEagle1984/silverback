// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MQTTnet.Formatter;
using Shouldly;
using Silverback.Configuration;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker.Mqtt.Mocks;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Configuration.Mqtt;
using Silverback.Tests.Integration.E2E.TestHost;
using Silverback.Tests.Integration.E2E.TestTypes.Logging;
using Xunit;

namespace Silverback.Tests.Integration.E2E.Mqtt;

public class ConnectionTests : MqttTests
{
    public ConnectionTests(ITestOutputHelper testOutputHelper)
        : base(testOutputHelper)
    {
    }

    [Fact]
    public async Task ConnectionLost_ShouldLogReasonEachTime_WhenSessionIsTakenOverRepeatedly()
    {
        LogEventsCollector logEventsCollector = new();

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging(logging => logging.AddProvider(logEventsCollector))
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
            .AddMqttClients(clients => clients
                .ConnectViaTcp("e2e-mqtt-broker")
                .AddClient(client => client
                    .WithClientId(DefaultClientId)
                    .Consume(consumer => consumer.ConsumeFrom(DefaultTopicName))))
            .AddIntegrationSpyAndSubscriber());
        await Helper.WaitUntilConnectedAsync();

        for (int i = 1; i <= 2; i++)
        {
            using MockedMqttClient otherClient = new(
                Host.ServiceProvider.GetRequiredService<IInMemoryMqttBroker>(),
                Host.ServiceProvider.GetRequiredService<IMockedMqttOptions>());
            await otherClient.ConnectAsync(
                new MqttClientOptionsBuilder()
                    .WithClientId(DefaultClientId)
                    .WithTcpServer("e2e-mqtt-broker")
                    .WithProtocolVersion(MqttProtocolVersion.V500)
                    .Build());

            int expectedCount = i;
            await AsyncTestingUtil.WaitAsync(() => logEventsCollector.Count(MqttLogEvents.ConnectionLostReason.EventId) >= expectedCount);

            // The client takes the session back when it reconnects
            await AsyncTestingUtil.WaitAsync(() => logEventsCollector.Count(MqttLogEvents.Reconnected.EventId) >= expectedCount);
        }

        logEventsCollector.Count(MqttLogEvents.ConnectionLostReason.EventId).ShouldBe(2);
        logEventsCollector.Count(MqttLogEvents.ConnectionLostReason.EventId, "Reason: SessionTakenOver").ShouldBe(2);
    }
}
