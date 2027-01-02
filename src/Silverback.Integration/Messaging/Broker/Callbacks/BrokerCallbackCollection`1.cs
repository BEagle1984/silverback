// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using Silverback.Util;

namespace Silverback.Messaging.Broker.Callbacks;

/// <summary>
///     The callbacks registered at one level: global, broker-wide or for a single client.
/// </summary>
/// <typeparam name="TCallbackBase">
///     The marker interface of the callbacks that can be registered at this level.
/// </typeparam>
internal sealed class BrokerCallbackCollection<TCallbackBase>
    where TCallbackBase : class
{
    private readonly List<BrokerCallbackRegistration> _registrations = [];

    // Copied, since the builder can be used again after building the configuration
    public IReadOnlyCollection<BrokerCallbackRegistration> GetRegistrations() => [.. _registrations];

    public void Add<THandler>()
        where THandler : class, TCallbackBase =>
        _registrations.Add(BrokerCallbackRegistration.FromType<THandler>());

    public void Add(Func<IServiceProvider, TCallbackBase> handlerFactory) =>
        _registrations.Add(BrokerCallbackRegistration.FromFactory(Check.NotNull(handlerFactory)));

    public void Add(TCallbackBase handler) =>
        _registrations.Add(BrokerCallbackRegistration.FromInstance(Check.NotNull(handler)));
}
