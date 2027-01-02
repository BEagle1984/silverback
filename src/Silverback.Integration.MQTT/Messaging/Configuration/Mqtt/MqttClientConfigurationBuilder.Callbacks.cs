// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Silverback.Messaging.Broker.Callbacks;

namespace Silverback.Messaging.Configuration.Mqtt;

/// <content>
///     Adds the methods to register the callbacks of the client.
/// </content>
public partial class MqttClientConfigurationBuilder
{
    private readonly BrokerCallbackCollection<IMqttClientCallback> _callbacks = new();

    /// <summary>
    ///     Adds a callback for the events of this client.
    /// </summary>
    /// <remarks>
    ///     The handler is resolved in a new scope for each event. If the type isn't registered in the <see cref="IServiceCollection" />, a
    ///     new instance is created each time, and it isn't disposed. The broker-wide callbacks are invoked first.
    /// </remarks>
    /// <typeparam name="THandler">
    ///     The type of the handler, which implements one or more of the callback interfaces (e.g. <see cref="IMqttClientConnectedCallback" />).
    /// </typeparam>
    /// <returns>
    ///     The <see cref="MqttClientConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientConfigurationBuilder AddCallback<THandler>()
        where THandler : class, IMqttClientCallback
    {
        _callbacks.Add<THandler>();
        return this;
    }

    /// <summary>
    ///     Adds a callback for the events of this client.
    /// </summary>
    /// <param name="handlerFactory">
    ///     The factory that returns the handler. It's invoked in a new scope for each event, including the ones that the handler doesn't
    ///     handle. The handler isn't disposed, unless it's resolved from the <see cref="IServiceProvider" /> of the scope.
    /// </param>
    /// <returns>
    ///     The <see cref="MqttClientConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientConfigurationBuilder AddCallback(Func<IServiceProvider, IMqttClientCallback> handlerFactory)
    {
        _callbacks.Add(handlerFactory);
        return this;
    }

    /// <summary>
    ///     Adds a callback for the events of this client.
    /// </summary>
    /// <param name="handler">
    ///     The handler.
    /// </param>
    /// <returns>
    ///     The <see cref="MqttClientConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientConfigurationBuilder AddCallback(IMqttClientCallback handler)
    {
        _callbacks.Add(handler);
        return this;
    }

    /// <summary>
    ///     Adds a handler invoked when the client is connected to the broker.
    /// </summary>
    /// <param name="handler">
    ///     The handler. See <see cref="IMqttClientConnectedCallback.OnClientConnectedAsync" />.
    /// </param>
    /// <returns>
    ///     The <see cref="MqttClientConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientConfigurationBuilder OnConnected(Func<MqttClientConnectedCallbackContext, Task> handler) =>
        AddCallback(MqttClientDelegateCallbacks.Connected(handler));

    /// <summary>
    ///     Adds a handler invoked when the client is disconnecting from the broker.
    /// </summary>
    /// <param name="handler">
    ///     The handler. See <see cref="IMqttClientDisconnectingCallback.OnClientDisconnectingAsync" />.
    /// </param>
    /// <returns>
    ///     The <see cref="MqttClientConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientConfigurationBuilder OnDisconnecting(Func<MqttClientDisconnectingCallbackContext, Task> handler) =>
        AddCallback(MqttClientDelegateCallbacks.Disconnecting(handler));
}
