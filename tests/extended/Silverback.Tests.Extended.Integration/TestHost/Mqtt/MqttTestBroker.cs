// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Silverback.Tests.Extended.Integration.TestHost.Mqtt;

// A broker of the root compose file that the MQTT tests can run against
public sealed class MqttTestBroker
{
    private readonly Func<string, IEnumerable<string>, Task> _waitUntilSubscriptionsPropagated;

    private MqttTestBroker(int port, Func<string, IEnumerable<string>, Task> waitUntilSubscriptionsPropagated)
    {
        Port = port;
        _waitUntilSubscriptionsPropagated = waitUntilSubscriptionsPropagated;
    }

    // The two nodes behind the proxy
    public static MqttTestBroker Cluster { get; } = new(1883, MqttFixture.WaitUntilSubscriptionsPropagatedAsync);

    // The single node storing the persistent sessions on disk. It ignores the acknowledgments that aren't for the oldest unacknowledged
    // delivery, and then stops delivering. An acknowledged subscription is effective at once, without other nodes to reach.
    public static MqttTestBroker DurableSessions { get; } = new(1884, (_, _) => Task.CompletedTask);

    public int Port { get; }

    public Task WaitUntilSubscriptionsPropagatedAsync(string clientId, IEnumerable<string> topicFilters) =>
        _waitUntilSubscriptionsPropagated.Invoke(clientId, topicFilters);
}
