// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Confluent.Kafka;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Messaging.Broker.Kafka;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Configuration.Kafka;
using Silverback.Tests.Logging;
using Silverback.Tests.Types;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Messaging.Broker.Kafka;

public class ConfluentProducerWrapperFactoryTests
{
    private readonly List<string> _invokedHandlers = [];

    private readonly List<KafkaProducerClientInfo> _clients = [];

    private Action<IProducer<byte[]?, byte[]?>, LogMessage>? _logHandler;

    [Fact]
    public void Create_ShouldCreateProducerWrapper()
    {
        KafkaProducerConfiguration configuration = new();

        IConfluentProducerWrapper producer = CreateFactory().Create("test", configuration);

        producer.ShouldBeOfType<ConfluentProducerWrapper>();
        producer.Name.ShouldBe("test");
        producer.Configuration.ShouldBeSameAs(configuration);
    }

    [Fact]
    public async Task Create_ShouldBindBrokerWideAndOwnCallbacks()
    {
        ConfluentProducerWrapperFactory factory = CreateFactory();
        await using IConfluentProducerWrapper producer1 = factory.Create("producer1", CreateConfiguration("first"));
        await using IConfluentProducerWrapper producer2 = factory.Create("producer2", CreateConfiguration("second"));

        await producer2.ConnectAsync();
        _logHandler.ShouldNotBeNull().Invoke(
            Substitute.For<IProducer<byte[]?, byte[]?>>(),
            new LogMessage("name", SyslogLevel.Info, "facility", "message"));

        _invokedHandlers.ShouldBe(["broker", "second"]);
        _clients.ShouldAllBe(client => client == new KafkaProducerClientInfo("producer2", producer2.Configuration));
    }

    private ConfluentProducerWrapperFactory CreateFactory()
    {
        IConfluentProducerBuilder producerBuilder = Substitute.For<IConfluentProducerBuilder>();
        producerBuilder.SetLogHandler(Arg.Do<Action<IProducer<byte[]?, byte[]?>, LogMessage>>(handler => _logHandler = handler))
            .Returns(producerBuilder);
        producerBuilder.SetStatisticsHandler(Arg.Any<Action<IProducer<byte[]?, byte[]?>, string>>()).Returns(producerBuilder);
        producerBuilder.SetErrorHandler(Arg.Any<Action<IProducer<byte[]?, byte[]?>, Error>>()).Returns(producerBuilder);
        producerBuilder.SetConfiguration(Arg.Any<ProducerConfig>()).Returns(producerBuilder);
        IServiceProvider serviceProvider = ServiceProviderHelper.GetServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddKafka(kafka => kafka.OnProducerLog(context => Record("broker", context))))
            .Services.AddTransient(_ => producerBuilder));

        return new ConfluentProducerWrapperFactory(
            serviceProvider.GetRequiredService<BrokerClientCallbacksInvokerFactory>(),
            serviceProvider,
            TimeProvider.System,
            new SilverbackLoggerFactorySubstitute());
    }

    private KafkaProducerConfiguration CreateConfiguration(string handlerName) =>
        new KafkaProducerConfigurationBuilder(Substitute.For<IServiceProvider>())
            .WithBootstrapServers("PLAINTEXT://tests")
            .Produce<object>(endpoint => endpoint.ProduceTo("topic1"))
            .OnLog(context => Record(handlerName, context))
            .Build();

    private void Record(string handlerName, KafkaProducerLogCallbackContext context)
    {
        _invokedHandlers.Add(handlerName);
        _clients.Add(context.Client);
    }
}
