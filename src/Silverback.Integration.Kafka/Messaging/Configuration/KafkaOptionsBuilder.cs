// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Silverback.Messaging.Broker.Callbacks;

namespace Silverback.Messaging.Configuration;

/// <summary>
///     Configures the options that apply to all Kafka clients.
/// </summary>
public sealed class KafkaOptionsBuilder
{
    private readonly BrokerCallbackCollection<IKafkaClientCallback> _callbacks;

    internal KafkaOptionsBuilder(IServiceCollection services)
    {
        _callbacks = services.GetOrAddBrokerCallbacks<IKafkaClientCallback>();
    }

    /// <summary>
    ///     Adds a callback for the events of every Kafka consumer or producer.
    /// </summary>
    /// <remarks>
    ///     The handler is resolved in a new scope for each event. If the type isn't registered in the <see cref="IServiceCollection" />, a
    ///     new instance is created each time, and it isn't disposed. The callbacks registered here are invoked before
    ///     the ones of the single client.
    /// </remarks>
    /// <typeparam name="THandler">
    ///     The type of the handler, which implements one or more of the callback interfaces (e.g. <see cref="IKafkaPartitionsAssignedCallback" />).
    /// </typeparam>
    /// <returns>
    ///     The <see cref="KafkaOptionsBuilder" /> so that additional calls can be chained.
    /// </returns>
    public KafkaOptionsBuilder AddCallback<THandler>()
        where THandler : class, IKafkaClientCallback
    {
        _callbacks.Add<THandler>();
        return this;
    }

    /// <summary>
    ///     Adds a callback for the events of every Kafka consumer or producer.
    /// </summary>
    /// <param name="handlerFactory">
    ///     The factory that returns the handler. It's invoked in a new scope for each event, including the ones that the handler doesn't
    ///     handle. The handler isn't disposed, unless it's resolved from the <see cref="IServiceProvider" /> of the scope.
    /// </param>
    /// <returns>
    ///     The <see cref="KafkaOptionsBuilder" /> so that additional calls can be chained.
    /// </returns>
    public KafkaOptionsBuilder AddCallback(Func<IServiceProvider, IKafkaClientCallback> handlerFactory)
    {
        _callbacks.Add(handlerFactory);
        return this;
    }

    /// <summary>
    ///     Adds a callback for the events of every Kafka consumer or producer.
    /// </summary>
    /// <param name="handler">
    ///     The handler.
    /// </param>
    /// <returns>
    ///     The <see cref="KafkaOptionsBuilder" /> so that additional calls can be chained.
    /// </returns>
    public KafkaOptionsBuilder AddCallback(IKafkaClientCallback handler)
    {
        _callbacks.Add(handler);
        return this;
    }

    /// <summary>
    ///     Adds a handler invoked when a new consumer group partition assignment has been received. It can choose the start offsets.
    /// </summary>
    /// <param name="handler">
    ///     The handler. See <see cref="IKafkaPartitionsAssignedCallback.OnPartitionsAssigned" />.
    /// </param>
    /// <returns>
    ///     The <see cref="KafkaOptionsBuilder" /> so that additional calls can be chained.
    /// </returns>
    public KafkaOptionsBuilder OnPartitionsAssigned(Action<KafkaPartitionsAssignedCallbackContext> handler) =>
        AddCallback(KafkaConsumerDelegateCallbacks.PartitionsAssigned(handler));

    /// <summary>
    ///     Adds a handler invoked when the partitions are about to be revoked, or were lost.
    /// </summary>
    /// <param name="handler">
    ///     The handler. See <see cref="IKafkaPartitionsRevokedCallback.OnPartitionsRevoked" />.
    /// </param>
    /// <returns>
    ///     The <see cref="KafkaOptionsBuilder" /> so that additional calls can be chained.
    /// </returns>
    public KafkaOptionsBuilder OnPartitionsRevoked(Action<KafkaPartitionsRevokedCallbackContext> handler) =>
        AddCallback(KafkaConsumerDelegateCallbacks.PartitionsRevoked(handler));

    /// <summary>
    ///     Adds a handler invoked to report the result of the offset commits.
    /// </summary>
    /// <param name="handler">
    ///     The handler. See <see cref="IKafkaOffsetCommittedCallback.OnOffsetsCommittedAsync" />.
    /// </param>
    /// <returns>
    ///     The <see cref="KafkaOptionsBuilder" /> so that additional calls can be chained.
    /// </returns>
    public KafkaOptionsBuilder OnOffsetsCommitted(Func<KafkaOffsetCommittedCallbackContext, Task> handler) =>
        AddCallback(KafkaConsumerDelegateCallbacks.OffsetsCommitted(handler));

    /// <summary>
    ///     Adds a handler invoked when the end of a partition has been reached.
    /// </summary>
    /// <param name="handler">
    ///     The handler. See <see cref="IKafkaPartitionEofCallback.OnEndOfTopicPartitionReachedAsync" />.
    /// </param>
    /// <returns>
    ///     The <see cref="KafkaOptionsBuilder" /> so that additional calls can be chained.
    /// </returns>
    public KafkaOptionsBuilder OnEndOfPartitionReached(Func<KafkaPartitionEofCallbackContext, Task> handler) =>
        AddCallback(KafkaConsumerDelegateCallbacks.EndOfPartitionReached(handler));

    /// <summary>
    ///     Adds a handler invoked when a consumer is caught up.
    /// </summary>
    /// <param name="handler">
    ///     The handler. See <see cref="IKafkaConsumerCaughtUpCallback.OnConsumerCaughtUpAsync" />.
    /// </param>
    /// <returns>
    ///     The <see cref="KafkaOptionsBuilder" /> so that additional calls can be chained.
    /// </returns>
    public KafkaOptionsBuilder OnCaughtUp(Func<KafkaConsumerCaughtUpCallbackContext, Task> handler) =>
        AddCallback(KafkaConsumerDelegateCallbacks.CaughtUp(handler));

    /// <summary>
    ///     Adds a handler invoked when an error is reported by the underlying consumer.
    /// </summary>
    /// <param name="handler">
    ///     The handler. See <see cref="IKafkaConsumerErrorCallback.OnConsumerError" />.
    /// </param>
    /// <returns>
    ///     The <see cref="KafkaOptionsBuilder" /> so that additional calls can be chained.
    /// </returns>
    public KafkaOptionsBuilder OnClientError(Action<KafkaConsumerErrorCallbackContext> handler) =>
        AddCallback(KafkaConsumerDelegateCallbacks.ClientError(handler));

    /// <summary>
    ///     Adds a handler invoked when a log message is reported by the underlying consumer.
    /// </summary>
    /// <param name="handler">
    ///     The handler. See <see cref="IKafkaConsumerLogCallback.OnConsumerLog" />.
    /// </param>
    /// <returns>
    ///     The <see cref="KafkaOptionsBuilder" /> so that additional calls can be chained.
    /// </returns>
    public KafkaOptionsBuilder OnConsumerLog(Action<KafkaConsumerLogCallbackContext> handler) =>
        AddCallback(KafkaConsumerDelegateCallbacks.Log(handler));

    /// <summary>
    ///     Adds a handler invoked when the consumer statistics are available.
    /// </summary>
    /// <param name="handler">
    ///     The handler. See <see cref="IKafkaConsumerStatisticsCallback.OnConsumerStatistics" />.
    /// </param>
    /// <returns>
    ///     The <see cref="KafkaOptionsBuilder" /> so that additional calls can be chained.
    /// </returns>
    public KafkaOptionsBuilder OnConsumerStatistics(Action<KafkaConsumerStatisticsCallbackContext> handler) =>
        AddCallback(KafkaConsumerDelegateCallbacks.Statistics(handler));

    /// <summary>
    ///     Adds a handler invoked when a log message is reported by the underlying producer.
    /// </summary>
    /// <param name="handler">
    ///     The handler. See <see cref="IKafkaProducerLogCallback.OnProducerLog" />.
    /// </param>
    /// <returns>
    ///     The <see cref="KafkaOptionsBuilder" /> so that additional calls can be chained.
    /// </returns>
    public KafkaOptionsBuilder OnProducerLog(Action<KafkaProducerLogCallbackContext> handler) =>
        AddCallback(KafkaProducerDelegateCallbacks.Log(handler));

    /// <summary>
    ///     Adds a handler invoked when the producer statistics are available.
    /// </summary>
    /// <param name="handler">
    ///     The handler. See <see cref="IKafkaProducerStatisticsCallback.OnProducerStatistics" />.
    /// </param>
    /// <returns>
    ///     The <see cref="KafkaOptionsBuilder" /> so that additional calls can be chained.
    /// </returns>
    public KafkaOptionsBuilder OnProducerStatistics(Action<KafkaProducerStatisticsCallbackContext> handler) =>
        AddCallback(KafkaProducerDelegateCallbacks.Statistics(handler));
}
