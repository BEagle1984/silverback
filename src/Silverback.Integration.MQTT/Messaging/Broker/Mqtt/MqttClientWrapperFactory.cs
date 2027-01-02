// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Messaging.Configuration.Mqtt;
using Silverback.Util;

namespace Silverback.Messaging.Broker.Mqtt;

internal class MqttClientWrapperFactory : IMqttClientWrapperFactory
{
    private readonly IMqttNetClientFactory _clientFactory;

    private readonly BrokerClientCallbacksInvokerFactory _callbacksInvokerFactory;

    private readonly TimeProvider _timeProvider;

    private readonly ISilverbackLoggerFactory _silverbackLoggerFactory;

    public MqttClientWrapperFactory(
        IMqttNetClientFactory clientFactory,
        BrokerClientCallbacksInvokerFactory callbacksInvokerFactory,
        TimeProvider timeProvider,
        ISilverbackLoggerFactory silverbackLoggerFactory)
    {
        _clientFactory = Check.NotNull(clientFactory);
        _callbacksInvokerFactory = Check.NotNull(callbacksInvokerFactory);
        _timeProvider = Check.NotNull(timeProvider);
        _silverbackLoggerFactory = Check.NotNull(silverbackLoggerFactory);
    }

    public IMqttClientWrapper Create(string name, MqttClientConfiguration configuration) =>
        new MqttClientWrapper(
            name,
            _clientFactory.CreateClient(),
            configuration,
            _callbacksInvokerFactory.Create<IMqttClientCallback>(configuration.Callbacks),
            _timeProvider,
            _silverbackLoggerFactory.CreateLogger<MqttClientWrapper>());
}
