// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.IO;
using System.Threading.Tasks;
using Confluent.Kafka;
using Confluent.SchemaRegistry;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Serialization;
using Silverback.Tests.Types;
using Silverback.Tests.Types.Domain;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.SchemaRegistry.Messaging.Serialization;

public class SchemaRegistryMessageDeserializerTests
{
    private readonly ISchemaRegistryClient _schemaRegistryClient = Substitute.For<ISchemaRegistryClient>();

    private readonly IAsyncDeserializer<TestEventOne> _confluentDeserializer = Substitute.For<IAsyncDeserializer<TestEventOne>>();

    [Fact]
    public void RequireHeaders_ShouldReturnFalse()
    {
        CustomDeserializer deserializer = new(_schemaRegistryClient, _confluentDeserializer);

        deserializer.RequireHeaders.ShouldBeFalse();
    }

    [Fact]
    public async Task DeserializeAsync_ShouldReturnNullMessage_WhenStreamIsNull()
    {
        CustomDeserializer deserializer = new(_schemaRegistryClient, _confluentDeserializer);

        DeserializedMessage deserializedMessage = await deserializer.DeserializeAsync(null, [], TestConsumerEndpoint.GetDefault());

        deserializedMessage.Message.ShouldBeNull();
        deserializedMessage.MessageType.ShouldBe(typeof(TestEventOne));
        await _confluentDeserializer.DidNotReceiveWithAnyArgs().DeserializeAsync(default, default, default);
    }

    [Fact]
    public async Task DeserializeAsync_ShouldDeserializeUsingConfluentDeserializer()
    {
        TestEventOne message = new() { Content = "the message" };
        byte[] buffer = [0x01, 0x02, 0x03];
        using MemoryStream messageStream = new(buffer);
        TestConsumerEndpoint endpoint = TestConsumerEndpoint.GetDefault();

        _confluentDeserializer
            .DeserializeAsync(
                Arg.Is<ReadOnlyMemory<byte>>(data => data.ToArray().SequenceEqual(buffer)),
                false,
                Arg.Is<SerializationContext>(context => context.Component == MessageComponentType.Value && context.Topic == endpoint.RawName))
            .Returns(message);

        CustomDeserializer deserializer = new(_schemaRegistryClient, _confluentDeserializer);

        DeserializedMessage deserializedMessage = await deserializer.DeserializeAsync(messageStream, [], endpoint);

        deserializedMessage.Message.ShouldBeSameAs(message);
        deserializedMessage.MessageType.ShouldBe(typeof(TestEventOne));
    }

    private sealed class CustomDeserializer : SchemaRegistryMessageDeserializer<TestEventOne>
    {
        public CustomDeserializer(ISchemaRegistryClient schemaRegistryClient, IAsyncDeserializer<TestEventOne> confluentDeserializer)
            : base(schemaRegistryClient, confluentDeserializer)
        {
        }

        public override IMessageSerializer GetCompatibleSerializer() => throw new NotSupportedException();
    }
}
