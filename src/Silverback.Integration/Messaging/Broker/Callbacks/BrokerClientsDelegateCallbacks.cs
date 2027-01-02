// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Threading.Tasks;
using Silverback.Util;

namespace Silverback.Messaging.Broker.Callbacks;

internal static class BrokerClientsDelegateCallbacks
{
    public static IBrokerClientsCallback Configured(Func<BrokerClientsConfiguredCallbackContext, Task> handler) =>
        new ConfiguredCallback(Check.NotNull(handler));

    public static IBrokerClientsCallback Connected(Func<BrokerClientsConnectedCallbackContext, Task> handler) =>
        new ConnectedCallback(Check.NotNull(handler));

    private sealed class ConfiguredCallback : IBrokerClientsConfiguredCallback
    {
        private readonly Func<BrokerClientsConfiguredCallbackContext, Task> _handler;

        public ConfiguredCallback(Func<BrokerClientsConfiguredCallbackContext, Task> handler)
        {
            _handler = handler;
        }

        public Task OnBrokerClientsConfiguredAsync(BrokerClientsConfiguredCallbackContext context) => _handler.Invoke(context);
    }

    private sealed class ConnectedCallback : IBrokerClientsConnectedCallback
    {
        private readonly Func<BrokerClientsConnectedCallbackContext, Task> _handler;

        public ConnectedCallback(Func<BrokerClientsConnectedCallbackContext, Task> handler)
        {
            _handler = handler;
        }

        public Task OnBrokerClientsConnectedAsync(BrokerClientsConnectedCallbackContext context) => _handler.Invoke(context);
    }
}
