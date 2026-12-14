// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.IO;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Configuration;

namespace Silverback.Messaging.Messages;

/// <summary>
///     Wraps the message that is being consumed from an inbound endpoint.
/// </summary>
/// <remarks>
///     The same type is used from the moment the message is received, before it's deserialized. Check <see cref="IsDeserialized" /> before
///     relying on the <see cref="IEnvelope.Message" />.
/// </remarks>
public interface IInboundEnvelope : IBrokerEnvelope
{
    /// <summary>
    ///     Gets the source endpoint. It is mostly relevant when the <see cref="EndpointConfiguration" /> points to multiple endpoints
    ///     (for example if consuming multiple topics with a single consumer).
    /// </summary>
    ConsumerEndpoint Endpoint { get; }

    /// <summary>
    ///     Gets the <see cref="IConsumer" /> that consumed this message.
    /// </summary>
    IConsumer Consumer { get; }

    /// <summary>
    ///     Gets the message identifier on the message broker (the Kafka offset or similar).
    /// </summary>
    IBrokerMessageIdentifier BrokerMessageIdentifier { get; }

    /// <summary>
    ///     Gets a value indicating whether the <see cref="IEnvelope.Message" /> holds the result of the deserialization, also when that is
    ///     <c>null</c>. When it is <c>false</c> (e.g. because the error occurred before or during the deserialization), the
    ///     <see cref="IEnvelope.Message" /> is <c>null</c> and only the <see cref="IBrokerEnvelope.RawMessage" /> is available.
    /// </summary>
    /// <remarks>
    ///     The value never changes: the deserialized message is wrapped in a new envelope. It is always <c>true</c> for an
    ///     <see cref="IInboundEnvelope{TMessage}" />.
    /// </remarks>
    bool IsDeserialized { get; }

    /// <summary>
    ///     Clones the envelope and replaces the raw message with the specified one.
    /// </summary>
    /// <remarks>
    ///     The <see cref="IEnvelope.Message" /> and <see cref="IsDeserialized" /> are preserved.
    /// </remarks>
    /// <param name="newRawMessage">
    ///     The new raw message to be set.
    /// </param>
    /// <returns>
    ///     The new envelope.
    /// </returns>
    IInboundEnvelope CloneReplacingRawMessage(Stream? newRawMessage);
}
