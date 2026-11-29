// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using Confluent.SchemaRegistry;
using Shouldly;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Configuration.Kafka.SchemaRegistry;
using Silverback.Messaging.Serialization;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Testing.Messaging.Serialization;

public class MockedConfluentSchemaRegistryClientFactoryTests
{
    private readonly IConfluentSchemaRegistryClientFactory _clientFactory = new MockedConfluentSchemaRegistryClientFactory();

    [Fact]
    public void GetClient_ShouldReturnClient()
    {
        KafkaSchemaRegistryConfiguration configuration = GetValidConfiguration();

        ISchemaRegistryClient client = _clientFactory.GetClient(configuration);

        client.ShouldNotBeNull();
    }

    [Fact]
    public void GetClient_ShouldReturnSameClient_WhenCalledTwiceWithSameConfiguration()
    {
        KafkaSchemaRegistryConfiguration configuration = GetValidConfiguration();

        ISchemaRegistryClient client1 = _clientFactory.GetClient(configuration);
        ISchemaRegistryClient client2 = _clientFactory.GetClient(configuration);

        client1.ShouldBeSameAs(client2);
    }

    [Fact]
    public void GetClient_ShouldReturnSameClient_WhenCalledWithEquivalentConfiguration()
    {
        KafkaSchemaRegistryConfiguration configuration1 = new()
        {
            Url = "http://localhost:8081"
        };
        KafkaSchemaRegistryConfiguration configuration2 = new()
        {
            Url = "http://localhost:8081"
        };

        ISchemaRegistryClient client1 = _clientFactory.GetClient(configuration1);
        ISchemaRegistryClient client2 = _clientFactory.GetClient(configuration2);

        client1.ShouldBeSameAs(client2);
    }

    [Fact]
    public void GetClient_ShouldReturnDifferentClient_WhenCalledWithDifferentConfiguration()
    {
        KafkaSchemaRegistryConfiguration configuration1 = new()
        {
            Url = "http://localhost:8081"
        };
        KafkaSchemaRegistryConfiguration configuration2 = new()
        {
            Url = "http://localhost:8082"
        };

        ISchemaRegistryClient client1 = _clientFactory.GetClient(configuration1);
        ISchemaRegistryClient client2 = _clientFactory.GetClient(configuration2);

        client1.ShouldNotBeSameAs(client2);
    }

    [Fact]
    public void GetClient_ShouldThrow_WhenUrlIsNotSet() =>
        Should.Throw<ArgumentException>(() => _clientFactory.GetClient(new KafkaSchemaRegistryConfiguration()));

    [Fact]
    public void GetClient_ShouldReturnSameClient_WhenConfiguredViaBuilderAction()
    {
        ISchemaRegistryClient client1 = _clientFactory.GetClient(builder => builder.WithUrl("http://localhost:8081"));
        ISchemaRegistryClient client2 = _clientFactory.GetClient(
            new KafkaSchemaRegistryConfiguration
            {
                Url = "http://localhost:8081"
            });
        ISchemaRegistryClient client3 = _clientFactory.GetClient(builder => builder.WithUrl("http://localhost:8082"));

        client1.ShouldBeOfType<MockedConfluentSchemaRegistryClient>();
        client2.ShouldBeSameAs(client1);
        client3.ShouldNotBeSameAs(client1);
    }

    [Fact]
    public void GetClient_ShouldThrow_WhenConfigurationBuiltViaBuilderActionIsInvalid() =>
        Should.Throw<BrokerConfigurationException>(() => _clientFactory.GetClient(_ => { }));

    private static KafkaSchemaRegistryConfiguration GetValidConfiguration() =>
        new()
        {
            Url = "test-url"
        };
}
