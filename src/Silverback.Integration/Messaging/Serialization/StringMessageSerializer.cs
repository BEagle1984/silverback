// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Silverback.Messaging.Messages;
using Silverback.Util;

namespace Silverback.Messaging.Serialization;

/// <summary>
///     Serializes a simple <see cref="string" />.
/// </summary>
public sealed class StringMessageSerializer : IMessageSerializer
{
    private readonly Encoding _encoding;

    /// <summary>
    ///     Initializes a new instance of the <see cref="StringMessageSerializer" /> class.
    /// </summary>
    /// <param name="encoding">
    ///     The message encoding. The default is UTF8.
    /// </param>
    public StringMessageSerializer(MessageEncoding? encoding = null)
    {
        Encoding = encoding ?? MessageEncoding.UTF8;
        _encoding = Encoding.ToEncoding();
    }

    /// <summary>
    ///     Gets the message encoding. The default is UTF8.
    /// </summary>
    public MessageEncoding Encoding { get; }

    /// <inheritdoc cref="IMessageSerializer.SerializeAsync" />
    [SuppressMessage("", "CA2000", Justification = "MemoryStream is returned")]
    public ValueTask<Stream?> SerializeAsync(object? message, MessageHeaderCollection headers, ProducerEndpoint endpoint)
    {
        Check.NotNull(headers);
        Check.NotNull(endpoint);

        if (message == null)
            return ValueTask.FromResult<Stream?>(null);

        if (message is not StringMessage stringMessage)
            throw new ArgumentException("The message must be a StringMessage.", nameof(message));

        if (stringMessage.Content == null)
            return ValueTask.FromResult<Stream?>(null);

        return ValueTask.FromResult<Stream?>(new OwnedReadOnlyMemoryStream(_encoding.GetBytes(stringMessage.Content)));
    }
}
