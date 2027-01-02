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
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Messaging.Broker.Callbacks.Statistics;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Configuration.Kafka;
using Silverback.Tests.Logging;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Messaging.Configuration;

public class KafkaOptionsBuilderTests
{
    [Fact]
    public async Task AddCallback_ShouldAddBrokerWideCallbacksInvokedBeforeClientOnes()
    {
        List<object> invokedHandlers = [];
        TestCallback factoryCallback = new();
        TestCallback instanceCallback = new();
        TestCallback clientCallback = new();
        IBrokerClientCallbacksInvoker invoker = GetInvoker(
            builder =>
            {
                builder.AddCallback<TestCallback>().ShouldBeSameAs(builder);
                builder.AddCallback(_ => factoryCallback).ShouldBeSameAs(builder);
                builder.AddCallback(instanceCallback).ShouldBeSameAs(builder);
            },
            BrokerCallbackRegistration.FromInstance(clientCallback));

        await invoker.InvokeAsync<IKafkaPartitionsAssignedCallback>(callback =>
        {
            invokedHandlers.Add(callback);
            return Task.CompletedTask;
        });

        invokedHandlers.Count.ShouldBe(4);
        invokedHandlers[0].ShouldBeOfType<TestCallback>().ShouldNotBeOneOf(factoryCallback, instanceCallback, clientCallback);
        invokedHandlers[1].ShouldBeSameAs(factoryCallback);
        invokedHandlers[2].ShouldBeSameAs(instanceCallback);
        invokedHandlers[3].ShouldBeSameAs(clientCallback);
    }

    [Fact]
    public void OnPartitionsAssigned_ShouldAddHandler()
    {
        KafkaPartitionsAssignedCallbackContext expectedContext = new([new TopicPartition("topic1", 1)], Substitute.For<IKafkaConsumer>());
        KafkaPartitionsAssignedCallbackContext? receivedContext = null;
        IBrokerClientCallbacksInvoker invoker = GetInvoker(builder => builder.OnPartitionsAssigned(context => receivedContext = context));

        invoker.Invoke<IKafkaPartitionsAssignedCallback>(callback => callback.OnPartitionsAssigned(expectedContext));

        receivedContext.ShouldBeSameAs(expectedContext);
    }

    [Fact]
    public void OnPartitionsRevoked_ShouldAddHandler()
    {
        KafkaPartitionsRevokedCallbackContext expectedContext = new(
            [new TopicPartitionOffset("topic1", 1, 42)],
            Substitute.For<IKafkaConsumer>());
        KafkaPartitionsRevokedCallbackContext? receivedContext = null;
        IBrokerClientCallbacksInvoker invoker = GetInvoker(builder => builder.OnPartitionsRevoked(context => receivedContext = context));

        invoker.Invoke<IKafkaPartitionsRevokedCallback>(callback => callback.OnPartitionsRevoked(expectedContext));

        receivedContext.ShouldBeSameAs(expectedContext);
    }

    [Fact]
    public async Task OnOffsetsCommitted_ShouldAddHandler()
    {
        KafkaOffsetCommittedCallbackContext expectedContext = new(
            new CommittedOffsets([], new Error(ErrorCode.NoError)),
            Substitute.For<IKafkaConsumer>());
        KafkaOffsetCommittedCallbackContext? receivedContext = null;
        IBrokerClientCallbacksInvoker invoker = GetInvoker(builder => builder.OnOffsetsCommitted(context =>
        {
            receivedContext = context;
            return Task.CompletedTask;
        }));

        await invoker.InvokeAsync<IKafkaOffsetCommittedCallback>(callback => callback.OnOffsetsCommittedAsync(expectedContext));

        receivedContext.ShouldBeSameAs(expectedContext);
    }

    [Fact]
    public async Task OnEndOfPartitionReached_ShouldAddHandler()
    {
        KafkaPartitionEofCallbackContext expectedContext = new(new TopicPartition("topic1", 1), Substitute.For<IKafkaConsumer>());
        KafkaPartitionEofCallbackContext? receivedContext = null;
        IBrokerClientCallbacksInvoker invoker = GetInvoker(builder => builder.OnEndOfPartitionReached(context =>
        {
            receivedContext = context;
            return Task.CompletedTask;
        }));

        await invoker.InvokeAsync<IKafkaPartitionEofCallback>(callback => callback.OnEndOfTopicPartitionReachedAsync(expectedContext));

        receivedContext.ShouldBeSameAs(expectedContext);
    }

    [Fact]
    public async Task OnCaughtUp_ShouldAddHandler()
    {
        KafkaConsumerCaughtUpCallbackContext expectedContext = new(Substitute.For<IKafkaConsumer>());
        KafkaConsumerCaughtUpCallbackContext? receivedContext = null;
        IBrokerClientCallbacksInvoker invoker = GetInvoker(builder => builder.OnCaughtUp(context =>
        {
            receivedContext = context;
            return Task.CompletedTask;
        }));

        await invoker.InvokeAsync<IKafkaConsumerCaughtUpCallback>(callback => callback.OnConsumerCaughtUpAsync(expectedContext));

        receivedContext.ShouldBeSameAs(expectedContext);
    }

    [Fact]
    public void OnClientError_ShouldAddHandler()
    {
        KafkaConsumerErrorCallbackContext expectedContext = new(new Error(ErrorCode.Local_Fail), Substitute.For<IKafkaConsumer>());
        KafkaConsumerErrorCallbackContext? receivedContext = null;
        IBrokerClientCallbacksInvoker invoker = GetInvoker(builder => builder.OnClientError(context => receivedContext = context));

        invoker.Invoke<IKafkaConsumerErrorCallback>(callback => callback.OnConsumerError(expectedContext));

        receivedContext.ShouldBeSameAs(expectedContext);
    }

    [Fact]
    public void OnConsumerLog_ShouldAddHandler()
    {
        KafkaConsumerLogCallbackContext expectedContext = new(
            new LogMessage("name", SyslogLevel.Info, "facility", "message"),
            Substitute.For<IKafkaConsumer>());
        KafkaConsumerLogCallbackContext? receivedContext = null;
        IBrokerClientCallbacksInvoker invoker = GetInvoker(builder => builder.OnConsumerLog(context => receivedContext = context));

        invoker.Invoke<IKafkaConsumerLogCallback>(callback => callback.OnConsumerLog(expectedContext));

        receivedContext.ShouldBeSameAs(expectedContext);
    }

    [Fact]
    public void OnConsumerStatistics_ShouldAddHandler()
    {
        KafkaConsumerStatisticsCallbackContext expectedContext = new(new KafkaStatistics(), "{}", Substitute.For<IKafkaConsumer>());
        KafkaConsumerStatisticsCallbackContext? receivedContext = null;
        IBrokerClientCallbacksInvoker invoker = GetInvoker(builder => builder.OnConsumerStatistics(context => receivedContext = context));

        invoker.Invoke<IKafkaConsumerStatisticsCallback>(callback => callback.OnConsumerStatistics(expectedContext));

        receivedContext.ShouldBeSameAs(expectedContext);
    }

    [Fact]
    public void OnProducerLog_ShouldAddHandler()
    {
        KafkaProducerLogCallbackContext expectedContext = new(
            new LogMessage("name", SyslogLevel.Info, "facility", "message"),
            new KafkaProducerClientInfo("client1", new KafkaProducerConfiguration()));
        KafkaProducerLogCallbackContext? receivedContext = null;
        IBrokerClientCallbacksInvoker invoker = GetInvoker(builder => builder.OnProducerLog(context => receivedContext = context));

        invoker.Invoke<IKafkaProducerLogCallback>(callback => callback.OnProducerLog(expectedContext));

        receivedContext.ShouldBeSameAs(expectedContext);
    }

    [Fact]
    public void OnProducerStatistics_ShouldAddHandler()
    {
        KafkaProducerStatisticsCallbackContext expectedContext = new(
            new KafkaStatistics(),
            "{}",
            new KafkaProducerClientInfo("client1", new KafkaProducerConfiguration()));
        KafkaProducerStatisticsCallbackContext? receivedContext = null;
        IBrokerClientCallbacksInvoker invoker = GetInvoker(builder => builder.OnProducerStatistics(context => receivedContext = context));

        invoker.Invoke<IKafkaProducerStatisticsCallback>(callback => callback.OnProducerStatistics(expectedContext));

        receivedContext.ShouldBeSameAs(expectedContext);
    }

    private static IBrokerClientCallbacksInvoker GetInvoker(
        Action<KafkaOptionsBuilder> configureAction,
        params BrokerCallbackRegistration[] clientCallbacks) =>
        ServiceProviderHelper.GetServiceProvider(services => services
                .AddFakeLogger()
                .AddSilverback()
                .WithConnectionToMessageBroker(options => options.AddKafka(configureAction)))
            .GetRequiredService<BrokerClientCallbacksInvokerFactory>()
            .Create<IKafkaClientCallback>(clientCallbacks);

    private sealed class TestCallback : IKafkaPartitionsAssignedCallback
    {
        public void OnPartitionsAssigned(KafkaPartitionsAssignedCallbackContext context)
        {
        }
    }
}
