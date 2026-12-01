// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Configuration.Kafka.SchemaRegistry;
using Silverback.Messaging.Serialization;
using Silverback.Tests.Types.Domain;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.SchemaRegistry.Messaging.Configuration;

public class AvroMessageSerializerBuilderTests
{
    private readonly IConfluentSchemaRegistryClientFactory _schemaRegistryClientFactory = Substitute.For<IConfluentSchemaRegistryClientFactory>();

    [Fact]
    public void UseModel_ShouldSetSerializerType()
    {
        IMessageSerializer serializer = GetValidBuilder().UseModel<TestEventOne>().Build();

        serializer.ShouldBeOfType<AvroMessageSerializer<TestEventOne>>();
    }

    [Fact]
    public void UseModel_ShouldSetSerializerType_WhenPassingType()
    {
        Type messageType = typeof(TestEventOne);

        IMessageSerializer serializer = GetValidBuilder().UseModel(messageType).Build();

        serializer.ShouldBeOfType<AvroMessageSerializer<TestEventOne>>();
    }

    [Fact]
    public void ConnectToSchemaRegistry_ShouldSetSchemaRegistryConfiguration()
    {
        GetValidBuilder()
            .UseModel<TestEventOne>()
            .ConnectToSchemaRegistry(schemaRegistryBuilder => schemaRegistryBuilder.WithUrl("some-url"))
            .Build();

        _schemaRegistryClientFactory.Received().GetClient(
            Arg.Is<KafkaSchemaRegistryConfiguration>(schemaRegistryConfiguration =>
                schemaRegistryConfiguration.Url == "some-url"));
    }

    [Fact]
    public void ConnectToSchemaRegistry_ShouldSetSchemaRegistryConfiguration_WhenPassingUrlAndConfigurationAction()
    {
        GetValidBuilder()
            .ConnectToSchemaRegistry("some-url", schemaRegistryBuilder => schemaRegistryBuilder.WithRequestTimeoutMs(42))
            .Build();

        _schemaRegistryClientFactory.Received().GetClient(
            Arg.Is<KafkaSchemaRegistryConfiguration>(schemaRegistryConfiguration =>
                schemaRegistryConfiguration.Url == "some-url" && schemaRegistryConfiguration.RequestTimeoutMs == 42));
    }

    [Fact]
    public void Configure_ShouldSetAvroSerializerConfig()
    {
        IMessageSerializer serializer = GetValidBuilder()
            .UseModel<TestEventOne>()
            .Configure(config => config.DisableSchemaAutoRegistration())
            .Build();

        AvroMessageSerializer<TestEventOne> avroMessageSerializer = serializer.ShouldBeOfType<AvroMessageSerializer<TestEventOne>>();
        avroMessageSerializer.AvroSerializerConfig.ShouldNotBeNull();
        avroMessageSerializer.AvroSerializerConfig.AutoRegisterSchemas.ShouldBe(false);
    }

    [Fact]
    public void Configure_ShouldSetAvroSerializerConfig_WhenConfiguringConfluentConfig()
    {
#pragma warning disable CS0618 // Type or member is obsolete
        IMessageSerializer serializer = GetValidBuilder()
            .UseModel<TestEventOne>()
            .Configure(config => config.AutoRegisterSchemas = false)
            .Build();
#pragma warning restore CS0618 // Type or member is obsolete

        AvroMessageSerializer<TestEventOne> avroMessageSerializer = serializer.ShouldBeOfType<AvroMessageSerializer<TestEventOne>>();
        avroMessageSerializer.AvroSerializerConfig.ShouldNotBeNull();
        avroMessageSerializer.AvroSerializerConfig.AutoRegisterSchemas.ShouldBe(false);
    }

    [Fact]
    public void Build_ShouldThrow_WhenMessageTypeNotSet()
    {
        AvroMessageSerializerBuilder builder = new AvroMessageSerializerBuilder(_schemaRegistryClientFactory).ConnectToSchemaRegistry("http://test.com");

        Action act = () => builder.Build();

        Exception exception = act.ShouldThrow<SilverbackConfigurationException>();
        exception.Message.ShouldBe("The message type is required. Call UseModel to set it.");
    }

    [Fact]
    public void Build_ShouldThrow_WhenSchemaRegistryConfigurationNotSet()
    {
        AvroMessageSerializerBuilder builder = new AvroMessageSerializerBuilder(_schemaRegistryClientFactory).UseModel<TestEventOne>();

        Action act = () => builder.Build();

        Exception exception = act.ShouldThrow<SilverbackConfigurationException>();
        exception.Message.ShouldBe("Url is required.");
    }

    private AvroMessageSerializerBuilder GetValidBuilder() =>
        new AvroMessageSerializerBuilder(_schemaRegistryClientFactory)
            .UseModel<TestEventThree>()
            .ConnectToSchemaRegistry(schemaRegistryBuilder => schemaRegistryBuilder.WithUrl("http://test.com"));
}
