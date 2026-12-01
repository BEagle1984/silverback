// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using Confluent.SchemaRegistry;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Configuration.Kafka.SchemaRegistry;
using Silverback.Messaging.Serialization;
using Silverback.Tests.Types.Domain;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.SchemaRegistry.Messaging.Configuration;

public class JsonSchemaRegistryMessageDeserializerBuilderTests
{
    private readonly IConfluentSchemaRegistryClientFactory _schemaRegistryClientFactory = Substitute.For<IConfluentSchemaRegistryClientFactory>();

    [Fact]
    public void UseModel_ShouldSetSerializerType()
    {
        IMessageDeserializer serializer = GetValidBuilder().UseModel<TestEventOne>().Build();

        serializer.ShouldBeOfType<JsonSchemaRegistryMessageDeserializer<TestEventOne>>();
    }

    [Fact]
    public void UseModel_ShouldSetSerializerType_WhenPassingType()
    {
        Type messageType = typeof(TestEventOne);

        IMessageDeserializer serializer = GetValidBuilder().UseModel(messageType).Build();

        serializer.ShouldBeOfType<JsonSchemaRegistryMessageDeserializer<TestEventOne>>();
    }

    [Fact]
    public void ConnectToSchemaRegistry_ShouldSetSchemaRegistryConfiguration()
    {
        GetValidBuilder()
            .ConnectToSchemaRegistry(schemaRegistryBuilder => schemaRegistryBuilder.WithUrl("some-url")).Build();

        _schemaRegistryClientFactory.Received().GetClient(
            Arg.Is<KafkaSchemaRegistryConfiguration>(schemaRegistryConfiguration =>
                schemaRegistryConfiguration.Url == "some-url"));
    }

    [Fact]
    public void Configure_ShouldSetJsonDeserializerConfig()
    {
        IMessageDeserializer serializer = GetValidBuilder()
            .Configure(config => config.WithSubjectNameStrategy(SubjectNameStrategy.TopicRecord))
            .Build();

        JsonSchemaRegistryMessageDeserializer<TestEventThree> jsonUsingSchemaRegistryMessageDeserializer = serializer.ShouldBeOfType<JsonSchemaRegistryMessageDeserializer<TestEventThree>>();
        jsonUsingSchemaRegistryMessageDeserializer.JsonDeserializerConfig.ShouldNotBeNull();
        jsonUsingSchemaRegistryMessageDeserializer.JsonDeserializerConfig.SubjectNameStrategy.ShouldBe(SubjectNameStrategy.TopicRecord);
    }

    [Fact]
    public void Configure_ShouldSetJsonDeserializerConfig_WhenConfiguringConfluentConfig()
    {
#pragma warning disable CS0618 // Type or member is obsolete
        IMessageDeserializer serializer = GetValidBuilder()
            .Configure(config => config.SubjectNameStrategy = SubjectNameStrategy.TopicRecord)
            .Build();
#pragma warning restore CS0618 // Type or member is obsolete

        JsonSchemaRegistryMessageDeserializer<TestEventThree> jsonUsingSchemaRegistryMessageDeserializer = serializer.ShouldBeOfType<JsonSchemaRegistryMessageDeserializer<TestEventThree>>();
        jsonUsingSchemaRegistryMessageDeserializer.JsonDeserializerConfig.ShouldNotBeNull();
        jsonUsingSchemaRegistryMessageDeserializer.JsonDeserializerConfig.SubjectNameStrategy.ShouldBe(SubjectNameStrategy.TopicRecord);
    }

    [Fact]
    public void ConfigureSchemaGenerator_ShouldSetJsonSchemaGeneratorSettings()
    {
        IMessageDeserializer serializer = GetValidBuilder()
            .ConfigureSchemaGenerator(settings => settings.FlattenInheritanceHierarchy = true)
            .Build();

        JsonSchemaRegistryMessageDeserializer<TestEventThree> jsonUsingSchemaRegistryMessageDeserializer = serializer.ShouldBeOfType<JsonSchemaRegistryMessageDeserializer<TestEventThree>>();
        jsonUsingSchemaRegistryMessageDeserializer.JsonSchemaGeneratorSettings.ShouldNotBeNull();
        jsonUsingSchemaRegistryMessageDeserializer.JsonSchemaGeneratorSettings.FlattenInheritanceHierarchy.ShouldBeTrue();
    }

    [Fact]
    public void Build_ShouldThrow_WhenMessageTypeNotSet()
    {
        JsonSchemaRegistryMessageDeserializerBuilder builder = new JsonSchemaRegistryMessageDeserializerBuilder(_schemaRegistryClientFactory)
            .ConnectToSchemaRegistry("http://test.com");

        Action act = () => builder.Build();

        Exception exception = act.ShouldThrow<SilverbackConfigurationException>();
        exception.Message.ShouldBe("The message type is required. Call UseModel to set it.");
    }

    [Fact]
    public void Build_ShouldThrow_WhenSchemaRegistryConfigurationNotSet()
    {
        JsonSchemaRegistryMessageDeserializerBuilder builder = new JsonSchemaRegistryMessageDeserializerBuilder(_schemaRegistryClientFactory)
            .UseModel<TestEventOne>();

        Action act = () => builder.Build();

        Exception exception = act.ShouldThrow<SilverbackConfigurationException>();
        exception.Message.ShouldBe("Url is required.");
    }

    private JsonSchemaRegistryMessageDeserializerBuilder GetValidBuilder() =>
        new JsonSchemaRegistryMessageDeserializerBuilder(_schemaRegistryClientFactory)
            .UseModel<TestEventThree>()
            .ConnectToSchemaRegistry(schemaRegistryBuilder => schemaRegistryBuilder.WithUrl("http://test.com"));
}
