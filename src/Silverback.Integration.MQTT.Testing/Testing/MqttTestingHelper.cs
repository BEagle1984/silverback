// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MQTTnet;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Mqtt.Mocks;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Configuration.Mqtt;
using Silverback.Messaging.Producing.EndpointResolvers;
using Silverback.Util;

namespace Silverback.Testing;

/// <inheritdoc cref="IMqttTestingHelper" />
public partial class MqttTestingHelper : TestingHelper, IMqttTestingHelper
{
    private readonly IServiceProvider _serviceProvider;

    private readonly IInMemoryMqttBroker? _inMemoryMqttBroker;

    private readonly IServiceScopeFactory _serviceScopeFactory;

    /// <summary>
    ///     Initializes a new instance of the <see cref="MqttTestingHelper" /> class.
    /// </summary>
    /// <param name="serviceProvider">
    ///     The <see cref="IServiceProvider" />.
    /// </param>
    /// <param name="logger">
    ///     The <see cref="ISilverbackLogger" />.
    /// </param>
    public MqttTestingHelper(
        IServiceProvider serviceProvider,
        ILogger<MqttTestingHelper> logger)
        : base(serviceProvider, logger)
    {
        _serviceProvider = Check.NotNull(serviceProvider);
        _inMemoryMqttBroker = serviceProvider.GetService<IInMemoryMqttBroker>();
        _serviceScopeFactory = serviceProvider.GetRequiredService<IServiceScopeFactory>();
    }

    /// <inheritdoc cref="IMqttTestingHelper.GetClientSession" />
    public IClientSession GetClientSession(string clientId)
    {
        if (_inMemoryMqttBroker == null)
            throw new InvalidOperationException("The IInMemoryMqttBroker is not initialized.");

        return _inMemoryMqttBroker.GetClientSession(clientId);
    }

    /// <inheritdoc cref="IMqttTestingHelper.GetMessages" />
    public IReadOnlyList<MqttApplicationMessage> GetMessages(string topic)
    {
        if (_inMemoryMqttBroker == null)
            throw new InvalidOperationException("The IInMemoryMqttBroker is not initialized.");

        return _inMemoryMqttBroker.GetMessages(topic);
    }

    /// <inheritdoc cref="TestingHelper.WaitUntilAllMessagesAreConsumedCoreAsync(IReadOnlyCollection{string},CancellationToken)" />
    protected override async Task WaitUntilAllMessagesAreConsumedCoreAsync(
        IReadOnlyCollection<string> endpointNames,
        CancellationToken cancellationToken)
    {
        Check.NotNull(endpointNames);

        if (_inMemoryMqttBroker == null)
            return;

        await _inMemoryMqttBroker.WaitUntilAllMessagesAreConsumedAsync(GetTopicFilters(endpointNames), cancellationToken)
            .ConfigureAwait(false);

        // The broker returns without throwing if the token is already canceled when it's called
        cancellationToken.ThrowIfCancellationRequested();
    }

    // An empty array means all topics, also when a producer endpoint resolves its topic dynamically
    private string[] GetTopicFilters(IReadOnlyCollection<string> endpointNames)
    {
        List<string> topicFilters = [];
        bool waitAllTopics = false;

        foreach (string endpointName in endpointNames)
        {
            IEnumerable<string>? endpointTopicFilters = GetTopicFilters(endpointName);

            if (endpointTopicFilters == null)
                waitAllTopics = true;
            else
                topicFilters.AddRange(endpointTopicFilters);
        }

        return waitAllTopics ? [] : [.. topicFilters];
    }

    // A consumer endpoint can subscribe multiple topics, wildcard or shared subscriptions, which are waited for separately. Returns null
    // for a producer endpoint whose topic is resolved dynamically.
    private IEnumerable<string>? GetTopicFilters(string endpointName)
    {
        IReadOnlyCollection<ProducerEndpointConfiguration> producerEndpointConfigurations = GetProducerEndpointConfigurations(endpointName);

        if (producerEndpointConfigurations.Count > 0)
        {
            // The endpoint of another broker doesn't match any MQTT topic, like a consumer endpoint
            bool isTopicDynamic = producerEndpointConfigurations.Any(configuration =>
                configuration is MqttProducerEndpointConfiguration &&
                configuration.EndpointResolver is not MqttStaticProducerEndpointResolver);

            return isTopicDynamic ? null : producerEndpointConfigurations.Select(configuration => configuration.RawName).Distinct();
        }

        ConsumerEndpointConfiguration? consumerEndpointConfiguration = GetConsumerEndpointConfiguration(endpointName);

        // The endpoint of another broker doesn't match any MQTT topic
        if (consumerEndpointConfiguration != null)
        {
            return consumerEndpointConfiguration is MqttConsumerEndpointConfiguration mqttConsumerEndpointConfiguration
                ? mqttConsumerEndpointConfiguration.Topics
                : [consumerEndpointConfiguration.RawName];
        }

        if (IsSubscribedTopic(endpointName))
            return [endpointName];

        throw new InvalidOperationException($"Endpoint '{endpointName}' not found.");
    }

    // The topic (or filter) is subscribed by one of the consumers, or the topic matches one of the subscribed filters
    private bool IsSubscribedTopic(string topic) =>
        _serviceProvider.GetService<IConsumerCollection>()?
            .OfType<MqttConsumer>()
            .Any(consumer => consumer.EndpointsConfiguration.Any(endpoint => endpoint.Topics.Any(subscribedTopic =>
                subscribedTopic == topic || new ParsedTopic(subscribedTopic).IsMatch(topic)))) ?? false;
}
