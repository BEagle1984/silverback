// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using Silverback.Messaging.Encryption;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Encryption;

public class SilverbackCryptoStreamTests
{
    [Theory]
    [InlineData(CryptoStreamMode.Read, true, false)]
    [InlineData(CryptoStreamMode.Write, false, true)]
    public void CanReadAndCanWrite_ShouldReturnCryptoStreamCapabilities(CryptoStreamMode mode, bool canRead, bool canWrite)
    {
        using TestCryptoStream stream = new(new MemoryStream(), mode);

        stream.CanRead.ShouldBe(canRead);
        stream.CanWrite.ShouldBe(canWrite);
        stream.CanSeek.ShouldBeFalse();
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The action is invoked before the disposal")]
    public void Length_ShouldThrow()
    {
        using TestCryptoStream stream = new(new MemoryStream(), CryptoStreamMode.Read);

        Action act = () => _ = stream.Length;

        act.ShouldThrow<NotSupportedException>();
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The action is invoked before the disposal")]
    public void Position_ShouldThrow_WhenGetting()
    {
        using TestCryptoStream stream = new(new MemoryStream(), CryptoStreamMode.Read);

        Action act = () => _ = stream.Position;

        act.ShouldThrow<NotSupportedException>();
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The action is invoked before the disposal")]
    public void Position_ShouldThrow_WhenSetting()
    {
        using TestCryptoStream stream = new(new MemoryStream(), CryptoStreamMode.Read);

        Action act = () => stream.Position = 0;

        act.ShouldThrow<NotSupportedException>();
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The action is invoked before the disposal")]
    public void Seek_ShouldThrow()
    {
        using TestCryptoStream stream = new(new MemoryStream(), CryptoStreamMode.Read);

        Action act = () => stream.Seek(0, SeekOrigin.Begin);

        act.ShouldThrow<NotSupportedException>();
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The action is invoked before the disposal")]
    public void SetLength_ShouldThrow()
    {
        using TestCryptoStream stream = new(new MemoryStream(), CryptoStreamMode.Read);

        Action act = () => stream.SetLength(0);

        act.ShouldThrow<NotSupportedException>();
    }

    [Fact]
    public void Write_ShouldWriteTransformedBytesToInnerStream()
    {
        MemoryStream innerStream = new();
        using TestCryptoStream stream = new(innerStream, CryptoStreamMode.Write);

        stream.Write("abc"u8.ToArray(), 0, 3);

        innerStream.ToArray().ShouldBe("YWJj"u8.ToArray());
    }

    [Fact]
    [SuppressMessage("Performance", "CA1835:Prefer the memory-based overloads of WriteAsync", Justification = "The byte[] overload is the one under test")]
    public async Task WriteAsync_ShouldWriteTransformedBytesToInnerStream_WhenWritingByteArray()
    {
        MemoryStream innerStream = new();
        await using TestCryptoStream stream = new(innerStream, CryptoStreamMode.Write);

        await stream.WriteAsync("abc"u8.ToArray(), 0, 3, CancellationToken.None);

        innerStream.ToArray().ShouldBe("YWJj"u8.ToArray());
    }

    [Fact]
    public async Task WriteAsync_ShouldWriteTransformedBytesToInnerStream_WhenWritingMemory()
    {
        MemoryStream innerStream = new();
        await using TestCryptoStream stream = new(innerStream, CryptoStreamMode.Write);

        await stream.WriteAsync("abc"u8.ToArray().AsMemory(), CancellationToken.None);

        innerStream.ToArray().ShouldBe("YWJj"u8.ToArray());
    }

    [Fact]
    public void Flush_ShouldFlushInnerStream()
    {
        FlushCountingStream innerStream = new();
        using TestCryptoStream stream = new(innerStream, CryptoStreamMode.Write);

        stream.Flush();

        innerStream.FlushCount.ShouldBe(1);
    }

    [Fact]
    public async Task FlushAsync_ShouldFlushInnerStream()
    {
        FlushCountingStream innerStream = new();
        await using TestCryptoStream stream = new(innerStream, CryptoStreamMode.Write);

        await stream.FlushAsync(CancellationToken.None);

        innerStream.FlushAsyncCount.ShouldBe(1);
    }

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

    private sealed class FlushCountingStream : MemoryStream
    {
        public int FlushCount { get; private set; }

        public int FlushAsyncCount { get; private set; }

        public override void Flush()
        {
            FlushCount++;
            base.Flush();
        }

        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            FlushAsyncCount++;
            return base.FlushAsync(cancellationToken);
        }
    }
}
