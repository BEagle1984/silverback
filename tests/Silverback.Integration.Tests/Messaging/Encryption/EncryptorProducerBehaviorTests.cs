// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Encryption;
using Silverback.Messaging.Messages;
using Silverback.Tests.Types;
using Silverback.Tests.Types.Domain;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Encryption;

public class EncryptorProducerBehaviorTests
{
    private static readonly byte[] Key = new byte[32];

    private readonly ISilverbackCryptoStreamFactory _streamFactory = Substitute.For<ISilverbackCryptoStreamFactory>();

    private readonly SilverbackCryptoStream _encryptStream = Substitute.For<SilverbackCryptoStream>();

    public EncryptorProducerBehaviorTests()
    {
        _streamFactory.GetEncryptStream(Arg.Any<Stream>(), Arg.Any<IEncryptionSettings>()).Returns(_encryptStream);
    }

    [Fact]
    public async Task HandleAsync_ShouldReplaceRawMessageWithEncryptStreamAndSetKeyIdentifierHeader_WhenKeyIdentifierIsSet()
    {
        SymmetricEncryptionSettings settings = new() { Key = Key, KeyIdentifier = "key-1" };
        MemoryStream rawMessage = new([0x1, 0x2, 0x3]);
        OutboundEnvelope envelope = CreateEnvelope(rawMessage, settings);

        IOutboundEnvelope? result = await HandleAsync(envelope);

        result.ShouldNotBeNull();
        result.RawMessage.ShouldBeSameAs(_encryptStream);
        result.Headers.GetValue(DefaultMessageHeaders.EncryptionKeyId).ShouldBe("key-1");
        _streamFactory.Received(1).GetEncryptStream(rawMessage, settings);
    }

    [Fact]
    public async Task HandleAsync_ShouldNotSetKeyIdentifierHeader_WhenKeyIdentifierIsNotSet()
    {
        SymmetricEncryptionSettings settings = new() { Key = Key };
        MemoryStream rawMessage = new([0x1, 0x2, 0x3]);
        OutboundEnvelope envelope = CreateEnvelope(rawMessage, settings);

        IOutboundEnvelope? result = await HandleAsync(envelope);

        result.ShouldNotBeNull();
        result.RawMessage.ShouldBeSameAs(_encryptStream);
        result.Headers.Contains(DefaultMessageHeaders.EncryptionKeyId).ShouldBeFalse();
    }

    [Fact]
    public async Task HandleAsync_ShouldNotSetKeyIdentifierHeader_WhenNotSymmetricEncryption()
    {
        IEncryptionSettings settings = Substitute.For<IEncryptionSettings>();
        MemoryStream rawMessage = new([0x1, 0x2, 0x3]);
        OutboundEnvelope envelope = CreateEnvelope(rawMessage, settings);

        IOutboundEnvelope? result = await HandleAsync(envelope);

        result.ShouldNotBeNull();
        result.RawMessage.ShouldBeSameAs(_encryptStream);
        result.Headers.Contains(DefaultMessageHeaders.EncryptionKeyId).ShouldBeFalse();
        _streamFactory.Received(1).GetEncryptStream(rawMessage, settings);
    }

    [Fact]
    public async Task HandleAsync_ShouldNotEncrypt_WhenEncryptionIsNotConfigured()
    {
        MemoryStream rawMessage = new([0x1, 0x2, 0x3]);
        OutboundEnvelope envelope = CreateEnvelope(rawMessage, null);

        IOutboundEnvelope? result = await HandleAsync(envelope);

        result.ShouldNotBeNull();
        result.RawMessage.ShouldBeSameAs(rawMessage);
        _streamFactory.ReceivedCalls().ShouldBeEmpty();
    }

    [Fact]
    public async Task HandleAsync_ShouldNotEncrypt_WhenRawMessageIsNull()
    {
        OutboundEnvelope envelope = CreateEnvelope(null, new SymmetricEncryptionSettings { Key = Key, KeyIdentifier = "key-1" });

        IOutboundEnvelope? result = await HandleAsync(envelope);

        result.ShouldNotBeNull();
        result.RawMessage.ShouldBeNull();
        result.Headers.Contains(DefaultMessageHeaders.EncryptionKeyId).ShouldBeFalse();
        _streamFactory.ReceivedCalls().ShouldBeEmpty();
    }

    private static OutboundEnvelope CreateEnvelope(Stream? rawMessage, IEncryptionSettings? settings) =>
        new(
            new TestEventOne(),
            null,
            new TestProducerEndpointConfiguration("topic1")
            {
                Encryption = settings
            },
            Substitute.For<IProducer>())
        {
            RawMessage = rawMessage
        };

    private async Task<IOutboundEnvelope?> HandleAsync(IOutboundEnvelope envelope)
    {
        IOutboundEnvelope? result = null;

        await new EncryptorProducerBehavior(_streamFactory).HandleAsync(
            new ProducerPipelineContext(
                envelope,
                Substitute.For<IProducer>(),
                [],
                (_, _) => ValueTask.CompletedTask,
                Substitute.For<IServiceProvider>()),
            (context, _) =>
            {
                result = context.Envelope;
                return default;
            },
            CancellationToken.None);

        return result;
    }
}
