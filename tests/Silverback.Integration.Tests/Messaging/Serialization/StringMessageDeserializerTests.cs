// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Shouldly;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Serialization;
using Silverback.Tests.Types;
using Silverback.Tests.Types.Domain;
using Silverback.Util;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Serialization;

public class StringMessageDeserializerTests
{
    [Fact]
    public async Task DeserializeAsync_ShouldCorrectlyDeserializeTypedStringMessage()
    {
        StringMessage message = new StringMessage<TestEventOne>("the message");
        MessageHeaderCollection headers = [];

        StringMessageSerializer serializer = new();
        StringMessageDeserializer<StringMessage<TestEventOne>> deserializer = new();

        Stream serialized = (await serializer.SerializeAsync(message, headers, TestProducerEndpoint.GetDefault()))!;

        Encoding.UTF8.GetString(serialized.ReadAll()!).ShouldNotContain("TestEventOne");

        serialized.Position = 0;

        (object? deserialized, _) = await deserializer.DeserializeAsync(serialized, headers, TestConsumerEndpoint.GetDefault());

        StringMessage<TestEventOne> stringMessage = deserialized.ShouldBeOfType<StringMessage<TestEventOne>>();
        stringMessage.Content.ShouldBe(message.Content);
    }

    [Fact]
    public async Task DeserializeAsync_ShouldCorrectlyDeserializeBaseStringMessage()
    {
        StringMessage message = new StringMessage<TestEventOne>("the message");
        MessageHeaderCollection headers = [];

        StringMessageSerializer serializer = new();
        StringMessageDeserializer<StringMessage> deserializer = new();

        Stream serialized = (await serializer.SerializeAsync(message, headers, TestProducerEndpoint.GetDefault()))!;

        Encoding.UTF8.GetString(serialized.ReadAll()!).ShouldNotContain("TestEventOne");

        serialized.Position = 0;

        (object? deserialized, _) = await deserializer.DeserializeAsync(serialized, headers, TestConsumerEndpoint.GetDefault());

        StringMessage stringMessage = deserialized.ShouldBeOfType<StringMessage>();
        stringMessage.Content.ShouldBe(message.Content);
    }

    [Fact]
    public async Task DeserializeAsync_ShouldReturnNullContent_WhenMessageIsNull()
    {
        StringMessageDeserializer<StringMessage<TestEventOne>> deserializer = new();

        (object? deserialized, Type _) = await deserializer.DeserializeAsync(null, [], TestConsumerEndpoint.GetDefault());

        StringMessage<TestEventOne> stringMessage = deserialized.ShouldBeOfType<StringMessage<TestEventOne>>();
        stringMessage.Content.ShouldBeNull();
    }

    [Fact]
    public async Task DeserializeAsync_ShouldReturnNullContent_WhenEmptyStream()
    {
        StringMessageDeserializer<StringMessage<TestEventOne>> deserializer = new();

        (object? deserialized, Type _) = await deserializer.DeserializeAsync(new MemoryStream(), [], TestConsumerEndpoint.GetDefault());

        StringMessage<TestEventOne> stringMessage = deserialized.ShouldBeOfType<StringMessage<TestEventOne>>();
        stringMessage.Content.ShouldBeNull();
    }

    [Fact]
    public void RequireHeaders_ShouldReturnFalse()
    {
        StringMessageDeserializer<StringMessage<TestEventOne>> deserializer = new();

        deserializer.RequireHeaders.ShouldBeFalse();
    }

    [Fact]
    public void GetCompatibleSerializer_ShouldReturnStringMessageSerializerWithSameEncoding()
    {
        StringMessageDeserializer<StringMessage<TestEventOne>> deserializer = new(MessageEncoding.Unicode);

        IMessageSerializer serializer = deserializer.GetCompatibleSerializer();

        serializer.ShouldBeOfType<StringMessageSerializer>().Encoding.ShouldBe(MessageEncoding.Unicode);
    }
}
