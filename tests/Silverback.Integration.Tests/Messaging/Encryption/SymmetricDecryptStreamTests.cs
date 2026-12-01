// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using Silverback.Messaging.Encryption;
using Silverback.Tests.Integration.TestTypes;
using Silverback.Util;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Encryption;

public class SymmetricDecryptStreamTests
{
    private readonly byte[] _clearTextMessage = [0x1, 0x2, 0x3, 0x4, 0x5];

    [Fact]
    public async Task ReadAsync_ShouldDecrypt_WhenUsingAesWithDefaultSettings()
    {
        MemoryStream cypherMessage = new(
        [
            0xa5, 0x32, 0xe6, 0x46, 0xcd, 0xed, 0xc1, 0xeb, 0xc8, 0x0c, 0x74, 0xc0, 0x3e, 0x89, 0xe1, 0x8e,
            0xb5, 0x6a, 0x50, 0x4a, 0xd7, 0x4f, 0x2c, 0x74, 0x1d, 0x0e, 0x63, 0x08, 0x4f, 0x31, 0xbe, 0x2c
        ]);

        SymmetricDecryptStream cryptoStream = new(
            cypherMessage,
            new SymmetricDecryptionSettings
            {
                Key = GenerateKey(256)
            });

        byte[]? result = await cryptoStream.ReadAllAsync();

        result.ShouldNotBeNull();
        result.ShouldBe(_clearTextMessage);
    }

    [Fact]
    public void Read_ShouldDecrypt_WhenUsingAesWithDefaultSettings()
    {
        MemoryStream cypherMessage = new(
        [
            0xa5, 0x32, 0xe6, 0x46, 0xcd, 0xed, 0xc1, 0xeb, 0xc8, 0x0c, 0x74, 0xc0, 0x3e, 0x89, 0xe1, 0x8e,
            0xb5, 0x6a, 0x50, 0x4a, 0xd7, 0x4f, 0x2c, 0x74, 0x1d, 0x0e, 0x63, 0x08, 0x4f, 0x31, 0xbe, 0x2c
        ]);

        SymmetricDecryptStream cryptoStream = new(
            cypherMessage,
            new SymmetricDecryptionSettings
            {
                Key = GenerateKey(256)
            });

        byte[]? result = cryptoStream.ReadAll();

        result.ShouldNotBeNull();
        result.ShouldBe(_clearTextMessage);
    }

    [Fact]
    public async Task ReadAsync_ShouldDecrypt_WhenUsingRijndaelWithCustomSettings()
    {
        MemoryStream cypherMessage = new(
        [
            0xc5, 0x70, 0xbf, 0x56, 0x82, 0xc2, 0x5f, 0x71, 0x53, 0xa2, 0xa3, 0x12, 0xd0, 0x8b, 0x0d, 0x08, 0xa1,
            0xde, 0x65, 0x32, 0xbe, 0x8c, 0xd0, 0xa6, 0x93, 0x75, 0x71, 0x81, 0xaa, 0x6d, 0xb5, 0x56
        ]);

        SymmetricDecryptStream cryptoStream = new(
            cypherMessage,
            new SymmetricDecryptionSettings
            {
                AlgorithmName = "Rijndael",
                BlockSize = 128,
                FeedbackSize = 64,
                Key = GenerateKey(128),
                CipherMode = CipherMode.ECB,
                PaddingMode = PaddingMode.ISO10126
            });

        byte[]? result = await cryptoStream.ReadAllAsync();

        result.ShouldNotBeNull();
        result.ShouldBe(_clearTextMessage);
    }

    [Fact]
    public void Read_ShouldDecrypt_WhenUsingRijndaelWithCustomSettings()
    {
        MemoryStream cypherMessage = new(
        [
            0xc5, 0x70, 0xbf, 0x56, 0x82, 0xc2, 0x5f, 0x71, 0x53, 0xa2, 0xa3, 0x12, 0xd0, 0x8b, 0x0d, 0x08, 0xa1,
            0xde, 0x65, 0x32, 0xbe, 0x8c, 0xd0, 0xa6, 0x93, 0x75, 0x71, 0x81, 0xaa, 0x6d, 0xb5, 0x56
        ]);

        SymmetricDecryptStream cryptoStream = new(
            cypherMessage,
            new SymmetricDecryptionSettings
            {
                AlgorithmName = "Rijndael",
                BlockSize = 128,
                FeedbackSize = 64,
                Key = GenerateKey(128),
                CipherMode = CipherMode.ECB,
                PaddingMode = PaddingMode.ISO10126
            });

        byte[]? result = cryptoStream.ReadAll();

        result.ShouldNotBeNull();
        result.ShouldBe(_clearTextMessage);
    }

    [Fact]
    public async Task ReadAsync_ShouldDecrypt_WhenSpecifyingIV()
    {
        MemoryStream cypherMessage = new(
        [
            0x56, 0xd6, 0xcf, 0x6a, 0x76, 0xf1, 0xe6, 0x78, 0xb6, 0x34, 0x25, 0x81, 0x6f, 0x92, 0x48, 0xe2
        ]);

        SymmetricDecryptStream cryptoStream = new(
            cypherMessage,
            new SymmetricDecryptionSettings
            {
                Key = GenerateKey(256),
                InitializationVector = GenerateKey(128)
            });

        byte[]? result = await cryptoStream.ReadAllAsync();

        result.ShouldNotBeNull();
        result.ShouldBe(_clearTextMessage);
    }

    [Fact]
    public void Read_ShouldDecrypt_WhenSpecifyingIV()
    {
        MemoryStream cypherMessage = new(
        [
            0x56, 0xd6, 0xcf, 0x6a, 0x76, 0xf1, 0xe6, 0x78, 0xb6, 0x34, 0x25, 0x81, 0x6f, 0x92, 0x48, 0xe2
        ]);

        SymmetricDecryptStream cryptoStream = new(
            cypherMessage,
            new SymmetricDecryptionSettings
            {
                Key = GenerateKey(256),
                InitializationVector = GenerateKey(128)
            });

        byte[]? result = cryptoStream.ReadAll();

        result.ShouldNotBeNull();
        result.ShouldBe(_clearTextMessage);
    }

    [Fact]
    public async Task ReadAsync_ShouldDecrypt_WhenIVNotSpecified()
    {
        MemoryStream cypherMessage = new(
        [
            0x6d, 0xda, 0xdb, 0x0c, 0xf2, 0xd9, 0xb3, 0x60, 0x77, 0xcf, 0x69, 0x09, 0x52, 0x24, 0x79, 0x0a, 0x82,
            0x18, 0x01, 0x2f, 0xcb, 0x97, 0x2f, 0xeb, 0x4e, 0x4a, 0x6d, 0x8b, 0xad, 0x69, 0xf6, 0x84
        ]);

        SymmetricDecryptStream cryptoStream = new(
            cypherMessage,
            new SymmetricDecryptionSettings
            {
                Key = GenerateKey(256)
            });

        byte[]? result = await cryptoStream.ReadAllAsync();

        result.ShouldNotBeNull();
        result.ShouldBe(_clearTextMessage);
    }

    [Fact]
    public void Read_ShouldDecrypt_ShouldDecrypt_WhenIVNotSpecified()
    {
        MemoryStream cypherMessage = new(
        [
            0x6d, 0xda, 0xdb, 0x0c, 0xf2, 0xd9, 0xb3, 0x60, 0x77, 0xcf, 0x69, 0x09, 0x52, 0x24, 0x79, 0x0a, 0x82,
            0x18, 0x01, 0x2f, 0xcb, 0x97, 0x2f, 0xeb, 0x4e, 0x4a, 0x6d, 0x8b, 0xad, 0x69, 0xf6, 0x84
        ]);

        SymmetricDecryptStream cryptoStream = new(
            cypherMessage,
            new SymmetricDecryptionSettings
            {
                Key = GenerateKey(256)
            });

        byte[]? result = cryptoStream.ReadAll();

        result.ShouldNotBeNull();
        result.ShouldBe(_clearTextMessage);
    }

    [Fact]
    public async Task ReadAsync_ShouldDecrypt_WhenInnerStreamReturnsOneByteAtATime()
    {
        OneByteAtATimeStream cypherMessage = new(
        [
            0x6d, 0xda, 0xdb, 0x0c, 0xf2, 0xd9, 0xb3, 0x60, 0x77, 0xcf, 0x69, 0x09, 0x52, 0x24, 0x79, 0x0a, 0x82,
            0x18, 0x01, 0x2f, 0xcb, 0x97, 0x2f, 0xeb, 0x4e, 0x4a, 0x6d, 0x8b, 0xad, 0x69, 0xf6, 0x84
        ]);

        SymmetricDecryptStream cryptoStream = new(
            cypherMessage,
            new SymmetricDecryptionSettings
            {
                Key = GenerateKey(256)
            });

        byte[]? result = await cryptoStream.ReadAllAsync();

        result.ShouldNotBeNull();
        result.ShouldBe(_clearTextMessage);
    }

    [Fact]
    public void Read_ShouldDecrypt_WhenInnerStreamReturnsOneByteAtATime()
    {
        OneByteAtATimeStream cypherMessage = new(
        [
            0x6d, 0xda, 0xdb, 0x0c, 0xf2, 0xd9, 0xb3, 0x60, 0x77, 0xcf, 0x69, 0x09, 0x52, 0x24, 0x79, 0x0a, 0x82,
            0x18, 0x01, 0x2f, 0xcb, 0x97, 0x2f, 0xeb, 0x4e, 0x4a, 0x6d, 0x8b, 0xad, 0x69, 0xf6, 0x84
        ]);

        SymmetricDecryptStream cryptoStream = new(
            cypherMessage,
            new SymmetricDecryptionSettings
            {
                Key = GenerateKey(256)
            });

        byte[]? result = cryptoStream.ReadAll();

        result.ShouldNotBeNull();
        result.ShouldBe(_clearTextMessage);
    }

    [Fact]
    public async Task ReadAsync_ShouldReturnEmptyStream_WhenEmptyStream()
    {
        SymmetricDecryptStream cryptoStream = new(
            new MemoryStream(),
            new SymmetricDecryptionSettings
            {
                Key = GenerateKey(256)
            });

        byte[]? result = await cryptoStream.ReadAllAsync();
        result.ShouldBe([]);
    }

    [Fact]
    public void Read_ShouldReturnEmptyStream_WhenEmptyStream()
    {
        SymmetricDecryptStream cryptoStream = new(
            new MemoryStream(),
            new SymmetricDecryptionSettings
            {
                Key = GenerateKey(256)
            });

        byte[]? result = cryptoStream.ReadAll();
        result.ShouldBe([]);
    }

    [Fact]
    public void Read_ShouldDecrypt_WhenUsingKeyProvider()
    {
        byte[] key = GenerateKey(256);
        using SymmetricEncryptStream encryptStream = new(
            new MemoryStream(_clearTextMessage),
            new SymmetricEncryptionSettings { Key = key });
        string? receivedKeyIdentifier = null;

        using SymmetricDecryptStream cryptoStream = new(
            new MemoryStream(encryptStream.ReadAll()!),
            new SymmetricDecryptionSettings
            {
                KeyProvider = keyIdentifier =>
                {
                    receivedKeyIdentifier = keyIdentifier;
                    return key;
                }
            },
            "key-1");

        byte[]? result = cryptoStream.ReadAll();

        result.ShouldBe(_clearTextMessage);
        receivedKeyIdentifier.ShouldBe("key-1");
    }

    [Fact]
    public void Constructor_ShouldThrow_WhenKeyNotSet()
    {
        Action act = () => _ = new SymmetricDecryptStream(new MemoryStream(), new SymmetricDecryptionSettings());

        act.ShouldThrow<InvalidOperationException>().Message.ShouldBe("The encryption key is not set.");
    }

    [Fact]
    public void Dispose_ShouldDisposeInnerStream()
    {
        MemoryStream innerStream = new();
        using DerivedDecryptStream cryptoStream = new(innerStream, new SymmetricDecryptionSettings { Key = GenerateKey(256) });

        cryptoStream.DisposeManagedResources();

        innerStream.CanRead.ShouldBeFalse();
    }

    [Fact]
    public void Dispose_ShouldDisposeCryptoTransform()
    {
        IReadOnlyList<DisposeTrackingCryptoTransform> transforms = DisposeTrackingAes.TrackCreatedTransforms();
        SymmetricDecryptStream cryptoStream = new(
            new MemoryStream(),
            new SymmetricDecryptionSettings
            {
                AlgorithmName = DisposeTrackingAes.AlgorithmName,
                Key = GenerateKey(256)
            });

        cryptoStream.Dispose();

        transforms.ShouldHaveSingleItem().IsDisposed.ShouldBeTrue();
    }

    [Fact]
    public void Dispose_ShouldNotDisposeInnerStream_WhenNotDisposing()
    {
        MemoryStream innerStream = new();
        using DerivedDecryptStream cryptoStream = new(innerStream, new SymmetricDecryptionSettings { Key = GenerateKey(256) });

        cryptoStream.DisposeUnmanagedResources();

        innerStream.CanRead.ShouldBeTrue();
    }

    private static byte[] GenerateKey(int size, int seed = 1) =>
        [.. Enumerable.Range(seed, seed + (size / 8) - 1).Select(n => (byte)n)];

    private sealed class DerivedDecryptStream : SymmetricDecryptStream
    {
        public DerivedDecryptStream(Stream stream, SymmetricDecryptionSettings settings)
            : base(stream, settings)
        {
        }

        // Bypasses Close, which would close the inner stream through the CryptoStream before Dispose(bool) runs
        public void DisposeManagedResources() => Dispose(true);

        // Simulates the call of a finalizer, which must not touch the managed resources
        public void DisposeUnmanagedResources() => Dispose(false);
    }

    private sealed class OneByteAtATimeStream : MemoryStream
    {
        public OneByteAtATimeStream(byte[] buffer)
            : base(buffer)
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, 1));

        public override int Read(Span<byte> buffer) => base.Read(buffer[..Math.Min(buffer.Length, 1)]);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            base.ReadAsync(buffer, offset, Math.Min(count, 1), cancellationToken);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, 1)], cancellationToken);
    }
}
