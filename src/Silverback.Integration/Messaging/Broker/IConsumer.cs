// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Messages;

namespace Silverback.Messaging.Broker;

/// <summary>
///     Consumes from one or more endpoints and pushes the received messages via the message bus.
/// </summary>
/// <remarks>
///     A custom implementation must derive from <see cref="Consumer{TIdentifier}" /> for the failed messages to be able to stop or
///     reconnect it.
/// </remarks>
public interface IConsumer
{
    /// <summary>
    ///     Gets the consumer name.
    /// </summary>
    string Name { get; }

    /// <summary>
    ///     Gets the name to be displayed in the human-targeted output (e.g. logs, health checks result, etc.).
    /// </summary>
    string DisplayName { get; }

    /// <summary>
    ///     Gets the related <see cref="IBrokerClient" />.
    /// </summary>
    IBrokerClient Client { get; }

    /// <summary>
    ///     Gets the endpoints configuration.
    /// </summary>
    IReadOnlyCollection<ConsumerEndpointConfiguration> EndpointsConfiguration { get; }

    /// <summary>
    ///     Gets the <see cref="IConsumerStatusInfo" /> containing the status details and basic statistics of this consumer.
    /// </summary>
    IConsumerStatusInfo StatusInfo { get; }

    /// <summary>
    ///     Starts an asynchronous <see cref="Task" /> to stop the consumer, disconnect its client and reconnect it.
    /// </summary>
    /// <remarks>
    ///     This is used to recover when the consumer is stuck in state where it's not able to rollback or commit anymore.
    ///     The request is ignored if the consumer is stopped or being stopped.
    ///     It's also ignored when called by the code processing a message (e.g. a subscriber), if the consumer was stopped since that
    ///     message was consumed, even if it was started again in the meantime.
    /// </remarks>
    /// <returns>
    ///     A <see cref="ValueTask" /> representing the asynchronous operation. This <see cref="ValueTask" /> completes
    ///     right away: no further message is processed, while the stop and the reconnection are completed in another asynchronous
    ///     <see cref="Task" />.
    /// </returns>
    ValueTask TriggerReconnectAsync();

    /// <summary>
    ///     Starts consuming. Used after <see cref="StopAsync(bool)" /> has been called to resume consuming.
    /// </summary>
    /// <remarks>
    ///     It does nothing if the consumer is already started. In particular, it doesn't prevent the stop already requested because the
    ///     processing of a message failed. After a stop, the failures of the messages consumed before don't stop the restarted consumer.
    ///     It does nothing either while such a stop or a reconnection is pending (see <see cref="TriggerReconnectAsync" />): once the
    ///     messages consumed before are processed, the client is disconnected, or connected again and the consumer started.
    ///     If the client isn't connected it throws, but the next connection starts the consumer.
    ///     When called by the code processing the messages (e.g. a subscriber), the method doesn't wait and a failure is only logged, as
    ///     for <see cref="StopAsync(bool)" />.
    ///     The method doesn't wait for the messages still being processed after a <see cref="StopAsync(bool)" /> that didn't wait for them.
    ///     With Kafka, their partitions are consumed again only once they're processed, or all the partitions if they're processed together.
    ///     With MQTT, this applies to the messages that the client processes in the same parallel execution.
    /// </remarks>
    /// <returns>
    ///     A <see cref="ValueTask" /> representing the asynchronous operation.
    /// </returns>
    /// <exception cref="InvalidOperationException">
    ///     The underlying client isn't connected yet, or is being disconnected, and the method wasn't called by the code processing the
    ///     messages.
    /// </exception>
    ValueTask StartAsync();

    /// <summary>
    ///     Stops the consumer without disconnecting. Can be used to pause and resume consuming.
    /// </summary>
    /// <remarks>
    ///     The consumer stays stopped also when its client reconnects, until <see cref="StartAsync" /> is called, or
    ///     <see cref="IBrokerClient.ConnectAsync" /> while the client isn't connected (see its remarks for the exact conditions). The first
    ///     connect requested starts it in any case, unless it's stopped meanwhile.
    ///     If a reconnection is pending (see <see cref="TriggerReconnectAsync" />) it's dropped, unless the client is already reconnecting.
    ///     If asked to wait, the method also waits for the messages still being processed by a consumer that is already stopped (e.g. because
    ///     the connection was lost). The consumer can be started again in the meantime.
    ///     The status is <see cref="ConsumerStatus.Stopped" /> once the method completes, even if it didn't wait for the processing, unless
    ///     the consumer was started again or the method is called by the code processing the messages.
    ///     <para>
    ///         When called by the code processing the messages (e.g. a subscriber or an error policy callback), the method doesn't wait,
    ///         since the stop waits for that very processing to complete. No further message is taken up, but the consumer may be stopped
    ///         only later, and a failure is only logged. The same applies to a <see cref="Task" /> started by a subscriber, even once the
    ///         subscriber has returned, until the processing of the partition or channel of its message is completed.
    ///     </para>
    ///     <para>
    ///         The subscribers of two consumers must not stop each other's consumer and wait for it, since each stop would wait for the
    ///         other subscriber to complete.
    ///     </para>
    /// </remarks>
    /// <param name="waitUntilStopped">
    ///     A value indicating whether the method should wait until the consumer has been effectively stopped.
    /// </param>
    /// <returns>
    ///     A <see cref="ValueTask" /> representing the asynchronous operation. If <paramref name="waitUntilStopped" /> is <c>true</c>, it
    ///     completes once the messages being processed are completed, unless the method is called by that processing.
    /// </returns>
    ValueTask StopAsync(bool waitUntilStopped = true);

    /// <summary>
    ///     <param>
    ///         Confirms that the specified message has been successfully processed.
    ///     </param>
    ///     <param>
    ///         The acknowledgement will be sent to the message broker and the message will never be consumed
    ///         again (by the same logical consumer / consumer group).
    ///     </param>
    /// </summary>
    /// <remarks>
    ///     With MQTT, the acknowledgement is sent only once all the messages received before are acknowledged as well: the message is consumed
    ///     again if the connection ends in the meantime and the session is persistent.
    /// </remarks>
    /// <param name="brokerMessageIdentifier">
    ///     The identifier of the message to be committed.
    /// </param>
    /// <returns>
    ///     A <see cref="ValueTask" /> representing the asynchronous operation.
    /// </returns>
    ValueTask CommitAsync(IBrokerMessageIdentifier brokerMessageIdentifier);

    /// <summary>
    ///     <param>
    ///         Confirms that the specified messages have been successfully processed.
    ///     </param>
    ///     <param>
    ///         The acknowledgement will be sent to the message broker, and the message will never be consumed
    ///         again (by the same logical consumer / consumer group).
    ///     </param>
    /// </summary>
    /// <remarks>
    ///     With MQTT, the acknowledgement is sent only once all the messages received before are acknowledged as well: the messages are consumed
    ///     again if the connection ends in the meantime and the session is persistent.
    /// </remarks>
    /// <param name="brokerMessageIdentifiers">
    ///     The identifiers of to message be committed.
    /// </param>
    /// <returns>
    ///     A <see cref="ValueTask" /> representing the asynchronous operation.
    /// </returns>
    ValueTask CommitAsync(IReadOnlyCollection<IBrokerMessageIdentifier> brokerMessageIdentifiers);

    /// <summary>
    ///     <param>
    ///         Notifies that an error occurred while processing the specified message.
    ///     </param>
    ///     <param>
    ///         If necessary, the information will be sent to the message broker to ensure that the message will
    ///         be consumed again.
    ///     </param>
    /// </summary>
    /// <param name="brokerMessageIdentifier">
    ///     The identifier of the message to be rolled back.
    /// </param>
    /// <returns>
    ///     A <see cref="ValueTask" /> representing the asynchronous operation.
    /// </returns>
    ValueTask RollbackAsync(IBrokerMessageIdentifier brokerMessageIdentifier);

    /// <summary>
    ///     <param>
    ///         Notifies that an error occurred while processing the specified messages.
    ///     </param>
    ///     <param>
    ///         If necessary the information will be sent to the message broker to ensure that the message will
    ///         be re-processed.
    ///     </param>
    /// </summary>
    /// <param name="brokerMessageIdentifiers">
    ///     The identifiers of to messages be rolled back.
    /// </param>
    /// <returns>
    ///     A <see cref="ValueTask" /> representing the asynchronous operation.
    /// </returns>
    ValueTask RollbackAsync(IReadOnlyCollection<IBrokerMessageIdentifier> brokerMessageIdentifiers);

    /// <summary>
    ///     Increments the stored failed attempts count for the specified envelope.
    /// </summary>
    /// <param name="envelope">
    ///     The envelope.
    /// </param>
    /// <returns>
    ///     The current failed attempts count after the increment.
    /// </returns>
    int IncrementFailedAttempts(IInboundEnvelope envelope);
}
