// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using Microsoft.Extensions.DependencyInjection;
using Silverback.Util;

namespace Silverback.Messaging.Broker.Callbacks;

internal static class BrokerCallbackServiceCollectionExtensions
{
    public static BrokerCallbackCollection<TCallbackBase> GetOrAddBrokerCallbacks<TCallbackBase>(this IServiceCollection services)
        where TCallbackBase : class
    {
        BrokerCallbackCollection<TCallbackBase>? callbacks =
            services.GetSingletonServiceInstance<BrokerCallbackCollection<TCallbackBase>>();

        if (callbacks == null)
        {
            callbacks = new BrokerCallbackCollection<TCallbackBase>();
            services.AddSingleton(callbacks);
        }

        return callbacks;
    }
}
