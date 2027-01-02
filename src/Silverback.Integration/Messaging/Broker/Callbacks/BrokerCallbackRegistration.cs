// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using Microsoft.Extensions.DependencyInjection;

namespace Silverback.Messaging.Broker.Callbacks;

internal sealed class BrokerCallbackRegistration
{
    private readonly Func<IServiceProvider, object> _handlerFactory;

    // Null if it's known only once the handler is created
    private readonly Type? _handlerType;

    private BrokerCallbackRegistration(Func<IServiceProvider, object> handlerFactory, Type? handlerType = null)
    {
        _handlerFactory = handlerFactory;
        _handlerType = handlerType;
    }

    public static BrokerCallbackRegistration FromType<THandler>()
        where THandler : class =>
        new(ActivatorUtilities.GetServiceOrCreateInstance<THandler>, typeof(THandler).IsAbstract ? null : typeof(THandler));

    public static BrokerCallbackRegistration FromFactory(Func<IServiceProvider, object> handlerFactory) => new(handlerFactory);

    public static BrokerCallbackRegistration FromInstance(object handler) => new(_ => handler, handler.GetType());

    public bool CanHandle<TCallback>() => _handlerType == null || typeof(TCallback).IsAssignableFrom(_handlerType);

    public object GetHandler(IServiceProvider serviceProvider) => _handlerFactory.Invoke(serviceProvider);
}
