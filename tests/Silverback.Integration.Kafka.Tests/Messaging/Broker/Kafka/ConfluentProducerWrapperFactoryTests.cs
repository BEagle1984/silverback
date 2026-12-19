// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using NSubstitute;
using Shouldly;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Messaging.Broker.Kafka;
using Silverback.Messaging.Configuration.Kafka;
using Silverback.Tests.Types;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Messaging.Broker.Kafka;

public class ConfluentProducerWrapperFactoryTests
{
    private readonly IBrokerClientCallbacksInvoker _callbacksInvoker = Substitute.For<IBrokerClientCallbacksInvoker>();

    private readonly IServiceProvider _serviceProvider = Substitute.For<IServiceProvider>();

    private readonly ISilverbackLoggerFactory _loggerFactory = new SilverbackLoggerFactorySubstitute();

    public ConfluentProducerWrapperFactoryTests()
    {
        _serviceProvider.GetService(typeof(IConfluentProducerBuilder)).Returns(Substitute.For<IConfluentProducerBuilder>());
    }

    [Fact]
    public void Create_ShouldCreateProducerWrapper()
    {
        ConfluentProducerWrapperFactory factory = new(_callbacksInvoker, _serviceProvider, TimeProvider.System, _loggerFactory);

        IConfluentProducerWrapper producer = factory.Create("test", new KafkaProducerConfiguration());

        producer.ShouldBeOfType<ConfluentProducerWrapper>();
    }
}
