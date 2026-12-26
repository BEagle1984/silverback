// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Silverback.Collections;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Broker.Mqtt;
using Silverback.Messaging.Sequences;
using Silverback.Util;

namespace Silverback.Messaging.Configuration.Mqtt;

internal class MqttClientsInitializer : BrokerClientsInitializer
{
    private readonly MqttClientsConfigurationActions _configurationActions;

    private readonly IMqttClientWrapperFactory _clientWrapperFactory;

    private readonly ISilverbackLogger<MqttProducer> _producerLogger;

    private readonly IBrokerBehaviorsProvider<IProducerBehavior> _producerBehaviorsProvider;

    private readonly ISilverbackLogger<MqttConsumer> _consumerLogger;

    private readonly IBrokerBehaviorsProvider<IConsumerBehavior> _consumerBehaviorsProvider;

    public MqttClientsInitializer(
        MqttClientsConfigurationActions configurationActions,
        IMqttClientWrapperFactory clientWrapperFactory,
        ISilverbackLogger<MqttProducer> producerLogger,
        IBrokerBehaviorsProvider<IProducerBehavior> producerBehaviorsProvider,
        ISilverbackLogger<MqttConsumer> consumerLogger,
        IBrokerBehaviorsProvider<IConsumerBehavior> consumerBehaviorsProvider,
        IServiceProvider serviceProvider,
        ISilverbackLogger<MqttClientsInitializer> logger)
        : base(serviceProvider, logger)
    {
        _configurationActions = Check.NotNull(configurationActions);
        _clientWrapperFactory = Check.NotNull(clientWrapperFactory);
        _producerLogger = Check.NotNull(producerLogger);
        _producerBehaviorsProvider = Check.NotNull(producerBehaviorsProvider);
        _consumerLogger = Check.NotNull(consumerLogger);
        _consumerBehaviorsProvider = Check.NotNull(consumerBehaviorsProvider);
    }

    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "Lifecycle handled by the ProducerCollection")]
    internal IReadOnlyCollection<MqttProducer> InitializeProducers(string name, MqttClientConfiguration configuration, bool routing = true)
    {
        IMqttClientWrapper mqttClientWrapper = _clientWrapperFactory.Create(name, configuration);

        AddClient(mqttClientWrapper);

        return InitializeProducers(name, configuration, mqttClientWrapper, routing);
    }

    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "Lifecycle handled by the BrokerClientCollection")]
    protected override void InitializeCore()
    {
        foreach (MergedAction<MqttClientConfigurationBuilder> mergedAction in _configurationActions.ConfigurationActions)
        {
            MqttClientConfigurationBuilder configurationBuilder = new(ServiceProvider);
            mergedAction.Action.Invoke(configurationBuilder);
            MqttClientConfiguration configuration = BuildConfiguration(
                mergedAction.Key,
                configurationBuilder.Endpoints,
                configurationBuilder.Build);

            IMqttClientWrapper mqttClientWrapper = _clientWrapperFactory.Create(mergedAction.Key, configuration);

            AddClient(mqttClientWrapper);

            InitializeProducers(mergedAction.Key, configuration, mqttClientWrapper);
            InitializeConsumer(mergedAction.Key, configuration, mqttClientWrapper);
        }
    }

    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "Lifecycle handled by the ConsumerCollection")]
    private void InitializeConsumer(string id, MqttClientConfiguration configuration, IMqttClientWrapper mqttClientWrapper)
    {
        if (configuration.ConsumerEndpoints.Count < 1)
            return;

        CheckSequenceReaders();

        MqttClientConfiguration consumerConfiguration = configuration with
        {
            ProducerEndpoints = ValueReadOnlyCollection.Empty<MqttProducerEndpointConfiguration>()
        };

        MqttConsumer consumer = new(
            id,
            mqttClientWrapper,
            consumerConfiguration,
            _consumerBehaviorsProvider,
            ServiceProvider,
            _consumerLogger);

        AddConsumer(consumer);
    }

    // The raw messages are read only by the built-in chunk handling (see RawSequencerConsumerBehavior), which would ignore the custom reader
    private void CheckSequenceReaders()
    {
        ISequenceReader? customReader = ServiceProvider.GetServices<ISequenceReader>()
            .FirstOrDefault(reader => reader.HandlesRawMessages && reader.IsCustom());

        if (customReader == null)
            return;

        throw new BrokerConfigurationException(
            $"The sequence reader {customReader.GetType().FullName} handles the raw messages, " +
            "which isn't supported by the MQTT consumers, even if it ignores their messages. " +
            $"Set {nameof(ISequenceReader.HandlesRawMessages)} to false to read the deserialized messages instead.");
    }

    private List<MqttProducer> InitializeProducers(
        string name,
        MqttClientConfiguration configuration,
        IMqttClientWrapper mqttClientWrapper,
        bool routing = true)
    {
        int i = 0;
        List<MqttProducer> producers = [];

        foreach (MqttProducerEndpointConfiguration endpointConfiguration in configuration.ProducerEndpoints)
        {
            MqttClientConfiguration producerConfiguration = configuration with
            {
                ConsumerEndpoints = ValueReadOnlyCollection.Empty<MqttConsumerEndpointConfiguration>(),
                ProducerEndpoints = new[] { endpointConfiguration }.AsValueReadOnlyCollection()
            };

            MqttProducer producer = new(
                configuration.ProducerEndpoints.Count > 1 ? $"{name}-{++i}" : name,
                mqttClientWrapper,
                producerConfiguration,
                _producerBehaviorsProvider,
                ServiceProvider,
                _producerLogger);

            AddProducer(producer, routing);

            producers.Add(producer);
        }

        return producers;
    }
}
