// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Silverback.Messaging.Broker.Callbacks;

namespace Silverback.Messaging.Configuration;

/// <summary>
///     Configures the options that apply to all MQTT clients.
/// </summary>
public sealed class MqttOptionsBuilder
{
    private readonly BrokerCallbackCollection<IMqttClientCallback> _callbacks;

    internal MqttOptionsBuilder(IServiceCollection services)
    {
        _callbacks = services.GetOrAddBrokerCallbacks<IMqttClientCallback>();
    }

    /// <summary>
    ///     Adds a callback for the events of every MQTT client.
    /// </summary>
    /// <remarks>
    ///     The handler is resolved in a new scope for each event. If the type isn't registered in the <see cref="IServiceCollection" />, a
    ///     new instance is created each time, and it isn't disposed. The callbacks registered here are invoked before
    ///     the ones of the single client.
    /// </remarks>
    /// <typeparam name="THandler">
    ///     The type of the handler, which implements one or more of the callback interfaces (e.g. <see cref="IMqttClientConnectedCallback" />).
    /// </typeparam>
    /// <returns>
    ///     The <see cref="MqttOptionsBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttOptionsBuilder AddCallback<THandler>()
        where THandler : class, IMqttClientCallback
    {
        _callbacks.Add<THandler>();
        return this;
    }

    /// <summary>
    ///     Adds a callback for the events of every MQTT client.
    /// </summary>
    /// <param name="handlerFactory">
    ///     The factory that returns the handler. It's invoked in a new scope for each event, including the ones that the handler doesn't
    ///     handle. The handler isn't disposed, unless it's resolved from the <see cref="IServiceProvider" /> of the scope.
    /// </param>
    /// <returns>
    ///     The <see cref="MqttOptionsBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttOptionsBuilder AddCallback(Func<IServiceProvider, IMqttClientCallback> handlerFactory)
    {
        _callbacks.Add(handlerFactory);
        return this;
    }

    /// <summary>
    ///     Adds a callback for the events of every MQTT client.
    /// </summary>
    /// <param name="handler">
    ///     The handler.
    /// </param>
    /// <returns>
    ///     The <see cref="MqttOptionsBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttOptionsBuilder AddCallback(IMqttClientCallback handler)
    {
        _callbacks.Add(handler);
        return this;
    }

    /// <summary>
    ///     Adds a handler invoked when a client is connected to the broker.
    /// </summary>
    /// <param name="handler">
    ///     The handler. See <see cref="IMqttClientConnectedCallback.OnClientConnectedAsync" />.
    /// </param>
    /// <returns>
    ///     The <see cref="MqttOptionsBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttOptionsBuilder OnConnected(Func<MqttClientConnectedCallbackContext, Task> handler) =>
        AddCallback(MqttClientDelegateCallbacks.Connected(handler));

    /// <summary>
    ///     Adds a handler invoked when a client is disconnecting from the broker.
    /// </summary>
    /// <param name="handler">
    ///     The handler. See <see cref="IMqttClientDisconnectingCallback.OnClientDisconnectingAsync" />.
    /// </param>
    /// <returns>
    ///     The <see cref="MqttOptionsBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttOptionsBuilder OnDisconnecting(Func<MqttClientDisconnectingCallbackContext, Task> handler) =>
        AddCallback(MqttClientDelegateCallbacks.Disconnecting(handler));
}
