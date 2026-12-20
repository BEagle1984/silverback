// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.IO;
using System.Threading.Tasks;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Serialization;
using Silverback.Util;

namespace Silverback.Messaging.BinaryMessages;

/// <summary>
///     Wraps the consumed bytes stream into an instance of <typeparamref name="TModel" />.
/// </summary>
/// <typeparam name="TModel">
///     The type of the <see cref="IBinaryMessage" /> implementation.
/// </typeparam>
public sealed class BinaryMessageDeserializer<TModel> : IBinaryMessageDeserializer
    where TModel : IBinaryMessage, new()
{
    private readonly Type _type = typeof(TModel);

    /// <inheritdoc cref="IMessageDeserializer.RequireHeaders" />
    public bool RequireHeaders => false;

    /// <inheritdoc cref="IMessageDeserializer.DeserializeAsync" />
    public ValueTask<DeserializedMessage> DeserializeAsync(
        Stream? messageStream,
        MessageHeaderCollection headers,
        ConsumerEndpoint endpoint)
    {
        Check.NotNull(headers);
        Check.NotNull(endpoint);

        Type type = SerializationHelper.GetTypeFromHeaders(headers, _type);

        TModel binaryMessage = type == _type ? new TModel() : (TModel)Activator.CreateInstance(type)!;
        binaryMessage.Content = messageStream;

        return ValueTask.FromResult(new DeserializedMessage(binaryMessage, type));
    }

    /// <inheritdoc cref="IMessageDeserializer.GetCompatibleSerializer" />
    public IMessageSerializer GetCompatibleSerializer() => new BinaryMessageSerializer();
}
