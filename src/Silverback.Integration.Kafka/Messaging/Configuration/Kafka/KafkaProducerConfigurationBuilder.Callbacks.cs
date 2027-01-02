// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using Microsoft.Extensions.DependencyInjection;
using Silverback.Messaging.Broker.Callbacks;

namespace Silverback.Messaging.Configuration.Kafka;

/// <content>
///     Adds the methods to register the callbacks of the producer.
/// </content>
public partial class KafkaProducerConfigurationBuilder
{
    private readonly BrokerCallbackCollection<IKafkaProducerCallback> _callbacks = new();

    /// <summary>
    ///     Adds a callback for the events of this producer.
    /// </summary>
    /// <remarks>
    ///     The handler is resolved in a new scope for each event. If the type isn't registered in the <see cref="IServiceCollection" />, a
    ///     new instance is created each time, and it isn't disposed. The broker-wide callbacks are invoked first.
    /// </remarks>
    /// <typeparam name="THandler">
    ///     The type of the handler, which implements one or more of the callback interfaces (e.g. <see cref="IKafkaProducerStatisticsCallback" />).
    /// </typeparam>
    /// <returns>
    ///     The <see cref="KafkaProducerConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public KafkaProducerConfigurationBuilder AddCallback<THandler>()
        where THandler : class, IKafkaProducerCallback
    {
        _callbacks.Add<THandler>();
        return this;
    }

    /// <summary>
    ///     Adds a callback for the events of this producer.
    /// </summary>
    /// <param name="handlerFactory">
    ///     The factory that returns the handler. It's invoked in a new scope for each event, including the ones that the handler doesn't
    ///     handle. The handler isn't disposed, unless it's resolved from the <see cref="IServiceProvider" /> of the scope.
    /// </param>
    /// <returns>
    ///     The <see cref="KafkaProducerConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public KafkaProducerConfigurationBuilder AddCallback(Func<IServiceProvider, IKafkaProducerCallback> handlerFactory)
    {
        _callbacks.Add(handlerFactory);
        return this;
    }

    /// <summary>
    ///     Adds a callback for the events of this producer.
    /// </summary>
    /// <param name="handler">
    ///     The handler.
    /// </param>
    /// <returns>
    ///     The <see cref="KafkaProducerConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public KafkaProducerConfigurationBuilder AddCallback(IKafkaProducerCallback handler)
    {
        _callbacks.Add(handler);
        return this;
    }

    /// <summary>
    ///     Adds a handler invoked when a log message is reported by the underlying producer.
    /// </summary>
    /// <param name="handler">
    ///     The handler. See <see cref="IKafkaProducerLogCallback.OnProducerLog" />.
    /// </param>
    /// <returns>
    ///     The <see cref="KafkaProducerConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public KafkaProducerConfigurationBuilder OnLog(Action<KafkaProducerLogCallbackContext> handler) =>
        AddCallback(KafkaProducerDelegateCallbacks.Log(handler));

    /// <summary>
    ///     Adds a handler invoked when the producer statistics are available.
    /// </summary>
    /// <param name="handler">
    ///     The handler. See <see cref="IKafkaProducerStatisticsCallback.OnProducerStatistics" />.
    /// </param>
    /// <returns>
    ///     The <see cref="KafkaProducerConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public KafkaProducerConfigurationBuilder OnStatistics(Action<KafkaProducerStatisticsCallbackContext> handler) =>
        AddCallback(KafkaProducerDelegateCallbacks.Statistics(handler));
}
