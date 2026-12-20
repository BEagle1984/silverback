// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.IO;
using System.Threading.Tasks;
using Silverback.Messaging.Messages;

namespace Silverback.Messaging.Serialization;

/// <summary>
///     Wraps the received message into a <see cref="RawMessage" />.
/// </summary>
/// <typeparam name="T">
///     The type discriminator.
/// </typeparam>
public sealed class RawMessageDeserializer<T> : IMessageDeserializer
    where T : RawMessage
{
    private readonly Type _type = typeof(T);

    /// <inheritdoc cref="IMessageDeserializer.RequireHeaders" />
    public bool RequireHeaders => false;

    /// <inheritdoc cref="IMessageDeserializer.DeserializeAsync" />
    public ValueTask<DeserializedMessage> DeserializeAsync(
        Stream? messageStream,
        MessageHeaderCollection headers,
        ConsumerEndpoint endpoint)
    {
        if (messageStream is null or { CanSeek: true, Length: 0 })
            return ValueTask.FromResult(new DeserializedMessage(CreateRawMessage(null), _type));

        return ValueTask.FromResult(new DeserializedMessage(CreateRawMessage(messageStream), _type));
    }

    /// <inheritdoc cref="IMessageDeserializer.GetCompatibleSerializer" />
    public IMessageSerializer GetCompatibleSerializer() => new RawMessageSerializer();

    private object CreateRawMessage(Stream? content) => Activator.CreateInstance(_type, content)!;
}
