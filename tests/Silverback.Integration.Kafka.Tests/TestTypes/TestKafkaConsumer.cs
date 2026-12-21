// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Messaging.Broker.Kafka;
using Silverback.Messaging.Configuration.Kafka;
using Silverback.Messaging.Consuming.KafkaOffsetStore;

namespace Silverback.Tests.Integration.Kafka.TestTypes;

// Brings the consumer in the state of an accepted stop request that isn't carried out yet, which the request itself leaves at once
public sealed class TestKafkaConsumer : KafkaConsumer
{
    public TestKafkaConsumer(
        string name,
        IConfluentConsumerWrapper client,
        KafkaConsumerConfiguration configuration,
        IBrokerBehaviorsProvider<IConsumerBehavior> behaviorsProvider,
        IBrokerClientCallbacksInvoker callbacksInvoker,
        IKafkaOffsetStoreFactory offsetStoreFactory,
        IServiceProvider serviceProvider,
        ISilverbackLogger<KafkaConsumer> logger)
        : base(name, client, configuration, behaviorsProvider, callbacksInvoker, offsetStoreFactory, serviceProvider, logger)
    {
    }

    public void CancelProcessingTokenForTest() => CancelProcessingToken();
}
