// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Encryption;
using Silverback.Messaging.Serialization;
using Silverback.Testing;
using Silverback.Tests.Types;
using Xunit;

namespace Silverback.Tests.Integration.Testing.Testing;

public class ProducerEndpointConfigurationBuilderMirroringExtensionsTests
{
    private const string NoKeyErrorMessage =
        "Cannot mirror the decryption settings of the consumer endpoint 'consumer1 (topic1)', " +
        "since its key provider doesn't return a key for a null key identifier. " +
        "Use GetProducer to create a producer that encrypts the messages calling EncryptUsingAes(key, keyIdentifier).";

    [Fact]
    public void MirrorConsumerEndpoint_ShouldSetCompatibleSerializerWithoutEncryption_WhenConsumerDoesNotDecrypt()
    {
        IMessageSerializer serializer = Substitute.For<IMessageSerializer>();
        IMessageDeserializer deserializer = Substitute.For<IMessageDeserializer>();
        deserializer.GetCompatibleSerializer().Returns(serializer);
        TestConsumerEndpointConfiguration consumerConfiguration = new("topic1")
        {
            Deserializer = deserializer
        };
        TestProducerEndpointConfigurationBuilder<object> builder = new(Substitute.For<IServiceProvider>());

        builder.MirrorConsumerEndpoint(consumerConfiguration);

        TestProducerEndpointConfiguration configuration = builder.Build();
        configuration.Serializer.ShouldBeSameAs(serializer);
        configuration.Encryption.ShouldBeNull();
    }

    [Fact]
    public void MirrorConsumerEndpoint_ShouldEncryptWithConsumerSymmetricSettings()
    {
        byte[] key = BytesUtil.GetRandomBytes(32);
        byte[] initializationVector = BytesUtil.GetRandomBytes(16);
        TestConsumerEndpointConfiguration consumerConfiguration = new("topic1")
        {
            Encryption = new SymmetricDecryptionSettings
            {
                AlgorithmName = "Rijndael",
                BlockSize = 128,
                FeedbackSize = 8,
                InitializationVector = initializationVector,
                Key = key,
                CipherMode = CipherMode.CFB,
                PaddingMode = PaddingMode.ISO10126
            }
        };
        TestProducerEndpointConfigurationBuilder<object> builder = new(Substitute.For<IServiceProvider>());

        builder.MirrorConsumerEndpoint(consumerConfiguration);

        builder.Build().Encryption.ShouldBe(
            new SymmetricEncryptionSettings
            {
                AlgorithmName = "Rijndael",
                BlockSize = 128,
                FeedbackSize = 8,
                InitializationVector = initializationVector,
                Key = key,
                CipherMode = CipherMode.CFB,
                PaddingMode = PaddingMode.ISO10126
            });
    }

    [Fact]
    public void MirrorConsumerEndpoint_ShouldEncryptWithKeyReturnedByKeyProviderForNullKeyIdentifier()
    {
        byte[] key = BytesUtil.GetRandomBytes(32);
        List<string?> requestedKeyIdentifiers = [];
        TestConsumerEndpointConfiguration consumerConfiguration = new("topic1")
        {
            Encryption = new SymmetricDecryptionSettings
            {
                KeyProvider = keyIdentifier =>
                {
                    requestedKeyIdentifiers.Add(keyIdentifier);
                    return key;
                }
            }
        };
        TestProducerEndpointConfigurationBuilder<object> builder = new(Substitute.For<IServiceProvider>());

        builder.MirrorConsumerEndpoint(consumerConfiguration);

        SymmetricEncryptionSettings encryptionSettings = builder.Build().Encryption.ShouldBeOfType<SymmetricEncryptionSettings>();
        encryptionSettings.Key.ShouldBeSameAs(key);
        encryptionSettings.KeyIdentifier.ShouldBeNull();
        requestedKeyIdentifiers.ShouldBe([null]);
    }

    [Fact]
    public void MirrorConsumerEndpoint_ShouldThrow_WhenKeyProviderThrows()
    {
        InvalidOperationException keyProviderException = new("unknown key");
        TestConsumerEndpointConfiguration consumerConfiguration = new("topic1")
        {
            FriendlyName = "consumer1",
            Encryption = new SymmetricDecryptionSettings
            {
                KeyProvider = _ => throw keyProviderException
            }
        };
        TestProducerEndpointConfigurationBuilder<object> builder = new(Substitute.For<IServiceProvider>());

        InvalidOperationException exception = Should.Throw<InvalidOperationException>(() => builder.MirrorConsumerEndpoint(consumerConfiguration));

        exception.Message.ShouldBe(NoKeyErrorMessage);
        exception.InnerException.ShouldBeSameAs(keyProviderException);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MirrorConsumerEndpoint_ShouldThrow_WhenNoKeyIsAvailableForNullKeyIdentifier(bool hasKeyProvider)
    {
        Func<string?, byte[]>? keyProvider = null;

        if (hasKeyProvider)
        {
            keyProvider = Substitute.For<Func<string?, byte[]>>();
            keyProvider.Invoke(null).Returns((byte[]?)null);
        }

        // Not validated, since a validated configuration would require either a key or a key provider
        TestConsumerEndpointConfiguration consumerConfiguration = new("topic1")
        {
            FriendlyName = "consumer1",
            Encryption = new SymmetricDecryptionSettings
            {
                KeyProvider = keyProvider
            }
        };
        TestProducerEndpointConfigurationBuilder<object> builder = new(Substitute.For<IServiceProvider>());

        InvalidOperationException exception = Should.Throw<InvalidOperationException>(() => builder.MirrorConsumerEndpoint(consumerConfiguration));

        exception.Message.ShouldBe(NoKeyErrorMessage);
        exception.InnerException.ShouldBeNull();
    }

    [Fact]
    public void MirrorConsumerEndpoint_ShouldThrow_WhenDecryptionSettingsAreNotSupported()
    {
        TestConsumerEndpointConfiguration consumerConfiguration = new("topic1")
        {
            FriendlyName = "consumer1",
            Encryption = new UnsupportedDecryptionSettings()
        };
        TestProducerEndpointConfigurationBuilder<object> builder = new(Substitute.For<IServiceProvider>());

        NotSupportedException exception = Should.Throw<NotSupportedException>(() => builder.MirrorConsumerEndpoint(consumerConfiguration));

        exception.Message.ShouldBe(
            "Cannot mirror the decryption settings of the consumer endpoint 'consumer1 (topic1)', " +
            "since UnsupportedDecryptionSettings is not supported. " +
            "Use GetProducer to create a producer that encrypts the messages as expected.");
    }

    private sealed record UnsupportedDecryptionSettings : IDecryptionSettings
    {
        public void Validate()
        {
        }
    }
}
