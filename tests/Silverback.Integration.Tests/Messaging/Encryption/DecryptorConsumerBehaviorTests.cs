// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Encryption;
using Silverback.Messaging.Messages;
using Silverback.Tests.Types;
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

    private async Task<IInboundEnvelope?> HandleAsync(IInboundEnvelope envelope)
    {
        IInboundEnvelope? result = null;

        await new DecryptorConsumerBehavior(_streamFactory).HandleAsync(
            ConsumerPipelineContextHelper.CreateSubstitute(envelope, Substitute.For<IServiceProvider>()),
            (context, _) =>
            {
                result = context.Envelope;
                return default;
            },
            CancellationToken.None);

        return result;
    }
}
