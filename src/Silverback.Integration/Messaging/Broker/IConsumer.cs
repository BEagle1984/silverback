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
    ///     The request is ignored if the consumer is stopped or being stopped, since reconnecting would restart it.
    ///     It isn't ignored if the consumer was started again since the message being processed was consumed, unlike the stop or the
    ///     reconnection that follow a failure of that message.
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
    ///     The code processing the messages must not wait for it, as for <see cref="StopAsync(bool)" />.
    /// </remarks>
    /// <returns>
    ///     A <see cref="ValueTask" /> representing the asynchronous operation.
    /// </returns>
    /// <exception cref="InvalidOperationException">
    ///     The underlying client isn't connected yet, or is being disconnected.
    /// </exception>
    ValueTask StartAsync();

    /// <summary>
    ///     Stops the consumer without disconnecting. Can be used to pause and resume consuming.
    /// </summary>
    /// <remarks>
    ///     If a reconnection is pending (see <see cref="TriggerReconnectAsync" />) it's dropped, unless the client is already reconnecting.
    ///     The method doesn't wait for the processing in this case.
    ///     The status is <see cref="ConsumerStatus.Stopped" /> once the method completes, even if it didn't wait for the processing.
    ///     The code processing the messages (e.g. a subscriber) must not wait for it: if the consumer is already being stopped, that stop
    ///     might be waiting for this very processing to complete.
    /// </remarks>
    /// <param name="waitUntilStopped">
    ///     A value indicating whether the method should wait until the consumer has been effectively stopped.
    /// </param>
    /// <returns>
    ///     A <see cref="ValueTask" /> representing the stop request. If <paramref name="waitUntilStopped" /> is <c>true</c>,
    ///     accepted stop requests also wait for message processing to finish.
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
