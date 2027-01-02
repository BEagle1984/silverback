// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

namespace Silverback.Messaging.Broker.Callbacks;

/// <summary>
///     The context of the <see cref="IMqttClientDisconnectingCallback" />.
/// </summary>
/// <param name="Client">
///     The related client.
/// </param>
public sealed record MqttClientDisconnectingCallbackContext(MqttClientInfo Client);
