// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using Silverback.Messaging.Configuration.Mqtt;

namespace Silverback.Messaging.Broker.Callbacks;

/// <summary>
///     Describes the MQTT client that raised an event.
/// </summary>
/// <param name="Name">
///     The client name.
/// </param>
/// <param name="Configuration">
///     The client configuration.
/// </param>
public sealed record MqttClientInfo(string Name, MqttClientConfiguration Configuration);
