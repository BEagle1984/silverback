// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Util;

namespace Silverback.Configuration;

/// <content>
///     Adds the AddCallback methods, and the shortcuts for the single events, to the <see cref="SilverbackBuilder" />.
/// </content>
public static partial class SilverbackBuilderIntegrationExtensions
{
    /// <summary>
    ///     Adds a callback for the events that concern all broker clients together, such as their configuration or connection.
    /// </summary>
    /// <remarks>
    ///     The handler is resolved in a new scope for each event. If the type isn't registered in the <see cref="IServiceCollection" />, a
    ///     new instance is created each time, and it isn't disposed.
    /// </remarks>
    /// <typeparam name="THandler">
    ///     The type of the handler, which implements one or more of the global callback interfaces (e.g.
    ///     <see cref="IBrokerClientsConnectedCallback" />).
    /// </typeparam>
    /// <param name="builder">
    ///     The <see cref="SilverbackBuilder" />.
    /// </param>
    /// <returns>
    ///     The <see cref="SilverbackBuilder" /> so that additional calls can be chained.
    /// </returns>
    public static SilverbackBuilder AddCallback<THandler>(this SilverbackBuilder builder)
        where THandler : class, IBrokerClientsCallback
    {
        Check.NotNull(builder).Services.GetOrAddBrokerCallbacks<IBrokerClientsCallback>().Add<THandler>();
        return builder;
    }

    /// <summary>
    ///     Adds a callback for the events that concern all broker clients together, such as their configuration or connection.
    /// </summary>
    /// <param name="builder">
    ///     The <see cref="SilverbackBuilder" />.
    /// </param>
    /// <param name="handlerFactory">
    ///     The factory that returns the handler. It's invoked in a new scope for each event, including the ones that the handler doesn't
    ///     handle. The handler isn't disposed, unless it's resolved from the <see cref="IServiceProvider" /> of the scope.
    /// </param>
    /// <returns>
    ///     The <see cref="SilverbackBuilder" /> so that additional calls can be chained.
    /// </returns>
    public static SilverbackBuilder AddCallback(
        this SilverbackBuilder builder,
        Func<IServiceProvider, IBrokerClientsCallback> handlerFactory)
    {
        Check.NotNull(builder).Services.GetOrAddBrokerCallbacks<IBrokerClientsCallback>().Add(handlerFactory);
        return builder;
    }

    /// <summary>
    ///     Adds a callback for the events that concern all broker clients together, such as their configuration or connection.
    /// </summary>
    /// <param name="builder">
    ///     The <see cref="SilverbackBuilder" />.
    /// </param>
    /// <param name="handler">
    ///     The handler.
    /// </param>
    /// <returns>
    ///     The <see cref="SilverbackBuilder" /> so that additional calls can be chained.
    /// </returns>
    public static SilverbackBuilder AddCallback(this SilverbackBuilder builder, IBrokerClientsCallback handler)
    {
        Check.NotNull(builder).Services.GetOrAddBrokerCallbacks<IBrokerClientsCallback>().Add(handler);
        return builder;
    }

    /// <summary>
    ///     Adds a handler invoked when all clients have been configured.
    /// </summary>
    /// <param name="builder">
    ///     The <see cref="SilverbackBuilder" />.
    /// </param>
    /// <param name="handler">
    ///     The handler. See <see cref="IBrokerClientsConfiguredCallback.OnBrokerClientsConfiguredAsync" />.
    /// </param>
    /// <returns>
    ///     The <see cref="SilverbackBuilder" /> so that additional calls can be chained.
    /// </returns>
    public static SilverbackBuilder OnBrokerClientsConfigured(
        this SilverbackBuilder builder,
        Func<BrokerClientsConfiguredCallbackContext, Task> handler) =>
        builder.AddCallback(BrokerClientsDelegateCallbacks.Configured(handler));

    /// <summary>
    ///     Adds a handler invoked when all clients have been configured and connected.
    /// </summary>
    /// <param name="builder">
    ///     The <see cref="SilverbackBuilder" />.
    /// </param>
    /// <param name="handler">
    ///     The handler. See <see cref="IBrokerClientsConnectedCallback.OnBrokerClientsConnectedAsync" />.
    /// </param>
    /// <returns>
    ///     The <see cref="SilverbackBuilder" /> so that additional calls can be chained.
    /// </returns>
    public static SilverbackBuilder OnBrokerClientsConnected(
        this SilverbackBuilder builder,
        Func<BrokerClientsConnectedCallbackContext, Task> handler) =>
        builder.AddCallback(BrokerClientsDelegateCallbacks.Connected(handler));
}
