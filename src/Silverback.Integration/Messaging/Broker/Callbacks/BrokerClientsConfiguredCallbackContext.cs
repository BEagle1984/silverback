// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

namespace Silverback.Messaging.Broker.Callbacks;

/// <summary>
///     The context of the <see cref="IBrokerClientsConfiguredCallback" />.
/// </summary>
/// <param name="Clients">
///     The clients that have been configured.
/// </param>
public sealed record BrokerClientsConfiguredCallbackContext(IBrokerClientCollection Clients);
