// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Threading.Tasks;
using Silverback.Util;

namespace Silverback.Messaging.Broker.Callbacks;

internal static class MqttClientDelegateCallbacks
{
    public static IMqttClientCallback Connected(Func<MqttClientConnectedCallbackContext, Task> handler) =>
        new ConnectedCallback(Check.NotNull(handler));

    public static IMqttClientCallback Disconnecting(Func<MqttClientDisconnectingCallbackContext, Task> handler) =>
        new DisconnectingCallback(Check.NotNull(handler));

    private sealed class ConnectedCallback : IMqttClientConnectedCallback
    {
        private readonly Func<MqttClientConnectedCallbackContext, Task> _handler;

        public ConnectedCallback(Func<MqttClientConnectedCallbackContext, Task> handler)
        {
            _handler = handler;
        }

        public Task OnClientConnectedAsync(MqttClientConnectedCallbackContext context) => _handler.Invoke(context);
    }

    private sealed class DisconnectingCallback : IMqttClientDisconnectingCallback
    {
        private readonly Func<MqttClientDisconnectingCallbackContext, Task> _handler;

        public DisconnectingCallback(Func<MqttClientDisconnectingCallbackContext, Task> handler)
        {
            _handler = handler;
        }

        public Task OnClientDisconnectingAsync(MqttClientDisconnectingCallbackContext context) => _handler.Invoke(context);
    }
}
