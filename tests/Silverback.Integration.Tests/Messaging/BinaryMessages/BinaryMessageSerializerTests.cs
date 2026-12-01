// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Shouldly;
using Silverback.Messaging.BinaryMessages;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Serialization;
using Silverback.Tests.Types;
using Silverback.Tests.Types.Domain;
using Silverback.Util;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.BinaryMessages;

public class BinaryMessageSerializerTests
{
    [Fact]
    public async Task SerializeAsync_ShouldAddTypeHeader()
    {
        BinaryMessage message = new() { Content = BytesUtil.GetRandomStream() };
        MessageHeaderCollection headers = [];

        BinaryMessageSerializer serializer = new();

        await serializer.SerializeAsync(message, headers, TestProducerEndpoint.GetDefault());

        string? typeHeaderValue = headers["x-message-type"];
        typeHeaderValue.ShouldNotBeNullOrEmpty();
        typeHeaderValue.ShouldStartWith("Silverback.Messaging.Messages.BinaryMessage, Silverback.Integration,");
    }

    [Fact]
    public async Task SerializeAsync_ShouldNotModifyStream()
    {
        MemoryStream messageStream = new(Encoding.UTF8.GetBytes("test"));

        BinaryMessageSerializer serializer = new();

        Stream? serialized = await serializer.SerializeAsync(
            messageStream,
            [],
            TestProducerEndpoint.GetDefault());

        serialized.ShouldBeSameAs(messageStream);
    }

    [Fact]
    public async Task SerializeAsync_ShouldNotModifyByteArray()
    {
        byte[] messageBytes = Encoding.UTF8.GetBytes("test");

        BinaryMessageSerializer serializer = new();

        Stream? serialized = await serializer.SerializeAsync(
            messageBytes,
            [],
            TestProducerEndpoint.GetDefault());

        serialized.ReadAll().ShouldBe(messageBytes);
    }

    [Fact]
    public async Task SerializeAsync_ShouldNotShareByteArray()
    {
        byte[] messageBytes = Encoding.UTF8.GetBytes("test");

        BinaryMessageSerializer serializer = new();

        Stream? serialized = await serializer.SerializeAsync(
            messageBytes,
            [],
            TestProducerEndpoint.GetDefault());

        byte[]? producedBytes = serialized.ReadAll();
        producedBytes.ShouldBe(messageBytes);
        producedBytes.ShouldNotBeSameAs(messageBytes);
    }

    [Fact]
    public async Task SerializeAsync_ShouldNotShareBinaryMessageByteArray()
    {
        byte[] messageBytes = Encoding.UTF8.GetBytes("test");
        BinaryMessage message = new(messageBytes);

        Stream? serialized = await new BinaryMessageSerializer().SerializeAsync(message, [], TestProducerEndpoint.GetDefault());

        byte[]? producedBytes = serialized.ReadAll();
        producedBytes.ShouldBe(messageBytes);
        producedBytes.ShouldNotBeSameAs(messageBytes);
    }

    [Fact]
    public async Task SerializeAsync_ShouldReturnBinaryMessageContent()
    {
        BinaryMessage message = new() { Content = BytesUtil.GetRandomStream() };
        MessageHeaderCollection headers = [];

        Stream? result = await new BinaryMessageSerializer().SerializeAsync(message, headers, TestProducerEndpoint.GetDefault());

        result.ShouldBeSameAs(message.Content);
    }

    [Fact]
    public async Task SerializeAsync_ShouldReturnCustomBinaryMessageContent()
    {
        InheritedBinaryMessage message = new() { Content = BytesUtil.GetRandomStream() };
        MessageHeaderCollection headers = [];

        Stream? result = await new BinaryMessageSerializer().SerializeAsync(message, headers, TestProducerEndpoint.GetDefault());

        result.ShouldBeSameAs(message.Content);
    }

    [Fact]
    public async Task SerializeAsync_ShouldThrow_WhenNotBinaryMessage()
    {
        TestEventOne message = new() { Content = "hey!" };
        MessageHeaderCollection headers = [];

        Func<Task> act = async () => await new BinaryMessageSerializer().SerializeAsync(message, headers, TestProducerEndpoint.GetDefault());

        await act.ShouldThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task SerializeAsync_ShouldReturnNull_WhenMessageNull()
    {
        Stream? result = await new BinaryMessageSerializer().SerializeAsync(
            null,
            [],
            TestProducerEndpoint.GetDefault());

        result.ShouldBeNull();
    }

    [Fact]
    public async Task SerializeAsync_ShouldReturnNull_WhenMessageNullRegardlessOfHardcodedType()
    {
        Stream? serialized = await new BinaryMessageSerializer()
            .SerializeAsync(null, [], TestProducerEndpoint.GetDefault());

        serialized.ShouldBeNull();
    }

    [Fact]
    public void Equals_ShouldReturnTrue_WhenSameInstance()
    {
        BinaryMessageSerializer serializer1 = new();
        BinaryMessageSerializer serializer2 = serializer1;

        serializer1.Equals(serializer2).ShouldBeTrue();
        serializer1.Equals((object)serializer2).ShouldBeTrue();
    }

    [Fact]
    public void Equals_ShouldReturnTrue_WhenSameSettings()
    {
        BinaryMessageSerializer serializer1 = new();
        BinaryMessageSerializer serializer2 = new();

        bool result = Equals(serializer1, serializer2);

        result.ShouldBeTrue();
    }

    [Fact]
    [SuppressMessage("ReSharper", "SuspiciousTypeConversion.Global", Justification = "Test code")]
    public void Equals_ShouldReturnFalse_WhenDifferentType()
    {
        BinaryMessageSerializer serializer1 = new();
        RawMessageSerializer serializer2 = new();

        bool result = Equals(serializer1, serializer2);

        result.ShouldBeFalse();
    }

    [Fact]
    [SuppressMessage("Maintainability", "CA1508:Avoid dead conditional code", Justification = "Test code")]
    public void Equals_ShouldReturnFalse_WhenOtherIsNull()
    {
        BinaryMessageSerializer serializer = new();

        serializer.Equals(null).ShouldBeFalse();
        serializer.Equals((object?)null).ShouldBeFalse();
    }

    [Fact]
    public void GetHashCode_ShouldReturnSameValue_WhenEqual()
    {
        BinaryMessageSerializer serializer1 = new();
        BinaryMessageSerializer serializer2 = new();

        serializer1.GetHashCode().ShouldBe(serializer2.GetHashCode());
    }

    private sealed class InheritedBinaryMessage : BinaryMessage;
}
