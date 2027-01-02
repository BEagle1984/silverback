// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Threading;

namespace Silverback.Messaging.Broker.Callbacks;

/// <summary>
///     The context of the <see cref="IBrokerClientsConnectedCallback" />.
/// </summary>
/// <param name="Clients">
///     The clients that have been connected.
/// </param>
/// <param name="CancellationToken">
///     The <see cref="System.Threading.CancellationToken" /> that is canceled when the application is stopping. The shutdown still waits for
///     the callback to complete, since it can be producing, so the callback must pass the token on to whatever it waits for.
/// </param>
public sealed record BrokerClientsConnectedCallbackContext(IBrokerClientCollection Clients, CancellationToken CancellationToken);
