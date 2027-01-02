// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Silverback.Messaging.Broker.Callbacks;

namespace Silverback.Messaging.Configuration.Kafka;

/// <content>
///     Adds the methods to register the callbacks of the consumer.
/// </content>
public partial class KafkaConsumerConfigurationBuilder
{
    private readonly BrokerCallbackCollection<IKafkaConsumerCallback> _callbacks = new();

    /// <summary>
    ///     Adds a callback for the events of this consumer.
    /// </summary>
    /// <remarks>
    ///     The handler is resolved in a new scope for each event. If the type isn't registered in the <see cref="IServiceCollection" />, a
    ///     new instance is created each time, and it isn't disposed. The broker-wide callbacks are invoked first.
    /// </remarks>
    /// <typeparam name="THandler">
    ///     The type of the handler, which implements one or more of the callback interfaces (e.g. <see cref="IKafkaPartitionsAssignedCallback" />).
    /// </typeparam>
    /// <returns>
    ///     The <see cref="KafkaConsumerConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public KafkaConsumerConfigurationBuilder AddCallback<THandler>()
        where THandler : class, IKafkaConsumerCallback
    {
        _callbacks.Add<THandler>();
        return this;
    }

    /// <summary>
    ///     Adds a callback for the events of this consumer.
    /// </summary>
    /// <param name="handlerFactory">
    ///     The factory that returns the handler. It's invoked in a new scope for each event, including the ones that the handler doesn't
    ///     handle. The handler isn't disposed, unless it's resolved from the <see cref="IServiceProvider" /> of the scope.
    /// </param>
    /// <returns>
    ///     The <see cref="KafkaConsumerConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public KafkaConsumerConfigurationBuilder AddCallback(Func<IServiceProvider, IKafkaConsumerCallback> handlerFactory)
    {
        _callbacks.Add(handlerFactory);
        return this;
    }

    /// <summary>
    ///     Adds a callback for the events of this consumer.
    /// </summary>
    /// <param name="handler">
    ///     The handler.
    /// </param>
    /// <returns>
    ///     The <see cref="KafkaConsumerConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public KafkaConsumerConfigurationBuilder AddCallback(IKafkaConsumerCallback handler)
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
    ///     The <see cref="KafkaConsumerConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public KafkaConsumerConfigurationBuilder OnPartitionsAssigned(Action<KafkaPartitionsAssignedCallbackContext> handler) =>
        AddCallback(KafkaConsumerDelegateCallbacks.PartitionsAssigned(handler));

    /// <summary>
    ///     Adds a handler invoked when the partitions are about to be revoked, or were lost.
    /// </summary>
    /// <param name="handler">
    ///     The handler. See <see cref="IKafkaPartitionsRevokedCallback.OnPartitionsRevoked" />.
    /// </param>
    /// <returns>
    ///     The <see cref="KafkaConsumerConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public KafkaConsumerConfigurationBuilder OnPartitionsRevoked(Action<KafkaPartitionsRevokedCallbackContext> handler) =>
        AddCallback(KafkaConsumerDelegateCallbacks.PartitionsRevoked(handler));

    /// <summary>
    ///     Adds a handler invoked to report the result of the offset commits.
    /// </summary>
    /// <param name="handler">
    ///     The handler. See <see cref="IKafkaOffsetCommittedCallback.OnOffsetsCommittedAsync" />.
    /// </param>
    /// <returns>
    ///     The <see cref="KafkaConsumerConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public KafkaConsumerConfigurationBuilder OnOffsetsCommitted(Func<KafkaOffsetCommittedCallbackContext, Task> handler) =>
        AddCallback(KafkaConsumerDelegateCallbacks.OffsetsCommitted(handler));

    /// <summary>
    ///     Adds a handler invoked when the end of a partition has been reached.
    /// </summary>
    /// <param name="handler">
    ///     The handler. See <see cref="IKafkaPartitionEofCallback.OnEndOfTopicPartitionReachedAsync" />.
    /// </param>
    /// <returns>
    ///     The <see cref="KafkaConsumerConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public KafkaConsumerConfigurationBuilder OnEndOfPartitionReached(Func<KafkaPartitionEofCallbackContext, Task> handler) =>
        AddCallback(KafkaConsumerDelegateCallbacks.EndOfPartitionReached(handler));

    /// <summary>
    ///     Adds a handler invoked when the consumer is caught up.
    /// </summary>
    /// <param name="handler">
    ///     The handler. See <see cref="IKafkaConsumerCaughtUpCallback.OnConsumerCaughtUpAsync" />.
    /// </param>
    /// <returns>
    ///     The <see cref="KafkaConsumerConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public KafkaConsumerConfigurationBuilder OnCaughtUp(Func<KafkaConsumerCaughtUpCallbackContext, Task> handler) =>
        AddCallback(KafkaConsumerDelegateCallbacks.CaughtUp(handler));

    /// <summary>
    ///     Adds a handler invoked when an error is reported by the underlying consumer.
    /// </summary>
    /// <param name="handler">
    ///     The handler. See <see cref="IKafkaConsumerErrorCallback.OnConsumerError" />.
    /// </param>
    /// <returns>
    ///     The <see cref="KafkaConsumerConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public KafkaConsumerConfigurationBuilder OnClientError(Action<KafkaConsumerErrorCallbackContext> handler) =>
        AddCallback(KafkaConsumerDelegateCallbacks.ClientError(handler));

    /// <summary>
    ///     Adds a handler invoked when a log message is reported by the underlying consumer.
    /// </summary>
    /// <param name="handler">
    ///     The handler. See <see cref="IKafkaConsumerLogCallback.OnConsumerLog" />.
    /// </param>
    /// <returns>
    ///     The <see cref="KafkaConsumerConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public KafkaConsumerConfigurationBuilder OnLog(Action<KafkaConsumerLogCallbackContext> handler) =>
        AddCallback(KafkaConsumerDelegateCallbacks.Log(handler));

    /// <summary>
    ///     Adds a handler invoked when the consumer statistics are available.
    /// </summary>
    /// <param name="handler">
    ///     The handler. See <see cref="IKafkaConsumerStatisticsCallback.OnConsumerStatistics" />.
    /// </param>
    /// <returns>
    ///     The <see cref="KafkaConsumerConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public KafkaConsumerConfigurationBuilder OnStatistics(Action<KafkaConsumerStatisticsCallbackContext> handler) =>
        AddCallback(KafkaConsumerDelegateCallbacks.Statistics(handler));
}
