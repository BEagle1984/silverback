// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.IO;
using System.Threading.Tasks;
using Shouldly;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Serialization;
using Silverback.Tests.Types;
using Silverback.Tests.Types.Domain;
using Silverback.Util;
using Xunit;

namespace Silverback.Tests.Integration.Newtonsoft.Messaging.Serialization;

public class NewtonsoftJsonMessageSerializerTests
{
    [Fact]
    public async Task SerializeAsync_ShouldSerialize()
    {
        TestEventOne message = new() { Content = "the message" };
        MessageHeaderCollection headers = [];

        NewtonsoftJsonMessageSerializer serializer = new();

        Stream? serialized = await serializer.SerializeAsync(message, headers, TestProducerEndpoint.GetDefault());

        byte[] expected = "{\"Content\":\"the message\"}"u8.ToArray();
        serialized.ReadAll().ShouldBe(expected);
    }

    [Fact]
    public async Task SerializeAsync_ShouldResetStreamPosition()
    {
        TestEventOne message = new() { Content = "the message" };
        NewtonsoftJsonMessageSerializer serializer = new();

        Stream? serialized = await serializer.SerializeAsync(message, [], TestProducerEndpoint.GetDefault());

        serialized.ShouldNotBeNull();
        serialized.Position.ShouldBe(0);
    }

    [Theory]
    [InlineData(MessageEncoding.Default)]
    [InlineData(MessageEncoding.ASCII)]
    [InlineData(MessageEncoding.UTF8)]
    [InlineData(MessageEncoding.UTF32)]
    [InlineData(MessageEncoding.Unicode)]
    public async Task SerializeAsync_ShouldUseConfiguredEncodingWithoutPreamble(MessageEncoding encoding)
    {
        TestEventOne message = new() { Content = "the message" };
        NewtonsoftJsonMessageSerializer serializer = new(encoding: encoding);

        Stream? serialized = await serializer.SerializeAsync(message, [], TestProducerEndpoint.GetDefault());

        byte[] expected = encoding.ToEncoding().GetBytes("{\"Content\":\"the message\"}");
        serialized.ReadAll().ShouldBe(expected);
    }

    [Fact]
    public async Task SerializeAsync_ShouldAddTypeHeader()
    {
        TestEventOne message = new() { Content = "the message" };
        MessageHeaderCollection headers = [];

        NewtonsoftJsonMessageSerializer serializer = new();

        await serializer.SerializeAsync(message, headers, TestProducerEndpoint.GetDefault());

        headers.GetValue("x-message-type").ShouldBe(typeof(TestEventOne).AssemblyQualifiedName);
    }

    [Fact]
    public async Task SerializeAsync_ShouldNotAddTypeHeader_WhenDisabled()
    {
        TestEventOne message = new() { Content = "the message" };
        MessageHeaderCollection headers = [];

        NewtonsoftJsonMessageSerializer serializer = new(mustSetTypeHeader: false);

        await serializer.SerializeAsync(message, headers, TestProducerEndpoint.GetDefault());

        headers.GetValue("x-message-type").ShouldBeNull();
    }

    [Fact]
    public async Task SerializeAsync_ByteArray_ReturnedUnmodified()
    {
        byte[] messageBytes = "test"u8.ToArray();

        NewtonsoftJsonMessageSerializer serializer = new();

        Stream? serialized = await serializer.SerializeAsync(
            messageBytes,
            [],
            TestProducerEndpoint.GetDefault());

        serialized.ReadAll().ShouldBe(messageBytes);
    }

    [Fact]
    public async Task SerializeAsync_Stream_ReturnedUnmodified()
    {
        MemoryStream stream = new("test"u8.ToArray());

        NewtonsoftJsonMessageSerializer serializer = new();

        Stream? serialized = await serializer.SerializeAsync(
            stream,
            [],
            TestProducerEndpoint.GetDefault());

        serialized.ShouldBeSameAs(stream);
    }

    [Fact]
    public async Task SerializeAsync_NullMessage_NullReturned()
    {
        NewtonsoftJsonMessageSerializer serializer = new();

        Stream? serialized = await serializer
            .SerializeAsync(null, [], TestProducerEndpoint.GetDefault());

        serialized.ShouldBeNull();
    }
}
