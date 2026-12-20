// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.IO;
using System.Threading.Tasks;
using Silverback.Messaging.Messages;
using Silverback.Util;

namespace Silverback.Messaging.Serialization;

/// <summary>
///     This serializer just passed the <see cref="RawMessage" /> raw content to the producer.
/// </summary>
public sealed class RawMessageSerializer : IMessageSerializer
{
    /// <inheritdoc cref="IMessageSerializer.SerializeAsync" />
    public ValueTask<Stream?> SerializeAsync(object? message, MessageHeaderCollection headers, ProducerEndpoint endpoint)
    {
        Check.NotNull(headers);
        Check.NotNull(endpoint);

        if (message == null)
            return ValueTask.FromResult<Stream?>(null);

        if (message is not RawMessage rawMessage)
            throw new ArgumentException("The message must be a RawMessage.", nameof(message));

        return ValueTask.FromResult(rawMessage.Content);
    }
}
