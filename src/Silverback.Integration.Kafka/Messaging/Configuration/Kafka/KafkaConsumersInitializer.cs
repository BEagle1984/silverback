// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Messaging.Broker.Kafka;
using Silverback.Messaging.Consuming.KafkaOffsetStore;
using Silverback.Messaging.Sequences;
using Silverback.Util;

namespace Silverback.Messaging.Configuration.Kafka;

internal class KafkaConsumersInitializer : BrokerClientsInitializer
{
    private readonly KafkaClientsConfigurationActions _configurationActions;

    private readonly BrokerClientCallbacksInvokerFactory _callbacksInvokerFactory;

    private readonly IKafkaOffsetStoreFactory _offsetStoreFactory;

    private readonly ISilverbackLoggerFactory _silverbackLoggerFactory;

    private readonly ISilverbackLogger<KafkaConsumer> _consumerLogger;

    private readonly IBrokerBehaviorsProvider<IConsumerBehavior> _behaviorsProvider;

    public KafkaConsumersInitializer(
        KafkaClientsConfigurationActions configurationActions,
        BrokerClientCallbacksInvokerFactory callbacksInvokerFactory,
        IKafkaOffsetStoreFactory offsetStoreFactory,
        ISilverbackLoggerFactory silverbackLoggerFactory,
        ISilverbackLogger<KafkaConsumer> consumerLogger,
        IBrokerBehaviorsProvider<IConsumerBehavior> behaviorsProvider,
        IServiceProvider serviceProvider,
        ISilverbackLogger<KafkaConsumersInitializer> logger)
        : base(serviceProvider, logger)
    {
        _configurationActions = Check.NotNull(configurationActions);
        _callbacksInvokerFactory = Check.NotNull(callbacksInvokerFactory);
        _offsetStoreFactory = Check.NotNull(offsetStoreFactory);
        _silverbackLoggerFactory = Check.NotNull(silverbackLoggerFactory);
        _consumerLogger = Check.NotNull(consumerLogger);
        _behaviorsProvider = Check.NotNull(behaviorsProvider);
    }

    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "Lifecycle handled by the ConsumerCollection")]
    protected override void InitializeCore()
    {
        foreach (MergedAction<KafkaConsumerConfigurationBuilder> mergedAction in _configurationActions.ConsumerConfigurationActions)
        {
            KafkaConsumerConfigurationBuilder builder = new(ServiceProvider);
            mergedAction.Action.Invoke(builder);
            KafkaConsumerConfiguration configuration = BuildConfiguration(mergedAction.Key, builder.Endpoints, builder.Build);

            CheckSequenceReaders(configuration);

            IBrokerClientCallbacksInvoker callbacksInvoker =
                _callbacksInvokerFactory.Create<IKafkaClientCallback>(configuration.Callbacks);

            ConfluentConsumerWrapper confluentConsumerWrapper = new(
                mergedAction.Key,
                ServiceProvider.GetRequiredService<IConfluentConsumerBuilder>(),
                configuration,
                ServiceProvider.GetRequiredService<IConfluentAdminClientFactory>(),
                callbacksInvoker,
                _offsetStoreFactory,
                ServiceProvider,
                ServiceProvider.GetRequiredService<TimeProvider>(),
                _silverbackLoggerFactory.CreateLogger<ConfluentConsumerWrapper>());

            AddClient(confluentConsumerWrapper);

            KafkaConsumer consumer = new(
                mergedAction.Key,
                confluentConsumerWrapper,
                configuration,
                _behaviorsProvider,
                callbacksInvoker,
                _offsetStoreFactory,
                ServiceProvider,
                _consumerLogger);

            AddConsumer(consumer);
        }
    }

    // The raw messages are read only by the built-in chunk handling when the chunks are collected in memory (see
    // RawSequencerConsumerBehavior), which would ignore the custom reader
    private void CheckSequenceReaders(KafkaConsumerConfiguration configuration)
    {
        ISequenceReader[] customReaders = [.. ServiceProvider.GetServices<ISequenceReader>().Where(reader => reader.IsCustom())];

        if (customReaders.FirstOrDefault(reader => reader.HandlesRawMessages) is not { } rawMessagesReader)
            return;

        if (configuration.ProcessPartitionsIndependently &&
            customReaders.All(reader => reader.HandlesRawMessages) &&
            configuration.Endpoints.All(endpoint => endpoint.Batch == null && !endpoint.AllowStreaming))
        {
            return;
        }

        throw new BrokerConfigurationException(
            $"The sequence reader {rawMessagesReader.GetType().FullName} handles the raw messages, which is supported only by the " +
            "consumers that process each partition independently, without batches, streaming or other custom sequence readers. " +
            $"Set {nameof(ISequenceReader.HandlesRawMessages)} to false to read the deserialized messages instead.");
    }
}
