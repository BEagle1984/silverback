// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Linq;
using Confluent.Kafka;
using Microsoft.Extensions.DependencyInjection;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Kafka;
using Silverback.Messaging.Configuration.Kafka;
using Silverback.Util;

namespace Silverback.Testing;

/// <content>
///     Implements the <c>GetProducer</c> methods.
/// </content>
public partial class KafkaTestingHelper
{
    /// <inheritdoc cref="IKafkaTestingHelper.GetProducer" />
    public IProducer GetProducer(Action<KafkaProducerConfigurationBuilder> configurationBuilderAction)
    {
        Check.NotNull(configurationBuilderAction);

        using IServiceScope scope = _serviceScopeFactory.CreateScope();
        KafkaProducersInitializer producersInitializer = scope.ServiceProvider.GetService<KafkaProducersInitializer>() ??
                                                         throw new InvalidOperationException("The KafkaProducersInitializer is not initialized.");
        KafkaProducerConfigurationBuilder builder = new(_serviceProvider);
        configurationBuilderAction.Invoke(builder);
        KafkaProducerConfiguration producerConfiguration = builder.Build();

        IProducer newProducer = producersInitializer
            .InitializeProducers($"test-{Guid.NewGuid():N}", producerConfiguration, false)
            .Single();

        if (newProducer is KafkaProducer kafkaProducer)
            kafkaProducer.Client.ConnectAsync().SafeWait();

        return newProducer;
    }

    /// <inheritdoc cref="TestingHelper.GetProducerForConsumer" />
    protected override IProducer? GetProducerForConsumer(IConsumerCollection consumers, string endpointName)
    {
        ConsumerEndpointMatch<IKafkaConsumer, KafkaConsumerEndpointConfiguration>? match =
            KafkaConsumerEndpointLookup.Find(consumers, endpointName);

        if (match is { Topic: null })
            return CreateProducerForNamedEndpoint(match.Consumer, match.EndpointConfiguration, endpointName);

        if (KafkaTopicPattern.IsPattern(endpointName))
        {
            throw new InvalidOperationException(
                $"Cannot produce to '{endpointName}', since it is a topic pattern. " +
                "Get a producer for one of the matching topics instead, specifying its name.");
        }

        if (match == null)
            return null;

        // Produce to the configured partition, if the topic is statically assigned
        TopicPartition topicPartition =
            match.EndpointConfiguration.TopicPartitions
                .FirstOrDefault(topicPartition => topicPartition.Topic == match.Topic)?.TopicPartition ??
            new TopicPartition(match.Topic, Partition.Any);

        return CreateProducer(match.Consumer, match.EndpointConfiguration, topicPartition);
    }

    private static void MapEndpoint(
        KafkaProducerEndpointConfigurationBuilder<object> endpoint,
        KafkaConsumerEndpointConfiguration endpointConfiguration,
        TopicPartition topicPartition)
    {
        endpoint.MirrorConsumerEndpoint(endpointConfiguration);
        endpoint.ProduceTo(topicPartition);
    }

    private IProducer CreateProducerForNamedEndpoint(
        IKafkaConsumer consumer,
        KafkaConsumerEndpointConfiguration endpointConfiguration,
        string endpointName)
    {
        TopicPartitionOffset? topicPartition =
            endpointConfiguration.TopicPartitions.FirstOrDefault(topicPartition => !KafkaTopicPattern.IsPattern(topicPartition.Topic));

        if (topicPartition != null)
            return CreateProducer(consumer, endpointConfiguration, topicPartition.TopicPartition);

        // The friendly name can be a topic matching the endpoint's own patterns, but it must not be resolved to another endpoint
        if (KafkaConsumerEndpointLookup.IsMatchingPattern(consumer, endpointConfiguration, endpointName))
            return CreateProducer(consumer, endpointConfiguration, new TopicPartition(endpointName, Partition.Any));

        throw new InvalidOperationException(
            $"Cannot produce to the endpoint '{endpointConfiguration.DisplayName}', since it only subscribes topic patterns. " +
            "Get a producer for one of the matching topics instead, specifying its name.");
    }

    private IProducer CreateProducer(
        IKafkaConsumer consumer,
        KafkaConsumerEndpointConfiguration endpointConfiguration,
        TopicPartition topicPartition) =>
        GetProducer(producer => producer
            .WithBootstrapServers(consumer.Configuration.BootstrapServers)
            .Produce<object>(endpoint => MapEndpoint(endpoint, endpointConfiguration, topicPartition)));
}
