// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Messages;
using Silverback.Util;

namespace Silverback.Messaging.Encryption;

/// <summary>
///     Decrypts the message according to the <see cref="IDecryptionSettings" />.
/// </summary>
public class DecryptorConsumerBehavior : IConsumerBehavior
{
    private readonly ISilverbackCryptoStreamFactory _streamFactory;

    /// <summary>
    ///     Initializes a new instance of the <see cref="DecryptorConsumerBehavior" /> class.
    /// </summary>
    /// <param name="streamFactory">
    ///     The <see cref="ISilverbackCryptoStreamFactory" />.
    /// </param>
    public DecryptorConsumerBehavior(ISilverbackCryptoStreamFactory streamFactory)
    {
        _streamFactory = streamFactory;
    }

    /// <inheritdoc cref="ISorted.SortIndex" />
    public int SortIndex => BrokerBehaviorsSortIndexes.Consumer.Decryptor;

    /// <inheritdoc cref="IConsumerBehavior.HandleAsync" />
    public async ValueTask HandleAsync(ConsumerPipelineContext context, ConsumerBehaviorHandler next, CancellationToken cancellationToken)
    {
        Check.NotNull(context);
        Check.NotNull(next);

        await DecryptIfNeededAsync(context, cancellationToken).ConfigureAwait(false);

        await next(context, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask DecryptIfNeededAsync(ConsumerPipelineContext context, CancellationToken cancellationToken)
    {
        IInboundEnvelope envelope = context.Envelope;

        if (envelope.Endpoint.Configuration.Encryption == null || envelope.RawMessage == null)
            return;

        string? keyIdentifier = null;

        if (envelope.Endpoint.Configuration.Encryption is SymmetricDecryptionSettings { KeyProvider: not null })
            keyIdentifier = envelope.Headers.GetValue(DefaultMessageHeaders.EncryptionKeyId);

        Stream decryptStream = _streamFactory.GetDecryptStream(envelope.RawMessage, envelope.Endpoint.Configuration.Encryption, keyIdentifier);

        // The content of an assembled message is in memory already. It's decrypted at once, since the stream can't be read again: the move
        // error policy must find the whole content, as received if it can't be decrypted.
        if (context.ChunkedMessage != null)
        {
            MemoryStream decryptedStream = new();
            await decryptStream.CopyToAsync(decryptedStream, cancellationToken).ConfigureAwait(false);

            // The deserializers take an empty seekable stream for a null message, but not the original one, which is already at its end
            if (decryptedStream.Length > 0)
            {
                decryptedStream.Position = 0;
                decryptStream = decryptedStream;
            }
        }

        envelope.RawMessage = decryptStream;
    }
}
