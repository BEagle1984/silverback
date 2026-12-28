// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

namespace Silverback.Messaging.Broker;

/// <summary>
///     One message as the broker transmits it: a Kafka record or an MQTT publish. Each chunk is its own broker message.
/// </summary>
internal sealed class BrokerMessage
{
    public BrokerMessage(IBrokerMessageIdentifier identifier)
    {
        Identifier = identifier;
    }

    public IBrokerMessageIdentifier Identifier { get; }
}
