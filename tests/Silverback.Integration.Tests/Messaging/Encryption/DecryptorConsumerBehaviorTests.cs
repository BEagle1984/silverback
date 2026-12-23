// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using NSubstitute;
using Shouldly;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Encryption;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Sequences.Chunking;
using Silverback.Tests.Types;
using Silverback.Util;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Encryption;

public class DecryptorConsumerBehaviorTests
{
    private static readonly byte[] Key = new byte[32];

    private readonly ISilverbackCryptoStreamFactory _streamFactory = Substitute.For<ISilverbackCryptoStreamFactory>();

    private readonly SilverbackCryptoStream _decryptStream = Substitute.For<SilverbackCryptoStream>();

    public DecryptorConsumerBehaviorTests()
    {
        _streamFactory.GetDecryptStream(Arg.Any<Stream>(), Arg.Any<IDecryptionSettings>(), Arg.Any<string?>()).Returns(_decryptStream);
    }

    [Fact]
    public async Task HandleAsync_ShouldReplaceRawMessageWithDecryptStream()
    {
        IDecryptionSettings settings = Substitute.For<IDecryptionSettings>();
        MemoryStream rawMessage = new([0x1, 0x2, 0x3]);
        InboundEnvelope envelope = CreateEnvelope(rawMessage, settings);

        IInboundEnvelope? result = await HandleAsync(envelope);

        result.ShouldNotBeNull();
        result.RawMessage.ShouldBeSameAs(_decryptStream);
        _streamFactory.Received(1).GetDecryptStream(rawMessage, settings);
    }

    [Fact]
    public async Task HandleAsync_ShouldPassKeyIdentifierFromHeader_WhenKeyProviderIsSet()
    {
        SymmetricDecryptionSettings settings = new() { KeyProvider = _ => Key };
        MemoryStream rawMessage = new([0x1, 0x2, 0x3]);
        InboundEnvelope envelope = CreateEnvelope(
            rawMessage,
            settings,
            new MessageHeader(DefaultMessageHeaders.EncryptionKeyId, "key-1"));

        IInboundEnvelope? result = await HandleAsync(envelope);

        result.ShouldNotBeNull();
        result.RawMessage.ShouldBeSameAs(_decryptStream);
        _streamFactory.Received(1).GetDecryptStream(rawMessage, settings, "key-1");
    }

    [Fact]
    public async Task HandleAsync_ShouldIgnoreKeyIdentifierHeader_WhenKeyProviderIsNotSet()
    {
        SymmetricDecryptionSettings settings = new() { Key = Key };
        MemoryStream rawMessage = new([0x1, 0x2, 0x3]);
        InboundEnvelope envelope = CreateEnvelope(
            rawMessage,
            settings,
            new MessageHeader(DefaultMessageHeaders.EncryptionKeyId, "key-1"));

        IInboundEnvelope? result = await HandleAsync(envelope);

        result.ShouldNotBeNull();
        result.RawMessage.ShouldBeSameAs(_decryptStream);
        _streamFactory.Received(1).GetDecryptStream(rawMessage, settings);
    }

    [Fact]
    public async Task HandleAsync_ShouldNotDecrypt_WhenEncryptionIsNotConfigured()
    {
        MemoryStream rawMessage = new([0x1, 0x2, 0x3]);
        InboundEnvelope envelope = CreateEnvelope(rawMessage, null);

        IInboundEnvelope? result = await HandleAsync(envelope);

        result.ShouldNotBeNull();
        result.RawMessage.ShouldBeSameAs(rawMessage);
        _streamFactory.ReceivedCalls().ShouldBeEmpty();
    }

    [Fact]
    public async Task HandleAsync_ShouldNotDecrypt_WhenRawMessageIsNull()
    {
        InboundEnvelope envelope = CreateEnvelope(null, new SymmetricDecryptionSettings { Key = Key });

        IInboundEnvelope? result = await HandleAsync(envelope);

        result.ShouldNotBeNull();
        result.RawMessage.ShouldBeNull();
        _streamFactory.ReceivedCalls().ShouldBeEmpty();
    }

    [Fact]
    public async Task HandleAsync_ShouldDecryptAssembledMessageAtOnce()
    {
        SilverbackCryptoStreamFactory streamFactory = new();
        byte[]? encryptedContent = await streamFactory
            .GetEncryptStream(new MemoryStream([0x7, 0x8]), new SymmetricEncryptionSettings { Key = Key })
            .ReadAllAsync();
        InboundEnvelope envelope = CreateEnvelope(
            new MemoryStream(encryptedContent.ShouldNotBeNull()),
            new SymmetricDecryptionSettings { Key = Key });

        IInboundEnvelope? result = await HandleAsync(envelope, streamFactory, true);

        result.ShouldNotBeNull();
        result.RawMessage.ShouldNotBeNull();
        result.RawMessage.CanSeek.ShouldBeTrue();
        result.RawMessage.Position.ShouldBe(0);
        (await result.RawMessage.ReadAllAsync()).ShouldBe([0x7, 0x8]);
    }

    [Fact]
    public async Task HandleAsync_ShouldNotTurnEmptyContentIntoNullMessage_WhenMessageIsAssembled()
    {
        // The initialization vector alone
        InboundEnvelope envelope = CreateEnvelope(new MemoryStream(new byte[16]), new SymmetricDecryptionSettings { Key = Key });

        IInboundEnvelope? result = await HandleAsync(envelope, new SilverbackCryptoStreamFactory(), true);

        // The deserializers take an empty seekable stream for a null message, unlike the decrypted content of the other messages
        result.ShouldNotBeNull();
        result.RawMessage.ShouldNotBeNull();
        result.RawMessage.CanSeek.ShouldBeFalse();
        (await result.RawMessage.ReadAllAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task HandleAsync_ShouldKeepReceivedContent_WhenAssembledMessageCannotBeDecrypted()
    {
        // The initialization vector followed by an incomplete block
        MemoryStream rawMessage = new(new byte[21]);
        InboundEnvelope envelope = CreateEnvelope(rawMessage, new SymmetricDecryptionSettings { Key = Key });

        await Should.ThrowAsync<CryptographicException>(() => HandleAsync(envelope, new SilverbackCryptoStreamFactory(), true));

        envelope.RawMessage.ShouldBeSameAs(rawMessage);
    }

    private static InboundEnvelope CreateEnvelope(Stream? rawMessage, IDecryptionSettings? settings, params MessageHeader[] headers) =>
        new(
            rawMessage,
            headers,
            new TestConsumerEndpointConfiguration("topic1")
            {
                Encryption = settings
            }.GetDefaultEndpoint(),
            Substitute.For<IConsumer>(),
            new TestOffset());

    private static async Task<IInboundEnvelope?> HandleAsync(
        IInboundEnvelope envelope,
        ISilverbackCryptoStreamFactory streamFactory,
        bool isAssembledMessage)
    {
        IInboundEnvelope? result = null;
        ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(envelope);

        if (isAssembledMessage)
        {
            context.ChunkedMessage = new BufferedChunkedMessage(
                new ChunkedMessageKey("topic1", "key"),
                2,
                context,
                Substitute.For<ISilverbackLogger>());
        }

        await new DecryptorConsumerBehavior(streamFactory).HandleAsync(
            context,
            (handledContext, _) =>
            {
                result = handledContext.Envelope;
                return default;
            },
            CancellationToken.None);

        return result;
    }

    private Task<IInboundEnvelope?> HandleAsync(IInboundEnvelope envelope) => HandleAsync(envelope, _streamFactory, false);
}
