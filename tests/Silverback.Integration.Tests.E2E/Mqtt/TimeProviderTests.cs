// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Publishing;
using Silverback.Tests.Integration.E2E.TestHost;
using Silverback.Tests.Integration.E2E.TestTypes.Messages;
using Xunit;

namespace Silverback.Tests.Integration.E2E.Mqtt;

public class TimeProviderTests : MqttTests
{
    public TimeProviderTests(ITestOutputHelper testOutputHelper)
        : base(testOutputHelper)
    {
    }

    [Fact]
    public async Task TimeProvider_ShouldNotPreventProducingAndConsuming_WhenClockIsFrozen()
    {
        await Host.ConfigureServicesAndRunAsync(services => services
            .AddSingleton<TimeProvider>(new FakeTimeProvider())
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
            .AddMqttClients(clients => clients
                .ConnectViaTcp("e2e-mqtt-broker")
                .AddClient(client => client
                    .WithClientId(DefaultClientId)
                    .Produce<IIntegrationEvent>(endpoint => endpoint.ProduceTo(DefaultTopicName))
                    .Consume(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddIntegrationSpyAndSubscriber());

        IPublisher publisher = Host.ServiceProvider.GetRequiredService<IPublisher>();
        await publisher.PublishEventAsync(new TestEventOne());
        await Helper.WaitUntilAllMessagesAreConsumedAsync();
        Helper.Spy.InboundEnvelopes.Count.ShouldBe(1);

        // The message published right after connecting waits for the connection
        IBrokerClient client = Helper.GetConsumerForEndpoint(DefaultTopicName).Client;
        await client.DisconnectAsync();
        await client.ConnectAsync();
        await publisher.PublishEventAsync(new TestEventOne()).WaitAsync(TimeSpan.FromSeconds(10));
        await client.DisconnectAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        Helper.GetMessages(DefaultTopicName).Count.ShouldBe(2);
    }
}
