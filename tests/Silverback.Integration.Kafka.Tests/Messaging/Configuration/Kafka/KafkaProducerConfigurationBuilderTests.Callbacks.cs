// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Linq;
using Confluent.Kafka;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Messaging.Broker.Callbacks.Statistics;
using Silverback.Messaging.Configuration.Kafka;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Messaging.Configuration.Kafka;

public partial class KafkaProducerConfigurationBuilderTests
{
    [Fact]
    public void AddCallback_ShouldAddCallbacksInOrder()
    {
        KafkaProducerConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();
        TestCallback factoryCallback = new();
        TestCallback instanceCallback = new();

        builder.AddCallback<TestCallback>().ShouldBeSameAs(builder);
        builder.AddCallback(_ => factoryCallback).ShouldBeSameAs(builder);
        builder.AddCallback(instanceCallback).ShouldBeSameAs(builder);

        object[] handlers = [.. builder.Build().Callbacks.Select(callback => callback.GetHandler(Substitute.For<IServiceProvider>()))];
        handlers.Length.ShouldBe(3);
        handlers[0].ShouldBeOfType<TestCallback>().ShouldNotBeOneOf(factoryCallback, instanceCallback);
        handlers[1].ShouldBeSameAs(factoryCallback);
        handlers[2].ShouldBeSameAs(instanceCallback);
    }

    [Fact]
    public void AddCallback_ShouldNotChangeConfigurationAlreadyBuilt()
    {
        KafkaProducerConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();
        builder.AddCallback(new TestCallback());
        KafkaProducerConfiguration configuration = builder.Build();

        builder.AddCallback(new TestCallback());

        configuration.Callbacks.ShouldHaveSingleItem();
        builder.Build().Callbacks.Count.ShouldBe(2);
    }

    [Fact]
    public void Build_ShouldNotAddCallbacks_WhenNoneIsAdded() =>
        GetBuilderWithValidConfigurationAndEndpoint().Build().Callbacks.ShouldBeEmpty();

    [Fact]
    public void OnLog_ShouldAddHandler()
    {
        KafkaProducerLogCallbackContext expectedContext = new(
            new LogMessage("name", SyslogLevel.Info, "facility", "message"),
            new KafkaProducerClientInfo("client1", new KafkaProducerConfiguration()));
        KafkaProducerLogCallbackContext? receivedContext = null;
        KafkaProducerConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.OnLog(context => receivedContext = context).ShouldBeSameAs(builder);

        IKafkaProducerLogCallback callback = GetSingleCallback<IKafkaProducerLogCallback>(builder);
        callback.OnProducerLog(expectedContext);

        receivedContext.ShouldBeSameAs(expectedContext);
    }

    [Fact]
    public void OnStatistics_ShouldAddHandler()
    {
        KafkaProducerStatisticsCallbackContext expectedContext = new(
            new KafkaStatistics(),
            "{}",
            new KafkaProducerClientInfo("client1", new KafkaProducerConfiguration()));
        KafkaProducerStatisticsCallbackContext? receivedContext = null;
        KafkaProducerConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.OnStatistics(context => receivedContext = context).ShouldBeSameAs(builder);

        IKafkaProducerStatisticsCallback callback = GetSingleCallback<IKafkaProducerStatisticsCallback>(builder);
        callback.OnProducerStatistics(expectedContext);

        receivedContext.ShouldBeSameAs(expectedContext);
    }

    private static TCallback GetSingleCallback<TCallback>(KafkaProducerConfigurationBuilder builder)
        where TCallback : class =>
        builder.Build().Callbacks
            .ShouldHaveSingleItem()
            .GetHandler(Substitute.For<IServiceProvider>())
            .ShouldBeAssignableTo<TCallback>()
            .ShouldNotBeNull();

    private sealed class TestCallback : IKafkaProducerLogCallback
    {
        public void OnProducerLog(KafkaProducerLogCallbackContext context)
        {
        }
    }
}
