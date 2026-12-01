// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using NJsonSchema.NewtonsoftJson.Generation;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Configuration.Kafka.SchemaRegistry;
using Silverback.Messaging.Serialization;
using Silverback.Tests.Types.Domain;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.SchemaRegistry.Messaging.Configuration;

public class JsonSchemaRegistryMessageSerializerBuilderTests
{
    private readonly IConfluentSchemaRegistryClientFactory _schemaRegistryClientFactory = Substitute.For<IConfluentSchemaRegistryClientFactory>();

    [Fact]
    public void UseModel_ShouldSetSerializerType()
    {
        IMessageSerializer serializer = GetValidBuilder().UseModel<TestEventOne>().Build();

        serializer.ShouldBeOfType<JsonSchemaRegistryMessageSerializer<TestEventOne>>();
    }

    [Fact]
    public void UseModel_ShouldSetSerializerType_WhenPassingType()
    {
        Type messageType = typeof(TestEventOne);

        IMessageSerializer serializer = GetValidBuilder().UseModel(messageType).Build();

        serializer.ShouldBeOfType<JsonSchemaRegistryMessageSerializer<TestEventOne>>();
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
    public void Build_ShouldThrow_WhenMessageTypeNotSet()
    {
        JsonSchemaRegistryMessageSerializerBuilder builder = new JsonSchemaRegistryMessageSerializerBuilder(_schemaRegistryClientFactory).ConnectToSchemaRegistry("http://test.com");

        Action act = () => builder.Build();

        Exception exception = act.ShouldThrow<SilverbackConfigurationException>();
        exception.Message.ShouldBe("The message type is required. Call UseModel to set it.");
    }

    [Fact]
    public void Build_ShouldThrow_WhenSchemaRegistryConfigurationNotSet()
    {
        JsonSchemaRegistryMessageSerializerBuilder builder = new JsonSchemaRegistryMessageSerializerBuilder(_schemaRegistryClientFactory).UseModel<TestEventOne>();

        Action act = () => builder.Build();

        Exception exception = act.ShouldThrow<SilverbackConfigurationException>();
        exception.Message.ShouldBe("Url is required.");
    }

    [Fact]
    public void Configure_ShouldSetJsonRegistrySerializerConfig()
    {
        IMessageSerializer serializer = GetValidBuilder()
            .UseModel<TestEventOne>()
            .Configure(config => config.DisableSchemaAutoRegistration())
            .Build();

        JsonSchemaRegistryMessageSerializer<TestEventOne> jsonUsingSchemaRegistryMessageSerializer = serializer.ShouldBeOfType<JsonSchemaRegistryMessageSerializer<TestEventOne>>();
        jsonUsingSchemaRegistryMessageSerializer.JsonSerializerConfig.ShouldNotBeNull();
        jsonUsingSchemaRegistryMessageSerializer.JsonSerializerConfig.AutoRegisterSchemas.ShouldBe(false);
    }

    [Fact]
    public void Configure_ShouldSetJsonRegistrySerializerConfig_WhenConfiguringConfluentConfig()
    {
#pragma warning disable CS0618 // Type or member is obsolete
        IMessageSerializer serializer = GetValidBuilder()
            .UseModel<TestEventOne>()
            .Configure(config => config.AutoRegisterSchemas = false)
            .Build();
#pragma warning restore CS0618 // Type or member is obsolete

        JsonSchemaRegistryMessageSerializer<TestEventOne> jsonUsingSchemaRegistryMessageSerializer = serializer.ShouldBeOfType<JsonSchemaRegistryMessageSerializer<TestEventOne>>();
        jsonUsingSchemaRegistryMessageSerializer.JsonSerializerConfig.ShouldNotBeNull();
        jsonUsingSchemaRegistryMessageSerializer.JsonSerializerConfig.AutoRegisterSchemas.ShouldBe(false);
    }

    [Fact]
    public void ConfigureSchemaGenerator_ShouldSetJsonSchemaGeneratorSettings()
    {
        IMessageSerializer serializer = GetValidBuilder()
            .ConfigureSchemaGenerator(generatorSettings => generatorSettings.FlattenInheritanceHierarchy = true)
            .Build();

        JsonSchemaRegistryMessageSerializer<TestEventThree> jsonUsingSchemaRegistryMessageSerializer = serializer.ShouldBeOfType<JsonSchemaRegistryMessageSerializer<TestEventThree>>();
        NewtonsoftJsonSchemaGeneratorSettings settings = jsonUsingSchemaRegistryMessageSerializer.JsonSchemaGeneratorSettings.ShouldBeOfType<NewtonsoftJsonSchemaGeneratorSettings>();
        settings.FlattenInheritanceHierarchy.ShouldBeTrue();
    }

    private JsonSchemaRegistryMessageSerializerBuilder GetValidBuilder() =>
        new JsonSchemaRegistryMessageSerializerBuilder(_schemaRegistryClientFactory)
            .UseModel<TestEventThree>()
            .ConnectToSchemaRegistry(schemaRegistryBuilder => schemaRegistryBuilder.WithUrl("http://test.com"));
}
