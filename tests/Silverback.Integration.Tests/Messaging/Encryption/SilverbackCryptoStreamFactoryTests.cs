// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.IO;
using System.Linq;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Encryption;
using Silverback.Util;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Encryption;

public class SilverbackCryptoStreamFactoryTests
{
    private static readonly byte[] Key = [.. Enumerable.Range(1, 32).Select(n => (byte)n)];

    [Fact]
    public void GetEncryptStream_ShouldReturnSymmetricEncryptStream_WhenSymmetricSettings()
    {
        SilverbackCryptoStreamFactory factory = new();

        using SilverbackCryptoStream stream = factory.GetEncryptStream(
            new MemoryStream([0x1, 0x2, 0x3]),
            new SymmetricEncryptionSettings { Key = Key });

        stream.ShouldBeOfType<SymmetricEncryptStream>();
    }

    [Fact]
    public void GetEncryptStream_ShouldThrow_WhenSettingsTypeIsNotSupported()
    {
        SilverbackCryptoStreamFactory factory = new();

        Action act = () => factory.GetEncryptStream(new MemoryStream(), Substitute.For<IEncryptionSettings>());

        act.ShouldThrow<ArgumentOutOfRangeException>().ParamName.ShouldBe("settings");
    }

    [Fact]
    public void GetDecryptStream_ShouldReturnSymmetricDecryptStream_WhenSymmetricSettings()
    {
        SilverbackCryptoStreamFactory factory = new();
        using SymmetricEncryptStream encryptStream = new(new MemoryStream([0x1, 0x2, 0x3]), new SymmetricEncryptionSettings { Key = Key });

        using SilverbackCryptoStream stream = factory.GetDecryptStream(
            new MemoryStream(encryptStream.ReadAll()!),
            new SymmetricDecryptionSettings { Key = Key });

        stream.ShouldBeOfType<SymmetricDecryptStream>();
        stream.ReadAll().ShouldBe([0x1, 0x2, 0x3]);
    }

    [Fact]
    public void GetDecryptStream_ShouldPassKeyIdentifierToKeyProvider()
    {
        SilverbackCryptoStreamFactory factory = new();
        string? receivedKeyIdentifier = null;

        using SilverbackCryptoStream stream = factory.GetDecryptStream(
            new MemoryStream(),
            new SymmetricDecryptionSettings
            {
                KeyProvider = keyIdentifier =>
                {
                    receivedKeyIdentifier = keyIdentifier;
                    return Key;
                }
            },
            "key-1");

        receivedKeyIdentifier.ShouldBe("key-1");
    }

    [Fact]
    public void GetDecryptStream_ShouldThrow_WhenSettingsTypeIsNotSupported()
    {
        SilverbackCryptoStreamFactory factory = new();

        Action act = () => factory.GetDecryptStream(new MemoryStream(), Substitute.For<IDecryptionSettings>());

        act.ShouldThrow<ArgumentOutOfRangeException>().ParamName.ShouldBe("settings");
    }
}
