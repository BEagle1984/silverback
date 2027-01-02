// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using Silverback.Messaging.Broker;

namespace Silverback.Messaging.Configuration;

/// <summary>
///     The options specifying if and when the broker clients have to be automatically connected.
/// </summary>
public class BrokerClientConnectionOptions
{
    /// <summary>
    ///     Gets or sets the <see cref="BrokerClientConnectionMode" />. The default is <see cref="BrokerClientConnectionMode.Startup" />.
    /// </summary>
    public BrokerClientConnectionMode Mode { get; set; } = BrokerClientConnectionMode.Startup;

    /// <summary>
    ///     Gets or sets a value indicating whether a retry must be performed if an exception is thrown when trying to connect. The default
    ///     is <c>false</c>. This setting applies to the connections made via <see cref="IBrokerClientsConnector.ConnectAsync" />, which
    ///     connects the clients at startup or after startup according to <see cref="Mode" /> and can also be called to connect them
    ///     manually, but not to <see cref="IBrokerClient.ConnectAsync" /> or <see cref="IBrokerClientCollection.ConnectAllAsync" />.
    /// </summary>
    /// <remarks>
    ///     The retry doesn't connect a client that was disconnected in the meantime (e.g. with <see cref="IBrokerClient.DisconnectAsync" /> or
    ///     because of a failed message), nor does it start a consumer that was stopped with <see cref="IConsumer.StopAsync" />.
    /// </remarks>
    public bool RetryOnFailure { get; set; }

    /// <summary>
    ///     Gets or sets interval between the connection retries. The default is 5 minutes. This setting applies to the connections made
    ///     via <see cref="IBrokerClientsConnector.ConnectAsync" />, which connects the clients at startup or after startup according to
    ///     <see cref="Mode" /> and can also be called to connect them manually, but not to <see cref="IBrokerClient.ConnectAsync" /> or
    ///     <see cref="IBrokerClientCollection.ConnectAllAsync" />.
    /// </summary>
    public TimeSpan RetryInterval { get; set; } = TimeSpan.FromMinutes(5);
}
