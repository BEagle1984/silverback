// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.IO;

namespace Silverback.Messaging.Messages;

/// <summary>
///     Wraps the inbound or outbound message.
/// </summary>
public interface IBrokerEnvelope : IEnvelope
{
    /// <summary>
    ///     Gets the optional message headers.
    /// </summary>
    MessageHeaderCollection Headers { get; }

    /// <summary>
    ///     Gets or sets the serialized message body.
    /// </summary>
    Stream? RawMessage { get; set; }

    /// <summary>
    ///     Gets a value indicating whether the message is a tombstone (i.e. it's just a marker to indicate that the message with the same
    ///     key has been deleted).
    /// </summary>
    /// <remarks>
    ///     A consumed message that isn't deserialized yet (see <see cref="IInboundEnvelope.IsDeserialized" />) is a tombstone only if its
    ///     <see cref="RawMessage" /> is <c>null</c>. The value can change when the message is deserialized, e.g. for an empty MQTT payload,
    ///     which isn't <c>null</c> but is deserialized to <c>null</c>.
    /// </remarks>
    /// <returns>
    ///     A value indicating whether the message is a tombstone.
    /// </returns>
    bool IsTombstone { get; }
}
