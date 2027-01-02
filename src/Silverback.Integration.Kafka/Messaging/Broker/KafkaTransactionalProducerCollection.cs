// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading.Tasks;
using JetBrains.Annotations;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Broker.Kafka;
using Silverback.Messaging.Configuration.Kafka;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Transactions;
using Silverback.Util;

namespace Silverback.Messaging.Broker;

internal class KafkaTransactionalProducerCollection : IKafkaTransactionalProducerCollection
{
    private readonly IConfluentProducerWrapperFactory _factory;

    private readonly BrokerClientCollection _clients;

    private readonly ISilverbackLogger<KafkaProducer> _producerLogger;

    private readonly IBrokerBehaviorsProvider<IProducerBehavior> _behaviorsProvider;

    private readonly IServiceProvider _serviceProvider;

    private readonly ConcurrentDictionary<string, KafkaProducer> _producersByName = new();

    public KafkaTransactionalProducerCollection(
        IConfluentProducerWrapperFactory factory,
        BrokerClientCollection clients,
        ISilverbackLogger<KafkaProducer> producerLogger,
        IBrokerBehaviorsProvider<IProducerBehavior> behaviorsProvider,
        RootServiceProvider rootServiceProvider)
    {
        _factory = Check.NotNull(factory);
        _clients = Check.NotNull(clients);
        _producerLogger = Check.NotNull(producerLogger);
        _behaviorsProvider = Check.NotNull(behaviorsProvider);

        // Ensure that the root service provider is used to resolve the necessary service, to avoid premature disposal
        _serviceProvider = rootServiceProvider.ServiceProvider;
    }

    public int Count => _producersByName.Count;

    public ValueTask<KafkaProducer> GetOrCreateAsync(
        string name,
        KafkaProducerConfiguration configuration,
        IOutboundEnvelope envelope,
        IKafkaTransaction transaction)
    {
        if (!string.IsNullOrEmpty(transaction.TransactionalIdSuffix))
            name = $"{name}|{transaction.TransactionalIdSuffix}";

        if (!_producersByName.TryGetValue(name, out KafkaProducer? producer))
        {
            FactoryArguments factoryArgument = new(
                _factory,
                _clients,
                configuration with
                {
                    TransactionalId = $"{configuration.TransactionalId}|{transaction.TransactionalIdSuffix}"
                },
                _behaviorsProvider,
                _serviceProvider,
                _producerLogger);

            producer = _producersByName.GetOrAdd(
                name,
                static (nameKey, args) =>
                {
                    IConfluentProducerWrapper client = args.ClientFactory.Create(nameKey, args.Configuration);
                    args.Clients.Add(client);

                    return new KafkaProducer(
                        nameKey,
                        client,
                        args.Configuration,
                        args.BehaviorsProvider,
                        args.ServiceProvider,
                        args.ProducerLogger);
                },
                factoryArgument);

            // Blocking, as initializing the transactions does anyway: the caller can start producing several messages without awaiting each
            // one, and the next ones would find the producer not connected yet
            producer.Client.ConnectAsync().SafeWait();
            producer.Client.InitTransactions();
        }

        return ValueTask.FromResult(producer);
    }

    [MustDisposeResource]
    public IEnumerator<KafkaProducer> GetEnumerator() => _producersByName.Values.GetEnumerator();

    [MustDisposeResource]
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    private record struct FactoryArguments(
        IConfluentProducerWrapperFactory ClientFactory,
        BrokerClientCollection Clients,
        KafkaProducerConfiguration Configuration,
        IBrokerBehaviorsProvider<IProducerBehavior> BehaviorsProvider,
        IServiceProvider ServiceProvider,
        ISilverbackLogger<KafkaProducer> ProducerLogger);
}
