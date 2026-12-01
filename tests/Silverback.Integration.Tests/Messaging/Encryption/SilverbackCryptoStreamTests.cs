// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.IO;
using System.Security.Cryptography;
using Shouldly;
using Silverback.Messaging.Encryption;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Encryption;

public class SilverbackCryptoStreamTests
{
    [Fact]
    public void Dispose_ShouldDisposeDerivedStream()
    {
        TestCryptoStream stream = new(new MemoryStream(), CryptoStreamMode.Read);

        stream.Dispose();

        stream.DisposedManagedResources.ShouldBeTrue();
    }

    [Fact]
    public void Close_ShouldDisposeDerivedStreamAndCloseInnerStream()
    {
        MemoryStream innerStream = new();
        TestCryptoStream stream = new(innerStream, CryptoStreamMode.Read);

        stream.Close();

        stream.DisposedManagedResources.ShouldBeTrue();
        innerStream.CanRead.ShouldBeFalse();
    }

    [Fact]
    public void Close_ShouldDisposeDerivedStream_WhenClosingCryptoStreamFails()
    {
        TestCryptoStream stream = new(new FailingWriteStream(), CryptoStreamMode.Write);

        // The single byte stays buffered until the final block is written to the inner stream, which fails, when closing
        stream.WriteByte(42);
        Action act = stream.Close;

        act.ShouldThrow<IOException>();
        stream.DisposedManagedResources.ShouldBeTrue();
    }

    private sealed class TestCryptoStream : SilverbackCryptoStream
    {
        public TestCryptoStream(Stream innerStream, CryptoStreamMode mode)
        {
            CryptoStream = new CryptoStream(innerStream, new ToBase64Transform(), mode);
        }

        public bool DisposedManagedResources { get; private set; }

        protected override CryptoStream CryptoStream { get; }

        protected override void Dispose(bool disposing)
        {
            DisposedManagedResources = disposing;
            base.Dispose(disposing);
        }
    }

    private sealed class FailingWriteStream : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count) => throw new IOException("Write failed.");

        public override void Write(ReadOnlySpan<byte> buffer) => throw new IOException("Write failed.");
    }
}
