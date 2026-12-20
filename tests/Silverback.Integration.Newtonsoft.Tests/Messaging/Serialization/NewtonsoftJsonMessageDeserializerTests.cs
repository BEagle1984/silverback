// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Shouldly;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Serialization;
using Silverback.Tests.Types;
using Silverback.Tests.Types.Domain;
using Silverback.Util;
using Xunit;

namespace Silverback.Tests.Integration.Newtonsoft.Messaging.Serialization;

public class NewtonsoftJsonMessageDeserializerTests
{
    [Fact]
    public async Task DeserializeAsync_ShouldCorrectlyDeserializeSerializedMessage()
    {
        TestEventOne message = new() { Content = "the message" };
        MessageHeaderCollection headers = [];

        NewtonsoftJsonMessageSerializer serializer = new();
        NewtonsoftJsonMessageDeserializer<TestEventOne> deserializer = new();

        Stream serialized = (await serializer.SerializeAsync(message, headers, TestProducerEndpoint.GetDefault()))!;

        Encoding.UTF8.GetString(serialized.ReadAll()!).ShouldBe("{\"Content\":\"the message\"}");

        (object? deserialized, _) = await deserializer.DeserializeAsync(serialized, headers, TestConsumerEndpoint.GetDefault());

        TestEventOne? message2 = deserialized as TestEventOne;

        message2.ShouldNotBeNull();
        message2.ShouldBeEquivalentTo(message);
    }

    [Fact]
    public async Task DeserializeAsync_ShouldResetStreamPosition()
    {
        MemoryStream rawMessage = new("{\"Content\":\"the message\"}"u8.ToArray());
        NewtonsoftJsonMessageDeserializer<TestEventOne> deserializer = new();

        await deserializer.DeserializeAsync(rawMessage, [], TestConsumerEndpoint.GetDefault());

        rawMessage.Position.ShouldBe(0);
    }

    [Fact]
    public async Task DeserializeAsync_ShouldDeserializeDespiteMissingTypeHeader()
    {
        MemoryStream rawMessage = new("{\"Content\":\"the message\"}"u8.ToArray());
        MessageHeaderCollection headers = [];

        NewtonsoftJsonMessageDeserializer<TestEventOne> deserializer = new();

        (object? deserializedObject, _) = await deserializer.DeserializeAsync(rawMessage, headers, TestConsumerEndpoint.GetDefault());

        deserializedObject.ShouldNotBeNull();
        deserializedObject.ShouldBeOfType<TestEventOne>();
        deserializedObject.ShouldBeOfType<TestEventOne>().Content.ShouldBe("the message");
    }

    [Theory]
    [InlineData(JsonMessageDeserializerTypeHeaderBehavior.Optional)]
    [InlineData(JsonMessageDeserializerTypeHeaderBehavior.Ignore)]
    public async Task DeserializeAsync_ShouldDeserializeDespiteMissingTypeHeader_WhenNotMandatory(JsonMessageDeserializerTypeHeaderBehavior typeHeaderBehavior)
    {
        MemoryStream rawMessage = new("{\"Content\":\"the message\"}"u8.ToArray());
        MessageHeaderCollection headers = [];

        NewtonsoftJsonMessageDeserializer<TestEventOne> deserializer = new(typeHeaderBehavior: typeHeaderBehavior);

        (object? deserializedObject, Type type) = await deserializer.DeserializeAsync(rawMessage, headers, TestConsumerEndpoint.GetDefault());

        deserializedObject.ShouldNotBeNull();
        deserializedObject.ShouldBeOfType<TestEventOne>();
        deserializedObject.ShouldBeOfType<TestEventOne>().Content.ShouldBe("the message");
        type.ShouldBe(typeof(TestEventOne));
    }

    [Theory]
    [InlineData(JsonMessageDeserializerTypeHeaderBehavior.Optional)]
    [InlineData(JsonMessageDeserializerTypeHeaderBehavior.Mandatory)]
    public async Task DeserializeAsync_ShouldDeserializeChildType_WhenObservingMessageTypeHeader(JsonMessageDeserializerTypeHeaderBehavior typeHeaderBehavior)
    {
        MemoryStream rawMessage = new("{\"Content\":\"the message\"}"u8.ToArray());
        MessageHeaderCollection headers = new()
        {
            { "x-message-type", typeof(TestEventOne).AssemblyQualifiedName }
        };

        NewtonsoftJsonMessageDeserializer<IEvent> deserializer = new(typeHeaderBehavior: typeHeaderBehavior);

        (object? deserializedObject, _) = await deserializer.DeserializeAsync(rawMessage, headers, TestConsumerEndpoint.GetDefault());

        deserializedObject.ShouldNotBeNull();
        deserializedObject.ShouldBeOfType<TestEventOne>();
        deserializedObject.ShouldBeOfType<TestEventOne>().Content.ShouldBe("the message");
    }

    [Theory]
    [InlineData(JsonMessageDeserializerTypeHeaderBehavior.Optional)]
    [InlineData(JsonMessageDeserializerTypeHeaderBehavior.Mandatory)]
    public async Task DeserializeAsync_ShouldDeserializeChildType_WhenTypeHeaderBehaviorNotIgnore(JsonMessageDeserializerTypeHeaderBehavior typeHeaderBehavior)
    {
        MemoryStream rawMessage = new("{\"Content\":\"the message\"}"u8.ToArray());
        MessageHeaderCollection headers = new()
        {
            { "x-message-type", typeof(TestEventOne).AssemblyQualifiedName }
        };

        NewtonsoftJsonMessageDeserializer<IEvent> deserializer = new(typeHeaderBehavior: typeHeaderBehavior);

        (object? deserializedObject, Type type) = await deserializer.DeserializeAsync(rawMessage, headers, TestConsumerEndpoint.GetDefault());

        deserializedObject.ShouldNotBeNull();
        deserializedObject.ShouldBeOfType<TestEventOne>();
        deserializedObject.ShouldBeOfType<TestEventOne>().Content.ShouldBe("the message");
        type.ShouldBe(typeof(TestEventOne));
    }

    [Theory]
    [InlineData(JsonMessageDeserializerTypeHeaderBehavior.Optional)]
    [InlineData(JsonMessageDeserializerTypeHeaderBehavior.Mandatory)]
    public async Task DeserializeAsync_ShouldDeserializeRegardlessOfBaseType_WhenTypeHeaderBehaviorNotIgnore(JsonMessageDeserializerTypeHeaderBehavior typeHeaderBehavior)
    {
        MemoryStream rawMessage = new("{\"Content\":\"the message\"}"u8.ToArray());
        MessageHeaderCollection headers = new()
        {
            { "x-message-type", typeof(TestEventOne).AssemblyQualifiedName }
        };

        NewtonsoftJsonMessageDeserializer<TestEventTwo> deserializer = new(typeHeaderBehavior: typeHeaderBehavior);

        (object? deserializedObject, Type type) = await deserializer.DeserializeAsync(rawMessage, headers, TestConsumerEndpoint.GetDefault());

        deserializedObject.ShouldNotBeNull();
        deserializedObject.ShouldBeOfType<TestEventOne>();
        deserializedObject.ShouldBeOfType<TestEventOne>().Content.ShouldBe("the message");
        type.ShouldBe(typeof(TestEventOne));
    }

    [Fact]
    public async Task DeserializeAsync_ShouldIgnoreTypeHeader_WhenBehaviorSetToIgnore()
    {
        MemoryStream rawMessage = new("{\"Content\":\"the message\"}"u8.ToArray());
        MessageHeaderCollection headers = new()
        {
            { "x-message-type", typeof(TestEventTwo).AssemblyQualifiedName }
        };

        NewtonsoftJsonMessageDeserializer<TestEventOne> deserializer = new(typeHeaderBehavior: JsonMessageDeserializerTypeHeaderBehavior.Ignore);

        (object? deserializedObject, Type type) = await deserializer.DeserializeAsync(rawMessage, headers, TestConsumerEndpoint.GetDefault());

        deserializedObject.ShouldNotBeNull();
        deserializedObject.ShouldBeOfType<TestEventOne>();
        deserializedObject.ShouldBeOfType<TestEventOne>().Content.ShouldBe("the message");
        type.ShouldBe(typeof(TestEventOne));
    }

    [Fact]
    public async Task DeserializeAsync_ShouldIgnoreWrongTypeHeader_WhenBehaviorSetToIgnore()
    {
        MemoryStream rawMessage = new("{\"Content\":\"the message\"}"u8.ToArray());
        MessageHeaderCollection headers = new()
        {
            { "x-message-type", "What.The.Header" }
        };

        NewtonsoftJsonMessageDeserializer<TestEventOne> deserializer = new(typeHeaderBehavior: JsonMessageDeserializerTypeHeaderBehavior.Ignore);

        (object? deserializedObject, Type type) = await deserializer.DeserializeAsync(rawMessage, headers, TestConsumerEndpoint.GetDefault());

        deserializedObject.ShouldNotBeNull();
        deserializedObject.ShouldBeOfType<TestEventOne>();
        deserializedObject.ShouldBeOfType<TestEventOne>().Content.ShouldBe("the message");
        type.ShouldBe(typeof(TestEventOne));
    }

    [Fact]
    public async Task DeserializeAsync_ShouldThrowWhenMissingTypeHeader_WhenBehaviorSetToMandatory()
    {
        MemoryStream rawMessage = new("{\"Content\":\"the message\"}"u8.ToArray());
        MessageHeaderCollection headers = [];

        NewtonsoftJsonMessageDeserializer<TestEventOne> deserializer = new(typeHeaderBehavior: JsonMessageDeserializerTypeHeaderBehavior.Mandatory);

        Func<Task> act = () => deserializer.DeserializeAsync(rawMessage, headers, TestConsumerEndpoint.GetDefault()).AsTask();

        Exception exception = await act.ShouldThrowAsync<InvalidOperationException>();
        exception.Message.ShouldMatch("Message type header .*");
    }

    [Theory]
    [InlineData(JsonMessageDeserializerTypeHeaderBehavior.Optional)]
    [InlineData(JsonMessageDeserializerTypeHeaderBehavior.Mandatory)]
    public async Task DeserializeAsync_ShouldThrowWhenWrongTypeHeader_WhenBehaviorNotIgnore(JsonMessageDeserializerTypeHeaderBehavior typeHeaderBehavior)
    {
        MemoryStream rawMessage = new("{\"Content\":\"the message\"}"u8.ToArray());
        MessageHeaderCollection headers = new()
        {
            { "x-message-type", "What.The.Header" }
        };

        NewtonsoftJsonMessageDeserializer<TestEventOne> deserializer = new(typeHeaderBehavior: typeHeaderBehavior);

        Func<Task> act = () => deserializer.DeserializeAsync(rawMessage, headers, TestConsumerEndpoint.GetDefault()).AsTask();

        await act.ShouldThrowAsync<TypeLoadException>();
    }

    [Fact]
    public async Task DeserializeAsync_NullMessage_NullObjectReturned()
    {
        NewtonsoftJsonMessageDeserializer<TestEventOne> deserializer = new();

        (object? deserializedObject, _) = await deserializer.DeserializeAsync(
            null,
            [],
            TestConsumerEndpoint.GetDefault());

        deserializedObject.ShouldBeNull();
    }

    [Fact]
    public async Task DeserializeAsync_ShouldReturnNull_WhenMessageIsNull()
    {
        NewtonsoftJsonMessageDeserializer<TestEventOne> deserializer = new();

        (_, Type type) = await deserializer.DeserializeAsync(
            null,
            [],
            TestConsumerEndpoint.GetDefault());

        type.ShouldBe(typeof(TestEventOne));
    }

    [Fact]
    public async Task DeserializeAsync_ShouldReturnNull_WhenEmptyStream()
    {
        NewtonsoftJsonMessageDeserializer<TestEventOne> deserializer = new();

        (object? deserializedObject, _) = await deserializer.DeserializeAsync(
            new MemoryStream(),
            [],
            TestConsumerEndpoint.GetDefault());

        deserializedObject.ShouldBeNull();
    }

    [Fact]
    public async Task DeserializeAsync_EmptyStream_TypeReturned()
    {
        NewtonsoftJsonMessageDeserializer<TestEventOne> deserializer = new();

        (_, Type type) = await deserializer.DeserializeAsync(
            new MemoryStream(),
            [],
            TestConsumerEndpoint.GetDefault());

        type.ShouldBe(typeof(TestEventOne));
    }

    [Fact]
    public async Task DeserializeAsync_ShouldDeserialize_WhenStreamIsNotSeekable()
    {
        NonSeekableStream rawMessage = new("{\"Content\":\"the message\"}"u8.ToArray());
        NewtonsoftJsonMessageDeserializer<TestEventOne> deserializer = new();

        (object? deserializedObject, _) = await deserializer.DeserializeAsync(rawMessage, [], TestConsumerEndpoint.GetDefault());

        deserializedObject.ShouldBeOfType<TestEventOne>().Content.ShouldBe("the message");
    }

    [Fact]
    public async Task DeserializeAsync_ShouldThrow_WhenTypeHeaderBehaviorIsNotDefined()
    {
        MemoryStream rawMessage = new("{\"Content\":\"the message\"}"u8.ToArray());
        NewtonsoftJsonMessageDeserializer<TestEventOne> deserializer = new(
            typeHeaderBehavior: (JsonMessageDeserializerTypeHeaderBehavior)42);

        Func<Task> act = () => deserializer.DeserializeAsync(rawMessage, [], TestConsumerEndpoint.GetDefault()).AsTask();

        Exception exception = await act.ShouldThrowAsync<InvalidOperationException>();
        exception.Message.ShouldBe("Unexpected JsonMessageDeserializerTypeHeaderBehavior");
    }

    [Fact]
    public void GetCompatibleSerializer_ShouldReturnSerializerWithSameSettingsAndEncoding()
    {
        JsonSerializerSettings settings = new() { MaxDepth = 42 };
        NewtonsoftJsonMessageDeserializer<TestEventOne> deserializer = new(settings, MessageEncoding.Unicode);

        IMessageSerializer serializer = deserializer.GetCompatibleSerializer();

        NewtonsoftJsonMessageSerializer newtonsoftSerializer = serializer.ShouldBeOfType<NewtonsoftJsonMessageSerializer>();
        newtonsoftSerializer.Settings.ShouldBeSameAs(settings);
        newtonsoftSerializer.Encoding.ShouldBe(MessageEncoding.Unicode);
    }

    private sealed class NonSeekableStream : MemoryStream
    {
        public NonSeekableStream(byte[] buffer)
            : base(buffer)
        {
        }

        public override bool CanSeek => false;

        public override long Position
        {
            get => base.Position;
            set => throw new NotSupportedException();
        }
    }
}
