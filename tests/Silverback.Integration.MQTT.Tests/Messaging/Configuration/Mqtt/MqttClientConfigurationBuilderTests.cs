// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Tasks;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Protocol;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Configuration.Mqtt;
using Silverback.Messaging.Producing.EndpointResolvers;
using Silverback.Messaging.Serialization;
using Silverback.Tests.Types.Domain;
using Xunit;

namespace Silverback.Tests.Integration.Mqtt.Messaging.Configuration.Mqtt;

public partial class MqttClientConfigurationBuilderTests
{
    [Fact]
    public void Constructor_ShouldSetProtocolVersionToV500()
    {
        MqttClientConfigurationBuilder builder = new(Substitute.For<IServiceProvider>());

        builder
            .ConnectViaTcp("tests-server")
            .Produce<TestEventOne>(endpoint => endpoint.ProduceTo("topic"));

        MqttClientConfiguration configuration = builder.Build();
        configuration.ProtocolVersion.ShouldBe(MqttProtocolVersion.V500);
    }

    [Fact]
    public void Build_ShouldThrow_WhenConfigurationIsNotValid()
    {
        MqttClientConfigurationBuilder builder = new(Substitute.For<IServiceProvider>());

        Action act = () => builder.Build();

        act.ShouldThrow<SilverbackConfigurationException>();
    }

    [Fact]
    public void Build_ShouldReturnNewConfiguration_WhenReused()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.WithClientId("one");
        MqttClientConfiguration configuration1 = builder.Build();

        builder.WithClientId("two");
        MqttClientConfiguration configuration2 = builder.Build();

        configuration1.ClientId.ShouldBe("one");
        configuration2.ClientId.ShouldBe("two");
    }

    [Fact]
    public void Build_ShouldUseFinalProtocol_WithoutLosingRequestedExpiration()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint().RequestPersistentSession();

        builder.Build().SessionExpiryInterval.ShouldBe(uint.MaxValue);
        builder.UseProtocolVersion(MqttProtocolVersion.V311).Build().SessionExpiryInterval.ShouldBe(0U);
        builder.UseProtocolVersion(MqttProtocolVersion.V500).Build().SessionExpiryInterval.ShouldBe(uint.MaxValue);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Build_ShouldInferPortFromTls(bool useTls)
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.ConnectViaTcp("tests-server");

        if (useTls)
            builder.EnableTls();
        else
            builder.DisableTls();

        MqttClientConfiguration configuration = builder.Build();
        MqttClientTcpConfiguration tcpConfiguration = configuration.Channel.ShouldBeOfType<MqttClientTcpConfiguration>();
        tcpConfiguration.RemoteEndpoint.ShouldBe(new DnsEndPoint("tests-server", useTls ? 8883 : 1883));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Build_ShouldInferPortFromTls_WhenConnectingToIpEndPointWithoutPort(bool useTls)
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.ConnectViaTcp(new IPEndPoint(IPAddress.Parse("1.2.3.4"), 0));

        if (useTls)
            builder.EnableTls();
        else
            builder.DisableTls();

        MqttClientConfiguration configuration = builder.Build();
        MqttClientTcpConfiguration tcpConfiguration = configuration.Channel.ShouldBeOfType<MqttClientTcpConfiguration>();
        tcpConfiguration.RemoteEndpoint.ShouldBe(new IPEndPoint(IPAddress.Parse("1.2.3.4"), useTls ? 8883 : 1883));
    }

    [Fact]
    public void Build_ShouldNotChangePort_WhenConnectingToIpEndPointWithPort()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder
            .ConnectViaTcp(new IPEndPoint(IPAddress.Parse("1.2.3.4"), 1234))
            .EnableTls();

        MqttClientConfiguration configuration = builder.Build();
        MqttClientTcpConfiguration tcpConfiguration = configuration.Channel.ShouldBeOfType<MqttClientTcpConfiguration>();
        tcpConfiguration.RemoteEndpoint.ShouldBe(new IPEndPoint(IPAddress.Parse("1.2.3.4"), 1234));
    }

    [Fact]
    public void Produce_ShouldAddEndpoints()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfiguration();

        builder
            .Produce<TestEventOne>(endpoint => endpoint.ProduceTo("topic1"))
            .Produce<TestEventTwo>(endpoint => endpoint.ProduceTo("topic2"));

        MqttClientConfiguration configuration = builder.Build();
        configuration.ShouldNotBeNull();
        configuration.ProducerEndpoints.Count.ShouldBe(2);
        MqttProducerEndpointConfiguration endpoint1 = configuration.ProducerEndpoints.First();
        MqttStaticProducerEndpointResolver resolver1 = endpoint1.EndpointResolver.ShouldBeOfType<MqttStaticProducerEndpointResolver>();
        resolver1.Topic.ShouldBe("topic1");
        endpoint1.Serializer.ShouldBeOfType<JsonMessageSerializer>();
        MqttProducerEndpointConfiguration endpoint2 = configuration.ProducerEndpoints.Skip(1).First();
        MqttStaticProducerEndpointResolver resolver2 = endpoint2.EndpointResolver.ShouldBeOfType<MqttStaticProducerEndpointResolver>();
        resolver2.Topic.ShouldBe("topic2");
        endpoint2.Serializer.ShouldBeOfType<JsonMessageSerializer>();
    }

    [Fact]
    public void Produce_ShouldAddEndpointWithGenericMessageType_WhenNoTypeIsSpecified()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfiguration();

        builder.Produce(endpoint => endpoint.ProduceTo("topic1"));

        MqttClientConfiguration configuration = builder.Build();
        configuration.ShouldNotBeNull();
        configuration.ProducerEndpoints.Count.ShouldBe(1);
        MqttProducerEndpointConfiguration endpoint = configuration.ProducerEndpoints.Single();
        endpoint.MessageType.ShouldBe(typeof(object));
        MqttStaticProducerEndpointResolver resolver = endpoint.EndpointResolver.ShouldBeOfType<MqttStaticProducerEndpointResolver>();
        resolver.Topic.ShouldBe("topic1");
        endpoint.Serializer.ShouldBeOfType<JsonMessageSerializer>();
    }

    [Fact]
    public void Produce_ShouldAddNamedEndpointWithGenericMessageType_WhenNoTypeIsSpecified()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfiguration();

        builder
            .Produce("endpoint1", endpoint => endpoint.ProduceTo("topic1"))
            .Produce("endpoint1", endpoint => endpoint.ProduceTo("topic2"));

        MqttClientConfiguration configuration = builder.Build();
        MqttProducerEndpointConfiguration endpoint = configuration.ProducerEndpoints.ShouldHaveSingleItem();
        endpoint.FriendlyName.ShouldBe("endpoint1");
        endpoint.MessageType.ShouldBe(typeof(object));
        MqttStaticProducerEndpointResolver resolver = endpoint.EndpointResolver.ShouldBeOfType<MqttStaticProducerEndpointResolver>();
        resolver.Topic.ShouldBe("topic1");
    }

    [Fact]
    public void Produce_ShouldIgnoreEndpointsWithSameId()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfiguration();

        builder
            .Produce<TestEventOne>("id1", endpoint => endpoint.ProduceTo("topic1"))
            .Produce<TestEventTwo>("id1", endpoint => endpoint.ProduceTo("topic1"));

        MqttClientConfiguration configuration = builder.Build();
        configuration.ShouldNotBeNull();
        configuration.ProducerEndpoints.Count.ShouldBe(1);
        MqttProducerEndpointConfiguration endpoint = configuration.ProducerEndpoints.First();
        MqttStaticProducerEndpointResolver resolver = endpoint.EndpointResolver.ShouldBeOfType<MqttStaticProducerEndpointResolver>();
        resolver.Topic.ShouldBe("topic1");
        endpoint.Serializer.ShouldBeOfType<JsonMessageSerializer>();
    }

    [Fact]
    public void Produce_ShouldIgnoreEndpointsWithSameTopicNameAndMessageTypeAndNoId()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfiguration();

        builder
            .Produce<TestEventOne>(endpoint => endpoint.ProduceTo("topic1").WithExactlyOnceQoS())
            .Produce<TestEventOne>(endpoint => endpoint.ProduceTo("topic1").WithAtLeastOnceQoS());

        MqttClientConfiguration configuration = builder.Build();
        configuration.ShouldNotBeNull();
        configuration.ProducerEndpoints.Count.ShouldBe(1);
        MqttProducerEndpointConfiguration endpoint = configuration.ProducerEndpoints.First();
        MqttStaticProducerEndpointResolver resolver = endpoint.EndpointResolver.ShouldBeOfType<MqttStaticProducerEndpointResolver>();
        resolver.Topic.ShouldBe("topic1");
        endpoint.Serializer.ShouldBeOfType<JsonMessageSerializer>();
        endpoint.QualityOfServiceLevel.ShouldBe(MqttQualityOfServiceLevel.ExactlyOnce);
    }

    [Fact]
    public void Produce_ShouldAddEndpointsWithSameTopicNameAndDifferentMessageType()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfiguration();

        builder
            .Produce<TestEventOne>(endpoint => endpoint.ProduceTo("topic1"))
            .Produce<TestEventTwo>(endpoint => endpoint.ProduceTo("topic1"));

        MqttClientConfiguration configuration = builder.Build();
        configuration.ShouldNotBeNull();
        configuration.ProducerEndpoints.Count.ShouldBe(2);
    }

    [Fact]
    public void Produce_ShouldAddEndpointsWithSameTopicNameAndDifferentId()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfiguration();

        builder
            .Produce<TestEventOne>("id1", endpoint => endpoint.ProduceTo("topic1"))
            .Produce<TestEventTwo>("id2", endpoint => endpoint.ProduceTo("topic1"));

        MqttClientConfiguration configuration = builder.Build();
        configuration.ShouldNotBeNull();
        configuration.ProducerEndpoints.Count.ShouldBe(2);
    }

    [Fact]
    public void Consume_ShouldAddEndpointsWithoutMessageType()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfiguration();

        builder
            .Consume(endpoint => endpoint.ConsumeFrom("topic1"))
            .Consume(endpoint => endpoint.ConsumeFrom("topic2"));

        MqttClientConfiguration configuration = builder.Build();
        configuration.ShouldNotBeNull();
        configuration.ConsumerEndpoints.Count.ShouldBe(2);
        MqttConsumerEndpointConfiguration endpoint1 = configuration.ConsumerEndpoints.First();
        endpoint1.Topics.Count.ShouldBe(1);
        endpoint1.Topics.First().ShouldBe("topic1");
        endpoint1.Deserializer.ShouldBeOfType<JsonMessageDeserializer<object>>();
        MqttConsumerEndpointConfiguration endpoint2 = configuration.ConsumerEndpoints.Skip(1).First();
        endpoint2.Topics.Count.ShouldBe(1);
        endpoint2.Topics.First().ShouldBe("topic2");
        endpoint2.Deserializer.ShouldBeOfType<JsonMessageDeserializer<object>>();
    }

    [Fact]
    public void Consume_ShouldAddEndpointsForMessageType()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfiguration();

        builder
            .Consume<TestEventOne>(endpoint => endpoint.ConsumeFrom("topic1"))
            .Consume<TestEventTwo>(endpoint => endpoint.ConsumeFrom("topic2"));

        MqttClientConfiguration configuration = builder.Build();
        configuration.ShouldNotBeNull();
        configuration.ConsumerEndpoints.Count.ShouldBe(2);
        MqttConsumerEndpointConfiguration endpoint1 = configuration.ConsumerEndpoints.First();
        endpoint1.Topics.Count.ShouldBe(1);
        endpoint1.Topics.First().ShouldBe("topic1");
        endpoint1.Deserializer.ShouldBeOfType<JsonMessageDeserializer<TestEventOne>>();
        MqttConsumerEndpointConfiguration endpoint2 = configuration.ConsumerEndpoints.Skip(1).First();
        endpoint2.Topics.Count.ShouldBe(1);
        endpoint2.Topics.First().ShouldBe("topic2");
        endpoint2.Deserializer.ShouldBeOfType<JsonMessageDeserializer<TestEventTwo>>();
    }

    [Fact]
    public void Consume_ShouldIgnoreEndpointsWithSameId()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfiguration();

        builder
            .Consume("id1", endpoint => endpoint.ConsumeFrom("topic1"))
            .Consume<TestEventTwo>("id1", endpoint => endpoint.ConsumeFrom("topic2"));

        MqttClientConfiguration configuration = builder.Build();
        configuration.ShouldNotBeNull();
        configuration.ConsumerEndpoints.Count.ShouldBe(1);
        configuration.ConsumerEndpoints.First().Topics.Count.ShouldBe(1);
        configuration.ConsumerEndpoints.First().Topics.ShouldBe(["topic1"]);
        configuration.ConsumerEndpoints.First().Deserializer.ShouldBeOfType<JsonMessageDeserializer<object>>();
    }

    [Fact]
    public void Consume_ShouldIgnoreEndpointsWithSameTopicNameAndMessageTypeAndNoId()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfiguration();

        builder
            .Consume<TestEventOne>(endpoint => endpoint.ConsumeFrom("topic1").WithExactlyOnceQoS())
            .Consume<TestEventTwo>(endpoint => endpoint.ConsumeFrom("topic1").WithAtLeastOnceQoS());

        MqttClientConfiguration configuration = builder.Build();
        configuration.ShouldNotBeNull();
        configuration.ConsumerEndpoints.Count.ShouldBe(1);
        MqttConsumerEndpointConfiguration endpoint1 = configuration.ConsumerEndpoints.First();
        endpoint1.Topics.Count.ShouldBe(1);
        endpoint1.Topics.First().ShouldBe("topic1");
        endpoint1.Deserializer.ShouldBeOfType<JsonMessageDeserializer<TestEventOne>>();
        endpoint1.QualityOfServiceLevel.ShouldBe(MqttQualityOfServiceLevel.ExactlyOnce);
    }

    [Fact]
    public void Consume_ShouldAddEndpointsWithSameTopicNameAndDifferentId()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfiguration();

        builder
            .Consume("id1", endpoint => endpoint.ConsumeFrom("topic1"))
            .Consume<TestEventTwo>("id2", endpoint => endpoint.ConsumeFrom("topic1"));

        Action act = () => builder.Build();

        Exception exception = act.ShouldThrow<SilverbackConfigurationException>();
        exception.Message.ShouldBe(
            "Cannot connect to the same topic in different endpoints in the same consumer, or subscribe it more than once " +
            "through shared subscriptions.");
    }

    [Fact]
    public void UseProtocolVersion_ShouldSetProtocolVersion()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.UseProtocolVersion(MqttProtocolVersion.V311);

        MqttClientConfiguration configuration = builder.Build();
        configuration.ProtocolVersion.ShouldBe(MqttProtocolVersion.V311);
    }

    [Fact]
    public void WithTimeout_ShouldSetTimeout()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.WithTimeout(TimeSpan.FromSeconds(42));

        MqttClientConfiguration configuration = builder.Build();
        configuration.Timeout.TotalSeconds.ShouldBe(42);
    }

    [Fact]
    public void RequestCleanSession_ShouldSetCleanSession()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.RequestCleanSession();

        MqttClientConfiguration configuration = builder.Build();
        configuration.CleanSession.ShouldBeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RequestCleanSession_ShouldClearExpiration_AndAllowRequestingPersistenceAgain(bool requestPersistenceAgain)
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint()
            .RequestPersistentSession(TimeSpan.FromMinutes(5))
            .RequestCleanSession();

        MqttClientConfiguration cleanConfiguration = builder.Build();

        cleanConfiguration.CleanSession.ShouldBeTrue();
        cleanConfiguration.SessionExpiryInterval.ShouldBe(0U);

        if (!requestPersistenceAgain)
            return;

        MqttClientConfiguration persistentConfiguration = builder.RequestPersistentSession().Build();

        persistentConfiguration.CleanSession.ShouldBeFalse();
        persistentConfiguration.SessionExpiryInterval.ShouldBe(uint.MaxValue);
    }

    [Fact]
    public void RequestPersistentSession_ShouldSetCleanSession()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.RequestPersistentSession();

        MqttClientConfiguration configuration = builder.Build();
        configuration.CleanSession.ShouldBeFalse();
    }

    [Fact]
    public void RequestPersistentSession_ShouldSetCleanSessionAndSessionExpiryInterval()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.RequestPersistentSession(TimeSpan.FromMinutes(10));

        MqttClientConfiguration configuration = builder.Build();
        configuration.CleanSession.ShouldBeFalse();
        configuration.SessionExpiryInterval.ShouldBe(600U);
    }

    [Theory]
    [InlineData(MqttProtocolVersion.V500, false)]
    [InlineData(MqttProtocolVersion.V500, true)]
    [InlineData(MqttProtocolVersion.V311, false)]
    [InlineData(MqttProtocolVersion.V311, true)]
    public void RequestPersistentSession_ShouldUseProtocolDefaults_RegardlessOfConfigurationOrder(
        MqttProtocolVersion protocolVersion,
        bool protocolConfiguredFirst)
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        if (protocolConfiguredFirst)
            builder.UseProtocolVersion(protocolVersion);

        builder.RequestPersistentSession();

        if (!protocolConfiguredFirst)
            builder.UseProtocolVersion(protocolVersion);

        MqttClientConfiguration configuration = builder.Build();

        configuration.CleanSession.ShouldBeFalse();
        configuration.SessionExpiryInterval.ShouldBe(protocolVersion == MqttProtocolVersion.V500 ? uint.MaxValue : 0U);
        configuration.GetMqttClientOptions().SessionExpiryInterval.ShouldBe(configuration.SessionExpiryInterval);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RequestPersistentSession_ShouldPreserveExplicitExpiration_RegardlessOfConfigurationOrder(bool expirationConfiguredFirst)
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        if (expirationConfiguredFirst)
            builder.WithSessionExpiration(TimeSpan.FromMinutes(5));

        builder.RequestPersistentSession();

        if (!expirationConfiguredFirst)
            builder.WithSessionExpiration(TimeSpan.FromMinutes(5));

        MqttClientConfiguration configuration = builder.Build();

        configuration.CleanSession.ShouldBeFalse();
        configuration.SessionExpiryInterval.ShouldBe(300U);
    }

    [Fact]
    public void RequestPersistentSession_ShouldPreserveExplicitZeroExpiration()
    {
        MqttClientConfiguration configuration = GetBuilderWithValidConfigurationAndEndpoint()
            .WithSessionExpiration(TimeSpan.Zero)
            .RequestPersistentSession()
            .Build();

        configuration.CleanSession.ShouldBeFalse();
        configuration.SessionExpiryInterval.ShouldBe(0U);
    }

    [Fact]
    public void RequestPersistentSession_ShouldUseSpecifiedExpiration()
    {
        MqttClientConfiguration configuration = GetBuilderWithValidConfigurationAndEndpoint()
            .RequestPersistentSession(TimeSpan.FromMinutes(5))
            .Build();

        configuration.CleanSession.ShouldBeFalse();
        configuration.SessionExpiryInterval.ShouldBe(300U);
    }

    [Fact]
    public void DisableKeepAlive_ShouldSetKeepAliveInterval()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.DisableKeepAlive();

        MqttClientConfiguration configuration = builder.Build();
        configuration.KeepAlivePeriod.ShouldBe(TimeSpan.Zero);
    }

    [Fact]
    public void SendKeepAlive_ShouldSetKeepAliveInterval()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.SendKeepAlive(TimeSpan.FromMinutes(42));

        MqttClientConfiguration configuration = builder.Build();
        configuration.KeepAlivePeriod.ShouldBe(TimeSpan.FromMinutes(42));
    }

    [Fact]
    public void WithClientId_ShouldSetClientId()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.WithClientId("client-42");

        MqttClientConfiguration configuration = builder.Build();
        configuration.ClientId.ShouldBe("client-42");
    }

    [Fact]
    public void SendLastWillMessage_ShouldSetWillMessageAndDelay()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.SendLastWillMessage<TestEventOne>(lastWill => lastWill
            .SendMessage(
                new TestEventOne
                {
                    Content = "I died!"
                })
            .WithDelay(TimeSpan.FromSeconds(42))
            .ProduceTo("testaments"));

        MqttClientConfiguration configuration = builder.Build();
        configuration.WillMessage.ShouldNotBeNull();
        configuration.WillMessage.Topic.ShouldBe("testaments");
        configuration.WillMessage.Payload.ShouldNotBeEmpty();
        configuration.WillMessage.Delay.ShouldBe(42U);
    }

    [Fact]
    public void Build_ShouldThrow_WhenLastWillMessageTopicIsNotSet()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.SendLastWillMessage<TestEventOne>(lastWill => lastWill.SendMessage(new TestEventOne()));

        Action act = () => builder.Build();

        Exception exception = act.ShouldThrow<BrokerConfigurationException>();
        exception.Message.ShouldBe("WillMessage.Topic is required.");
    }

    [Fact]
    public void WithEnhancedAuthentication_ShouldSetAuthenticationMethodAndData()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.WithEnhancedAuthentication("method", [0x01, 0x02, 0x03]);

        MqttClientConfiguration configuration = builder.Build();
        configuration.AuthenticationMethod.ShouldBe("method");
        configuration.AuthenticationData.ShouldBe([0x01, 0x02, 0x03]);
    }

    [Fact]
    public void LimitTopicAlias_ShouldSetTopicAliasMaximum()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.LimitTopicAlias(42);

        MqttClientConfiguration configuration = builder.Build();
        configuration.TopicAliasMaximum.ShouldBe((ushort)42);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(42, true)]
    [InlineData(ushort.MaxValue, true)]
    [InlineData(ushort.MaxValue + 1, false)]
    [InlineData(int.MaxValue, false)]
    [InlineData(-1, false)]
    public void LimitTopicAlias_ShouldValidateRange(int value, bool isValid)
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        Action act = () => builder.LimitTopicAlias(value);

        if (isValid)
            act.ShouldNotThrow();
        else
            act.ShouldThrow<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void LimitPacketSize_ShouldSetMaximumPacketSize()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.LimitPacketSize(42);

        MqttClientConfiguration configuration = builder.Build();
        configuration.MaximumPacketSize.ShouldBe(42U);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(42, true)]
    [InlineData(uint.MaxValue, true)]
    [InlineData((long)uint.MaxValue + 1, false)]
    [InlineData(long.MaxValue, false)]
    [InlineData(0, false)]
    [InlineData(-1, false)]
    public void LimitPacketSize_ShouldValidateRange(long value, bool isValid)
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        Action act = () => builder.LimitPacketSize(value);

        if (isValid)
            act.ShouldNotThrow();
        else
            act.ShouldThrow<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void LimitUnacknowledgedPublications_ShouldSetReceiveMaximum()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.LimitUnacknowledgedPublications(42);

        MqttClientConfiguration configuration = builder.Build();
        configuration.ReceiveMaximum.ShouldBe((ushort)42);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(42, true)]
    [InlineData(ushort.MaxValue, true)]
    [InlineData(ushort.MaxValue + 1, false)]
    [InlineData(int.MaxValue, false)]
    [InlineData(0, false)]
    [InlineData(-1, false)]
    public void LimitUnacknowledgedPublications_ShouldValidateRange(int value, bool isValid)
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        Action act = () => builder.LimitUnacknowledgedPublications(value);

        if (isValid)
            act.ShouldNotThrow();
        else
            act.ShouldThrow<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void RequestProblemInformation_ShouldSetRequestProblemInformation()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.RequestProblemInformation();

        MqttClientConfiguration configuration = builder.Build();
        configuration.RequestProblemInformation.ShouldBeTrue();
    }

    [Fact]
    public void DisableProblemInformation_ShouldSetRequestProblemInformation()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.DisableProblemInformation();

        MqttClientConfiguration configuration = builder.Build();
        configuration.RequestProblemInformation.ShouldBeFalse();
    }

    [Fact]
    public void RequestResponseInformation_ShouldSetRequestResponseInformation()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.RequestResponseInformation();

        MqttClientConfiguration configuration = builder.Build();
        configuration.RequestResponseInformation.ShouldBeTrue();
    }

    [Fact]
    public void DisableResponseInformation_ShouldSetRequestResponseInformation()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.DisableResponseInformation();

        MqttClientConfiguration configuration = builder.Build();
        configuration.RequestResponseInformation.ShouldBeFalse();
    }

    [Fact]
    public void WithSessionExpiration_ShouldSetSessionExpiryInterval()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.WithSessionExpiration(TimeSpan.FromSeconds(42));

        MqttClientConfiguration configuration = builder.Build();
        configuration.SessionExpiryInterval.ShouldBe(42U);
    }

    [Theory]
    [InlineData(0L, 0U)]
    [InlineData(1L, 1U)]
    [InlineData(15000000L, 2U)]
    [InlineData(42949672940000000L, uint.MaxValue - 1)]
    [InlineData(long.MaxValue, uint.MaxValue)]
    public void WithSessionExpiration_ShouldConvertToSecondsWithoutShorteningDuration(long ticks, uint expectedSeconds)
    {
        MqttClientConfiguration configuration = GetBuilderWithValidConfigurationAndEndpoint()
            .WithSessionExpiration(TimeSpan.FromTicks(ticks))
            .Build();

        configuration.SessionExpiryInterval.ShouldBe(expectedSeconds);
    }

    [Theory]
    [InlineData(-1L)]
    [InlineData(42949672940000001L)]
    public void WithSessionExpiration_ShouldRejectUnsupportedDurations(long ticks)
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        Should.Throw<ArgumentOutOfRangeException>(() => builder.WithSessionExpiration(TimeSpan.FromTicks(ticks)));
    }

    [Fact]
    public void AddUserProperty_ShouldAddUserProperties()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder
            .AddUserProperty("prop1", "value1")
            .AddUserProperty("prop2", "value2");

        MqttClientConfiguration configuration = builder.Build();
        configuration.UserProperties.ShouldBe(
        [
            new MqttUserProperty("prop1", "value1"),
            new MqttUserProperty("prop2", "value2")
        ]);
    }

    [Fact]
    public void WithCredentials_ShouldSetCredentialsWithStringPassword()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.WithCredentials("user", "pass");

        MqttClientConfiguration configuration = builder.Build();
        configuration.Credentials.ShouldNotBeNull();
        configuration.Credentials.GetUserName(configuration.GetMqttClientOptions()).ShouldBe("user");
        configuration.Credentials.GetPassword(configuration.GetMqttClientOptions()).ShouldBe("pass"u8.ToArray());
    }

    [Fact]
    public void WithCredentials_ShouldSetCredentialsWithoutPassword_WhenStringPasswordIsNull()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.WithCredentials("user", (string?)null);

        MqttClientConfiguration configuration = builder.Build();
        configuration.Credentials.ShouldNotBeNull();
        configuration.Credentials.GetUserName(configuration.GetMqttClientOptions()).ShouldBe("user");
        configuration.Credentials.GetPassword(configuration.GetMqttClientOptions()).ShouldBeNull();
    }

    [Fact]
    public void WithCredentials_ShouldSetCredentialsWithBytesPassword()
    {
        byte[] passwordBytes = "pass"u8.ToArray();
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.WithCredentials("user", passwordBytes);

        MqttClientConfiguration configuration = builder.Build();
        configuration.Credentials.ShouldNotBeNull();
        configuration.Credentials.GetUserName(configuration.GetMqttClientOptions()).ShouldBe("user");
        configuration.Credentials.GetPassword(configuration.GetMqttClientOptions()).ShouldBe(passwordBytes);
    }

    [Fact]
    public void WithCredentials_ShouldSetCredentialsFromClientCredentials()
    {
        byte[] passwordBytes = "pass"u8.ToArray();
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.WithCredentials(new MqttClientCredentials("user", passwordBytes));

        MqttClientConfiguration configuration = builder.Build();
        configuration.Credentials.ShouldNotBeNull();
        configuration.Credentials.GetUserName(configuration.GetMqttClientOptions()).ShouldBe("user");
        configuration.Credentials.GetPassword(configuration.GetMqttClientOptions()).ShouldBe(passwordBytes);
    }

    [Fact]
    public void UseEnhancedAuthenticationExchangeHandler_ShouldSetHandlerFromInstance()
    {
        TestEnhancedAuthenticationHandler instance = new();
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.UseEnhancedAuthenticationHandler(instance);

        MqttClientConfiguration configuration = builder.Build();
        configuration.EnhancedAuthenticationHandler.ShouldBeSameAs(instance);
    }

    [Fact]
    public void UseEnhancedAuthenticationHandler_ShouldSetHandlerFromGenericTypeArgument()
    {
        IServiceProvider? serviceProvider = Substitute.For<IServiceProvider>();
        serviceProvider.GetService(typeof(TestEnhancedAuthenticationHandler))
            .Returns(new TestEnhancedAuthenticationHandler());

        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint(serviceProvider);

        builder.UseEnhancedAuthenticationHandler<TestEnhancedAuthenticationHandler>();

        MqttClientConfiguration configuration = builder.Build();
        configuration.EnhancedAuthenticationHandler.ShouldBeOfType<TestEnhancedAuthenticationHandler>();
    }

    [Fact]
    public void UseEnhancedAuthenticationHandler_ShouldSetHandlerFromType()
    {
        IServiceProvider? serviceProvider = Substitute.For<IServiceProvider>();
        serviceProvider.GetService(typeof(TestEnhancedAuthenticationHandler))
            .Returns(new TestEnhancedAuthenticationHandler());

        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint(serviceProvider);

        builder.UseEnhancedAuthenticationHandler<TestEnhancedAuthenticationHandler>();

        MqttClientConfiguration configuration = builder.Build();
        configuration.EnhancedAuthenticationHandler.ShouldBeOfType<TestEnhancedAuthenticationHandler>();
    }

    [Theory]
    [InlineData("mqtt://test:42")]
    [InlineData("tcp://test:42")]
    public void ConnectTo_ShouldConnectViaTcp(string uri)
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.ConnectTo(uri);

        MqttClientConfiguration configuration = builder.Build();

        MqttClientTcpConfiguration tcpConfiguration = configuration.Channel.ShouldBeOfType<MqttClientTcpConfiguration>();
        tcpConfiguration.RemoteEndpoint.ShouldBe(new DnsEndPoint("test", 42));
        tcpConfiguration.Tls.UseTls.ShouldBeFalse();
    }

    [Theory]
    [InlineData("mqtt://test", 1883)]
    [InlineData("tcp://test", 1883)]
    [InlineData("mqtts://test", 8883)]
    public void ConnectTo_ShouldInferPort_WhenPortIsNotSpecified(string uri, int expectedPort)
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.ConnectTo(uri);

        MqttClientConfiguration configuration = builder.Build();

        MqttClientTcpConfiguration tcpConfiguration = configuration.Channel.ShouldBeOfType<MqttClientTcpConfiguration>();
        tcpConfiguration.RemoteEndpoint.ShouldBe(new DnsEndPoint("test", expectedPort));
    }

    [Theory]
    [InlineData("http://test:42")]
    [InlineData("ftp://test")]
    public void ConnectTo_ShouldThrow_WhenSchemeIsNotSupported(string uri)
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        Action act = () => builder.ConnectTo(uri);

        Exception exception = act.ShouldThrow<ArgumentException>();
        exception.Message.ShouldBe("Unexpected scheme in uri.");
    }

    [Fact]
    public void ConnectTo_ShouldThrow_WhenUriIsRelative()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        Action act = () => builder.ConnectTo(new Uri("test", UriKind.RelativeOrAbsolute));

        Exception exception = act.ShouldThrow<ArgumentException>();
        exception.Message.ShouldBe("The URI must be absolute. (Parameter 'serverUri')");
    }

    [Fact]
    public void ConnectTo_ShouldSetEmptyPassword_WhenUriContainsUsernameOnly()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.ConnectTo("mqtt://user@test:42");

        MqttClientConfiguration configuration = builder.Build();

        configuration.Credentials.ShouldNotBeNull();
        configuration.Credentials.GetUserName(configuration.GetMqttClientOptions()).ShouldBe("user");
        configuration.Credentials.GetPassword(configuration.GetMqttClientOptions()).ShouldBe([]);
    }

    [Fact]
    public void ConnectTo_ShouldConnectViaTcpWithCredentials()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.ConnectTo("mqtt://user:pass@test:42");

        MqttClientConfiguration configuration = builder.Build();

        configuration.Credentials.ShouldNotBeNull();
        configuration.Credentials.GetUserName(configuration.GetMqttClientOptions()).ShouldBe("user");
        configuration.Credentials.GetPassword(configuration.GetMqttClientOptions()).ShouldBe("pass"u8.ToArray());
        MqttClientTcpConfiguration tcpConfiguration = configuration.Channel.ShouldBeOfType<MqttClientTcpConfiguration>();
        tcpConfiguration.RemoteEndpoint.ShouldBe(new DnsEndPoint("test", 42));
    }

    [Theory]
    [InlineData("mqtt://user:p%40ss@test:42", "user", "p@ss")]
    [InlineData("mqtt://user:a:b@test:42", "user", "a:b")]
    [InlineData("mqtt://us%3Aer:pass@test:42", "us:er", "pass")]
    public void ConnectTo_ShouldSetUnescapedCredentials(string uri, string expectedUserName, string expectedPassword)
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.ConnectTo(uri);

        MqttClientConfiguration configuration = builder.Build();

        configuration.Credentials.ShouldNotBeNull();
        configuration.Credentials.GetUserName(configuration.GetMqttClientOptions()).ShouldBe(expectedUserName);
        configuration.Credentials.GetPassword(configuration.GetMqttClientOptions()).ShouldBe(Encoding.UTF8.GetBytes(expectedPassword));
    }

    [Fact]
    public void ConnectTo_ShouldConnectViaTcpWithSsl()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.ConnectTo("mqtts://test:42");

        MqttClientConfiguration configuration = builder.Build();

        MqttClientTcpConfiguration tcpConfiguration = configuration.Channel.ShouldBeOfType<MqttClientTcpConfiguration>();
        tcpConfiguration.RemoteEndpoint.ShouldBe(new DnsEndPoint("test", 42));
        tcpConfiguration.Tls.UseTls.ShouldBeTrue();
    }

    [Fact]
    public void ConnectTo_ShouldKeepTlsConfiguration_WhenConnectingViaTcpWithSsl()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();
        X509Certificate2Collection trustChain = [];
        IMqttClientCertificatesProvider certificatesProvider = Substitute.For<IMqttClientCertificatesProvider>();

        builder
            .EnableTls(tls => tls
                .WithTargetHost("tls-host")
                .WithTrustChain(trustChain)
                .WithClientCertificatesProvider(certificatesProvider))
            .ConnectTo("mqtts://test:42");

        MqttClientConfiguration configuration = builder.Build();

        MqttClientTcpConfiguration tcpConfiguration = configuration.Channel.ShouldBeOfType<MqttClientTcpConfiguration>();
        tcpConfiguration.Tls.UseTls.ShouldBeTrue();
        tcpConfiguration.Tls.TargetHost.ShouldBe("tls-host");
        tcpConfiguration.Tls.TrustChain.ShouldBeSameAs(trustChain);
        tcpConfiguration.Tls.ClientCertificatesProvider.ShouldBeSameAs(certificatesProvider);
    }

    [Theory]
    [InlineData("ws://test:42/")]
    [InlineData("wss://test:42/")]
    public void ConnectTo_ShouldConnectViaWebSocket(string uri)
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.ConnectTo(uri);

        MqttClientConfiguration configuration = builder.Build();

        MqttClientWebSocketConfiguration webSocketConfiguration = configuration.Channel.ShouldBeOfType<MqttClientWebSocketConfiguration>();
        webSocketConfiguration.Uri.ShouldBe(uri);
        webSocketConfiguration.Tls.UseTls.ShouldBeFalse();
    }

    [Theory]
    [InlineData("ws://user:secret@test:42/mqtt", "ws://test:42/mqtt")]
    [InlineData("wss://user:secret@test/mqtt", "wss://test/mqtt")]
    public void ConnectTo_ShouldConnectViaWebSocketWithCredentials(string uri, string expectedUri)
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.ConnectTo(uri);

        MqttClientConfiguration configuration = builder.Build();

        MqttClientWebSocketConfiguration webSocketConfiguration = configuration.Channel.ShouldBeOfType<MqttClientWebSocketConfiguration>();
        webSocketConfiguration.Uri.ShouldBe(expectedUri);
        configuration.Credentials.ShouldNotBeNull();
        configuration.Credentials.GetUserName(configuration.GetMqttClientOptions()).ShouldBe("user");
        configuration.Credentials.GetPassword(configuration.GetMqttClientOptions()).ShouldBe("secret"u8.ToArray());
    }

    [Fact]
    public void ConnectViaTcp_ShouldSetChannelFromServer()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.ConnectViaTcp("tests-server");

        MqttClientConfiguration configuration = builder.Build();
        MqttClientTcpConfiguration tcpConfiguration = configuration.Channel.ShouldBeOfType<MqttClientTcpConfiguration>();
        tcpConfiguration.RemoteEndpoint.ShouldBe(new DnsEndPoint("tests-server", 1883));
    }

    [Fact]
    public void ConnectViaTcp_ShouldSetChannelFromServerAndBuilderAction()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.ConnectViaTcp("tests-server", tcp => tcp.WithProtocolType(ProtocolType.IcmpV6));

        MqttClientConfiguration configuration = builder.Build();
        MqttClientTcpConfiguration tcpConfiguration = configuration.Channel.ShouldBeOfType<MqttClientTcpConfiguration>();
        tcpConfiguration.RemoteEndpoint.ShouldBe(new DnsEndPoint("tests-server", 1883));
        tcpConfiguration.ProtocolType.ShouldBe(ProtocolType.IcmpV6);
    }

    [Fact]
    public void ConnectViaTcp_ShouldSetChannelFromServerAndPort()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.ConnectViaTcp("tests-server", 1234);

        MqttClientConfiguration configuration = builder.Build();
        MqttClientTcpConfiguration tcpConfiguration = configuration.Channel.ShouldBeOfType<MqttClientTcpConfiguration>();
        tcpConfiguration.RemoteEndpoint.ShouldBe(new DnsEndPoint("tests-server", 1234));
    }

    [Fact]
    public void ConnectViaTcp_ShouldSetChannelFromServerAndPortAndBuilderAction()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.ConnectViaTcp(
            "tests-server",
            1234,
            tcp => tcp
                .WithProtocolType(ProtocolType.IcmpV6)
                .WithAddressFamily(AddressFamily.InterNetworkV6));

        MqttClientConfiguration configuration = builder.Build();
        MqttClientTcpConfiguration tcpConfiguration = configuration.Channel.ShouldBeOfType<MqttClientTcpConfiguration>();
        tcpConfiguration.RemoteEndpoint.ShouldBe(new DnsEndPoint("tests-server", 1234));
        tcpConfiguration.ProtocolType.ShouldBe(ProtocolType.IcmpV6);
        tcpConfiguration.AddressFamily.ShouldBe(AddressFamily.InterNetworkV6);
    }

    [Fact]
    public void ConnectViaTcp_ShouldSetChannelFromEndPoint()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.ConnectViaTcp(new IPEndPoint(IPAddress.Parse("1.2.3.4"), 1234));

        MqttClientConfiguration configuration = builder.Build();
        MqttClientTcpConfiguration tcpConfiguration = configuration.Channel.ShouldBeOfType<MqttClientTcpConfiguration>();
        tcpConfiguration.RemoteEndpoint.ShouldBe(new IPEndPoint(IPAddress.Parse("1.2.3.4"), 1234));
    }

    [Fact]
    public void ConnectViaTcp_ShouldSetChannelFromEndPointAndBuilderAction()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.ConnectViaTcp(
            new IPEndPoint(IPAddress.Parse("1.2.3.4"), 1234),
            tcp => tcp
                .WithProtocolType(ProtocolType.IcmpV6)
                .WithAddressFamily(AddressFamily.InterNetworkV6));

        MqttClientConfiguration configuration = builder.Build();
        MqttClientTcpConfiguration tcpConfiguration = configuration.Channel.ShouldBeOfType<MqttClientTcpConfiguration>();
        tcpConfiguration.RemoteEndpoint.ShouldBe(new IPEndPoint(IPAddress.Parse("1.2.3.4"), 1234));
        tcpConfiguration.ProtocolType.ShouldBe(ProtocolType.IcmpV6);
        tcpConfiguration.AddressFamily.ShouldBe(AddressFamily.InterNetworkV6);
    }

    [Fact]
    public void ConnectViaTcp_ShouldSetChannelFromBuilderAction()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.ConnectViaTcp(tcp => tcp.WithRemoteEndpoint(new IPEndPoint(42, 1234)));

        MqttClientConfiguration configuration = builder.Build();
        MqttClientTcpConfiguration tcpConfiguration = configuration.Channel.ShouldBeOfType<MqttClientTcpConfiguration>();
        tcpConfiguration.RemoteEndpoint.ShouldBe(new IPEndPoint(42, 1234));
    }

    [Fact]
    public void ConnectViaWebSocket_ShouldSetChannelFromUri()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.ConnectViaWebSocket("uri");

        MqttClientConfiguration configuration = builder.Build();
        MqttClientWebSocketConfiguration webSocketConfiguration = configuration.Channel.ShouldBeOfType<MqttClientWebSocketConfiguration>();
        webSocketConfiguration.Uri.ShouldBe("uri");
    }

    [Fact]
    public void ConnectViaWebSocket_ShouldSetChannelFromUriAndBuilderAction()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.ConnectViaWebSocket("uri", webSocket => webSocket.UseProxy("proxy"));

        MqttClientConfiguration configuration = builder.Build();
        MqttClientWebSocketConfiguration webSocketConfiguration = configuration.Channel.ShouldBeOfType<MqttClientWebSocketConfiguration>();
        webSocketConfiguration.Uri.ShouldBe("uri");
        webSocketConfiguration.Proxy.ShouldNotBeNull();
        webSocketConfiguration.Proxy.Address.ShouldBe("proxy");
    }

    [Fact]
    public void ConnectViaWebSocket_ShouldSetChannelFromBuilderAction()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.ConnectViaWebSocket(webSocket => webSocket.WithUri("uri"));

        MqttClientConfiguration configuration = builder.Build();
        MqttClientWebSocketConfiguration webSocketConfiguration = configuration.Channel.ShouldBeOfType<MqttClientWebSocketConfiguration>();
        webSocketConfiguration.Uri.ShouldBe("uri");
    }

    [Fact]
    public void EnableTls_ShouldSetTlsConfiguration()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder
            .ConnectViaTcp("tests-server")
            .EnableTls(tls => tls
                .WithSslProtocol(SslProtocols.Tls12)
                .AllowUntrustedCertificates()
                .IgnoreCertificateChainErrors()
                .IgnoreCertificateRevocationErrors());

        MqttClientConfiguration configuration = builder.Build();
        MqttClientTcpConfiguration tcpConfiguration = configuration.Channel.ShouldBeOfType<MqttClientTcpConfiguration>();
        tcpConfiguration.Tls.UseTls.ShouldBeTrue();
        tcpConfiguration.Tls.SslProtocol.ShouldBe(SslProtocols.Tls12);
        tcpConfiguration.Tls.AllowUntrustedCertificates.ShouldBeTrue();
        tcpConfiguration.Tls.IgnoreCertificateChainErrors.ShouldBeTrue();
        tcpConfiguration.Tls.IgnoreCertificateRevocationErrors.ShouldBeTrue();
    }

    [Fact]
    public void EnableTls_ShouldSetUseTls_WhenConnectingViaWebSocket()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder
            .ConnectViaWebSocket("tests-server")
            .EnableTls();

        MqttClientConfiguration configuration = builder.Build();
        MqttClientWebSocketConfiguration webSocketConfiguration = configuration.Channel.ShouldBeOfType<MqttClientWebSocketConfiguration>();
        webSocketConfiguration.Tls.UseTls.ShouldBeTrue();
    }

    [Fact]
    public void DisableTls_ShouldSetUseTls_WhenConnectingViaWebSocket()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder
            .ConnectViaWebSocket("tests-server")
            .DisableTls();

        MqttClientConfiguration configuration = builder.Build();
        MqttClientWebSocketConfiguration webSocketConfiguration = configuration.Channel.ShouldBeOfType<MqttClientWebSocketConfiguration>();
        webSocketConfiguration.Tls.UseTls.ShouldBeFalse();
    }

    [Fact]
    public void EnableTls_ShouldSetUseTls_WhenConnectingViaTcp()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder
            .ConnectViaTcp("tests-server")
            .EnableTls();

        MqttClientConfiguration configuration = builder.Build();
        MqttClientTcpConfiguration tcpConfiguration = configuration.Channel.ShouldBeOfType<MqttClientTcpConfiguration>();
        tcpConfiguration.Tls.UseTls.ShouldBeTrue();
    }

    [Fact]
    public void DisableTls_ShouldSetUseTls_WhenConnectingViaTcp()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder
            .ConnectViaTcp("tests-server")
            .DisableTls();

        MqttClientConfiguration configuration = builder.Build();
        MqttClientTcpConfiguration tcpConfiguration = configuration.Channel.ShouldBeOfType<MqttClientTcpConfiguration>();
        tcpConfiguration.Tls.UseTls.ShouldBeFalse();
    }

    [Fact]
    public void EnableParallelProcessing_ShouldSetMaxDegreeOfParallelism()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.EnableParallelProcessing(42);

        MqttClientConfiguration configuration = builder.Build();
        configuration.MaxDegreeOfParallelism.ShouldBe(42);
    }

    [Fact]
    public void DisableParallelProcessing_ShouldSetMaxDegreeOfParallelism()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint().EnableParallelProcessing(42);

        builder.DisableParallelProcessing();

        MqttClientConfiguration configuration = builder.Build();
        configuration.MaxDegreeOfParallelism.ShouldBe(1);
    }

    [Fact]
    public void LimitBackpressure_ShouldSetBackpressureLimit()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.LimitBackpressure(42);

        MqttClientConfiguration configuration = builder.Build();
        configuration.BackpressureLimit.ShouldBe(42);
    }

    [Fact]
    public void WithAcknowledgmentTimeout_ShouldSetAcknowledgmentTimeout()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.WithAcknowledgmentTimeout(TimeSpan.FromSeconds(42));

        MqttClientConfiguration configuration = builder.Build();
        configuration.AcknowledgmentTimeout.ShouldBe(TimeSpan.FromSeconds(42));
    }

    [Fact]
    public void EnableTryPrivate_ShouldSetTryPrivate()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.EnableTryPrivate();

        MqttClientConfiguration configuration = builder.Build();
        configuration.TryPrivate.ShouldBeTrue();
    }

    [Fact]
    public void DisableTryPrivate_ShouldSetTryPrivate()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.DisableTryPrivate();

        MqttClientConfiguration configuration = builder.Build();
        configuration.TryPrivate.ShouldBeFalse();
    }

    [Fact]
    public void RequestCleanStart_ShouldSetCleanSession()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.RequestCleanStart();

        MqttClientConfiguration configuration = builder.Build();
        configuration.CleanSession.ShouldBeTrue();
    }

    [Fact]
    public void RequestCleanStart_ShouldPreserveExpiration()
    {
        MqttClientConfiguration configuration = GetBuilderWithValidConfigurationAndEndpoint()
            .RequestPersistentSession(TimeSpan.FromMinutes(5))
            .RequestCleanStart()
            .Build();

        configuration.CleanSession.ShouldBeTrue();
        configuration.SessionExpiryInterval.ShouldBe(300U);
    }

    [Fact]
    public void AllowPacketFragmentation_ShouldSetAllowPacketFragmentationTrue()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.AllowPacketFragmentation();

        MqttClientConfiguration configuration = builder.Build();
        configuration.AllowPacketFragmentation.ShouldBeTrue();
    }

    [Fact]
    public void DisablePacketFragmentation_ShouldSetAllowPacketFragmentationFalse()
    {
        MqttClientConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.DisablePacketFragmentation();

        MqttClientConfiguration configuration = builder.Build();
        configuration.AllowPacketFragmentation.ShouldBeFalse();
    }

    private static MqttClientConfigurationBuilder GetBuilderWithValidConfigurationAndEndpoint(IServiceProvider? serviceProvider = null) =>
        GetBuilderWithValidConfiguration(serviceProvider)
            .Produce<TestEventOne>(endpoint => endpoint.ProduceTo("topic"));

    private static MqttClientConfigurationBuilder GetBuilderWithValidConfiguration(IServiceProvider? serviceProvider = null) =>
        new MqttClientConfigurationBuilder(serviceProvider ?? Substitute.For<IServiceProvider>())
            .ConnectViaTcp("test");

    private sealed class TestEnhancedAuthenticationHandler : IMqttEnhancedAuthenticationHandler
    {
        public Task HandleEnhancedAuthenticationAsync(MqttEnhancedAuthenticationEventArgs eventArgs) => Task.CompletedTask;
    }
}
