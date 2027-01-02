// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using Microsoft.Extensions.DependencyInjection;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Messaging.Configuration.Kafka;
using Silverback.Util;

namespace Silverback.Messaging.Broker.Kafka;

internal class ConfluentProducerWrapperFactory : IConfluentProducerWrapperFactory
{
    private readonly BrokerClientCallbacksInvokerFactory _callbacksInvokerFactory;

    private readonly IServiceProvider _serviceProvider;

    private readonly TimeProvider _timeProvider;

    private readonly ISilverbackLoggerFactory _silverbackLoggerFactory;

    public ConfluentProducerWrapperFactory(
        BrokerClientCallbacksInvokerFactory callbacksInvokerFactory,
        IServiceProvider serviceProvider,
        TimeProvider timeProvider,
        ISilverbackLoggerFactory silverbackLoggerFactory)
    {
        _callbacksInvokerFactory = Check.NotNull(callbacksInvokerFactory);
        _serviceProvider = Check.NotNull(serviceProvider);
        _timeProvider = Check.NotNull(timeProvider);
        _silverbackLoggerFactory = Check.NotNull(silverbackLoggerFactory);
    }

    public IConfluentProducerWrapper Create(string name, KafkaProducerConfiguration configuration)
    {
        // Ensure that a new instance is created for each client, since the confluent client builder cannot be reused
        IConfluentProducerBuilder confluentProducerBuilder = _serviceProvider.GetRequiredService<IConfluentProducerBuilder>();

        return new ConfluentProducerWrapper(
            name,
            confluentProducerBuilder,
            configuration,
            _callbacksInvokerFactory.Create<IKafkaClientCallback>(configuration.Callbacks),
            _timeProvider,
            _silverbackLoggerFactory.CreateLogger<ConfluentProducerWrapper>());
    }
}
