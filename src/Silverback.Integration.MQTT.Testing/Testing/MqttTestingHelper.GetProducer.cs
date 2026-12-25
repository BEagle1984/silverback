// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Mqtt;
using Silverback.Messaging.Configuration.Mqtt;
using Silverback.Util;

namespace Silverback.Testing;

/// <content>
///     Implements the <c>GetProducer</c> methods.
/// </content>
public partial class MqttTestingHelper
{
    /// <inheritdoc cref="IMqttTestingHelper.GetProducer" />
    public IProducer GetProducer(Action<MqttClientConfigurationBuilder> configurationBuilderAction)
    {
        Check.NotNull(configurationBuilderAction);

        using IServiceScope scope = _serviceScopeFactory.CreateScope();
        MqttClientsInitializer clientsInitializer = scope.ServiceProvider.GetService<MqttClientsInitializer>() ??
                                                    throw new InvalidOperationException("The MqttClientsInitializer is not initialized.");
        MqttClientConfigurationBuilder builder = new(_serviceProvider);
        configurationBuilderAction.Invoke(builder);
        MqttClientConfiguration producerConfiguration = builder.Build();

        MqttProducer newProducer = clientsInitializer
            .InitializeProducers($"test-{Guid.NewGuid():N}", producerConfiguration, false)
            .Single();

        newProducer.Client.ConnectAsync().SafeWait();

        return newProducer;
    }

    /// <inheritdoc cref="TestingHelper.GetProducerForConsumer" />
    protected override IProducer? GetProducerForConsumer(IConsumerCollection consumers, string endpointName)
    {
        Check.NotNull(endpointName);

        ConsumerEndpointMatch<MqttConsumer, MqttConsumerEndpointConfiguration>? match =
            MqttConsumerEndpointLookup.Find(consumers, endpointName);

        if (match is { Topic: null })
            return CreateProducerForNamedEndpoint(match.Consumer.Configuration, match.EndpointConfiguration, endpointName);

        // A wildcard filter can't be a topic name and no message can be published to it
        if (ParsedTopic.IsWildcardFilter(endpointName))
        {
            throw new InvalidOperationException(
                $"Cannot produce to '{endpointName}', since it is a wildcard topic filter. " +
                "Get a producer for one of the matching topics instead, specifying its name.");
        }

        return match == null ? null : CreateProducer(match.Consumer.Configuration, match.EndpointConfiguration, match.Topic);
    }

    private static void MapConfiguration(
        MqttClientConfigurationBuilder builder,
        MqttConsumerEndpointConfiguration endpointConfiguration,
        MqttClientConfiguration clientConfiguration,
        string topic)
    {
        switch (clientConfiguration.Channel)
        {
            case MqttClientTcpConfiguration tcpChannel:
                builder.ConnectViaTcp(tcpChannel.RemoteEndpoint!);

                if (tcpChannel.Tls.UseTls)
                    builder.EnableTls();

                break;
            case MqttClientWebSocketConfiguration webSocketChannel:
                builder.ConnectViaWebSocket(webSocketChannel.Uri!);

                if (webSocketChannel.Tls.UseTls)
                    builder.EnableTls();

                break;
        }

        builder
            .WithClientId($"test-{Guid.NewGuid():N}")
            .UseProtocolVersion(clientConfiguration.ProtocolVersion)
            .DisableParallelProcessing()
            .Produce<object>(endpoint => MapEndpoint(endpoint, endpointConfiguration, topic));
    }

    private static void MapEndpoint(
        MqttProducerEndpointConfigurationBuilder<object> endpoint,
        MqttConsumerEndpointConfiguration endpointConfiguration,
        string topic)
    {
        endpoint.MirrorConsumerEndpoint(endpointConfiguration);
        endpoint.WithQualityOfServiceLevel(endpointConfiguration.QualityOfServiceLevel);
        endpoint.ProduceTo(topic);
    }

    private IProducer CreateProducerForNamedEndpoint(
        MqttClientConfiguration clientConfiguration,
        MqttConsumerEndpointConfiguration endpointConfiguration,
        string endpointName)
    {
        string? concreteTopic = endpointConfiguration.Topics
            .Select(ParsedTopic.RemoveSharedSubscriptionPrefix)
            .FirstOrDefault(topic => !ParsedTopic.IsWildcardFilter(topic));

        if (concreteTopic != null)
            return CreateProducer(clientConfiguration, endpointConfiguration, concreteTopic);

        // The friendly name can be a topic matching the endpoint's own wildcard filters, but it must not be resolved to another endpoint
        string topicName = ParsedTopic.RemoveSharedSubscriptionPrefix(endpointName);

        if (MqttConsumerEndpointLookup.IsMatchingPattern(endpointConfiguration, topicName))
            return CreateProducer(clientConfiguration, endpointConfiguration, topicName);

        throw new InvalidOperationException(
            $"Cannot produce to the endpoint '{endpointConfiguration.DisplayName}', since it only subscribes wildcard topic " +
            "filters. Get a producer for one of the matching topics instead, specifying its name.");
    }

    private IProducer CreateProducer(
        MqttClientConfiguration clientConfiguration,
        MqttConsumerEndpointConfiguration endpointConfiguration,
        string topic) =>
        GetProducer(builder => MapConfiguration(builder, endpointConfiguration, clientConfiguration, topic));
}
