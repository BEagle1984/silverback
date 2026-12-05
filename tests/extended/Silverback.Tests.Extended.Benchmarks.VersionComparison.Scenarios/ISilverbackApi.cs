// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Silverback.Tests.Extended.Benchmarks.VersionComparison.Scenarios;

/// <summary>
///     The Silverback operations of a scenario on a started host (see <see cref="ISilverbackVersion" />).
/// </summary>
/// <remarks>
///     The publishing methods are part of the measurement: the implementations forward them to Silverback, without allocating or
///     awaiting anything else.
/// </remarks>
public interface ISilverbackApi
{
    /// <summary>
    ///     Publishes the message synchronously.
    /// </summary>
    /// <param name="message">
    ///     The message.
    /// </param>
    void Publish(object message);

    /// <summary>
    ///     Publishes the message.
    /// </summary>
    /// <param name="message">
    ///     The message.
    /// </param>
    /// <returns>
    ///     A <see cref="Task" /> representing the asynchronous operation.
    /// </returns>
    Task PublishAsync(object message);

    /// <summary>
    ///     Publishes the message through the publisher resolved from the specified service provider, for example a new scope.
    /// </summary>
    /// <param name="serviceProvider">
    ///     The service provider to resolve the publisher from.
    /// </param>
    /// <param name="message">
    ///     The message.
    /// </param>
    /// <returns>
    ///     A <see cref="Task" /> representing the asynchronous operation.
    /// </returns>
    Task PublishAsync(IServiceProvider serviceProvider, object message);

    /// <summary>
    ///     Produces the messages as a batch, awaiting all of them at the end rather than each one in turn.
    /// </summary>
    /// <param name="messages">
    ///     The messages.
    /// </param>
    /// <returns>
    ///     A <see cref="Task" /> representing the asynchronous operation.
    /// </returns>
    Task PublishBatchAsync(IEnumerable<SampleMessage> messages);

    /// <summary>
    ///     Produces the messages as a batch, awaiting all of them at the end rather than each one in turn.
    /// </summary>
    /// <param name="messages">
    ///     The messages.
    /// </param>
    /// <returns>
    ///     A <see cref="Task" /> representing the asynchronous operation.
    /// </returns>
    Task PublishBatchAsync(IAsyncEnumerable<SampleMessage> messages);

    /// <summary>
    ///     Waits until all the broker clients are connected and the consumers are subscribed (or assigned their partitions).
    /// </summary>
    /// <returns>
    ///     A <see cref="Task" /> representing the asynchronous operation.
    /// </returns>
    Task WaitUntilConnectedAsync();

    /// <summary>
    ///     Stops consuming, leaving the messages produced in the meantime on the broker: with Kafka the consumers are stopped, while with
    ///     MQTT the consumer client is disconnected and its persistent session retains them.
    /// </summary>
    /// <returns>
    ///     A <see cref="Task" /> representing the asynchronous operation.
    /// </returns>
    Task StopConsumingAsync();

    /// <summary>
    ///     Starts consuming again after <see cref="StopConsumingAsync" />.
    /// </summary>
    /// <returns>
    ///     A <see cref="Task" /> representing the asynchronous operation.
    /// </returns>
    Task StartConsumingAsync();

    /// <summary>
    ///     Checks whether the outbox worker has produced all the messages stored in the outbox.
    /// </summary>
    /// <returns>
    ///     A <see cref="ValueTask{TResult}" /> representing the asynchronous operation. The task result contains a value indicating
    ///     whether the outbox is empty.
    /// </returns>
    ValueTask<bool> IsOutboxEmptyAsync();
}
