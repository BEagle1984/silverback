// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Silverback.Configuration;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Configuration;
using Silverback.Testing;
using Silverback.Tests.Integration.E2E.TestHost;
using Silverback.Tests.Integration.E2E.TestTypes.Messages;
using Xunit;

namespace Silverback.Tests.Integration.E2E.Mqtt;

[Trait("Type", "E2E")]
[Trait("Broker", "MQTT")]
public class LifecycleCallsTests : LifecycleCallsTestsBase
{
    private const string DefaultTopicName = "e2e/default";

    public LifecycleCallsTests(ITestOutputHelper testOutputHelper)
        : base(testOutputHelper)
    {
    }

    private IMqttTestingHelper Helper => field ??= Host.ServiceProvider.GetRequiredService<IMqttTestingHelper>();

    protected override void AddBroker(
        SilverbackBuilder builder,
        int channelsCount,
        SubscriberType subscriberType,
        Action<IErrorPolicyBuilder> configureErrorPolicy) =>
        builder
            .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
            .AddMqttClients(clients => clients
                .ConnectViaTcp("e2e-mqtt-broker")
                .AddClient(client => client
                    .WithClientId("e2e-client")
                    .RequestPersistentSession()
                    .EnableParallelProcessing(channelsCount)
                    .Consume<TestEventOne>(endpoint => ConfigureEndpoint(
                        endpoint.ConsumeFrom(DefaultTopicName).WithAtLeastOnceQoS(),
                        subscriberType,
                        configureErrorPolicy))));

    // The messages are distributed to the channels in turn
    protected override async Task ProduceAsync(string content, int channel = 0)
    {
        IProducer producer = Helper.GetProducer(producer => producer
            .ConnectViaTcp("e2e-mqtt-broker")
            .Produce<TestEventOne>(endpoint => endpoint.ProduceTo(DefaultTopicName).WithAtLeastOnceQoS()));

        await producer.ProduceAsync(new TestEventOne { ContentEventOne = content });
    }
}
