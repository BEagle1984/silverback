// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Linq;
using System.Threading.Tasks;
using Confluent.Kafka;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Messaging.Broker.Callbacks.Statistics;
using Silverback.Messaging.Configuration.Kafka;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Messaging.Configuration.Kafka;

public partial class KafkaConsumerConfigurationBuilderTests
{
    [Fact]
    public void AddCallback_ShouldAddCallbacksInOrder()
    {
        KafkaConsumerConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();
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
        KafkaConsumerConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();
        builder.AddCallback(new TestCallback());
        KafkaConsumerConfiguration configuration = builder.Build();

        builder.AddCallback(new TestCallback());

        configuration.Callbacks.ShouldHaveSingleItem();
        builder.Build().Callbacks.Count.ShouldBe(2);
    }

    [Fact]
    public void Build_ShouldNotAddCallbacks_WhenNoneIsAdded() =>
        GetBuilderWithValidConfigurationAndEndpoint().Build().Callbacks.ShouldBeEmpty();

    [Fact]
    public void OnPartitionsAssigned_ShouldAddHandler()
    {
        KafkaPartitionsAssignedCallbackContext expectedContext = new([new TopicPartition("topic1", 1)], Substitute.For<IKafkaConsumer>());
        KafkaPartitionsAssignedCallbackContext? receivedContext = null;
        KafkaConsumerConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.OnPartitionsAssigned(context => receivedContext = context).ShouldBeSameAs(builder);

        IKafkaPartitionsAssignedCallback callback = GetSingleCallback<IKafkaPartitionsAssignedCallback>(builder);
        callback.OnPartitionsAssigned(expectedContext);

        receivedContext.ShouldBeSameAs(expectedContext);
    }

    [Fact]
    public void OnPartitionsRevoked_ShouldAddHandler()
    {
        KafkaPartitionsRevokedCallbackContext expectedContext = new(
            [new TopicPartitionOffset("topic1", 1, 42)],
            Substitute.For<IKafkaConsumer>());
        KafkaPartitionsRevokedCallbackContext? receivedContext = null;
        KafkaConsumerConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.OnPartitionsRevoked(context => receivedContext = context).ShouldBeSameAs(builder);

        IKafkaPartitionsRevokedCallback callback = GetSingleCallback<IKafkaPartitionsRevokedCallback>(builder);
        callback.OnPartitionsRevoked(expectedContext);

        receivedContext.ShouldBeSameAs(expectedContext);
    }

    [Fact]
    public async Task OnOffsetsCommitted_ShouldAddHandler()
    {
        KafkaOffsetCommittedCallbackContext expectedContext = new(
            new CommittedOffsets([], new Error(ErrorCode.NoError)),
            Substitute.For<IKafkaConsumer>());
        KafkaOffsetCommittedCallbackContext? receivedContext = null;
        KafkaConsumerConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.OnOffsetsCommitted(context =>
        {
            receivedContext = context;
            return Task.CompletedTask;
        }).ShouldBeSameAs(builder);

        IKafkaOffsetCommittedCallback callback = GetSingleCallback<IKafkaOffsetCommittedCallback>(builder);
        await callback.OnOffsetsCommittedAsync(expectedContext);

        receivedContext.ShouldBeSameAs(expectedContext);
    }

    [Fact]
    public async Task OnEndOfPartitionReached_ShouldAddHandler()
    {
        KafkaPartitionEofCallbackContext expectedContext = new(new TopicPartition("topic1", 1), Substitute.For<IKafkaConsumer>());
        KafkaPartitionEofCallbackContext? receivedContext = null;
        KafkaConsumerConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.OnEndOfPartitionReached(context =>
        {
            receivedContext = context;
            return Task.CompletedTask;
        }).ShouldBeSameAs(builder);

        IKafkaPartitionEofCallback callback = GetSingleCallback<IKafkaPartitionEofCallback>(builder);
        await callback.OnEndOfTopicPartitionReachedAsync(expectedContext);

        receivedContext.ShouldBeSameAs(expectedContext);
    }

    [Fact]
    public async Task OnCaughtUp_ShouldAddHandler()
    {
        KafkaConsumerCaughtUpCallbackContext expectedContext = new(Substitute.For<IKafkaConsumer>());
        KafkaConsumerCaughtUpCallbackContext? receivedContext = null;
        KafkaConsumerConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.OnCaughtUp(context =>
        {
            receivedContext = context;
            return Task.CompletedTask;
        }).ShouldBeSameAs(builder);

        IKafkaConsumerCaughtUpCallback callback = GetSingleCallback<IKafkaConsumerCaughtUpCallback>(builder);
        await callback.OnConsumerCaughtUpAsync(expectedContext);

        receivedContext.ShouldBeSameAs(expectedContext);
    }

    [Fact]
    public void OnClientError_ShouldAddHandler()
    {
        KafkaConsumerErrorCallbackContext expectedContext = new(new Error(ErrorCode.Local_Fail), Substitute.For<IKafkaConsumer>());
        KafkaConsumerErrorCallbackContext? receivedContext = null;
        KafkaConsumerConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.OnClientError(context => receivedContext = context).ShouldBeSameAs(builder);

        IKafkaConsumerErrorCallback callback = GetSingleCallback<IKafkaConsumerErrorCallback>(builder);
        callback.OnConsumerError(expectedContext);

        receivedContext.ShouldBeSameAs(expectedContext);
    }

    [Fact]
    public void OnLog_ShouldAddHandler()
    {
        KafkaConsumerLogCallbackContext expectedContext = new(
            new LogMessage("name", SyslogLevel.Info, "facility", "message"),
            Substitute.For<IKafkaConsumer>());
        KafkaConsumerLogCallbackContext? receivedContext = null;
        KafkaConsumerConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.OnLog(context => receivedContext = context).ShouldBeSameAs(builder);

        IKafkaConsumerLogCallback callback = GetSingleCallback<IKafkaConsumerLogCallback>(builder);
        callback.OnConsumerLog(expectedContext);

        receivedContext.ShouldBeSameAs(expectedContext);
    }

    [Fact]
    public void OnStatistics_ShouldAddHandler()
    {
        KafkaConsumerStatisticsCallbackContext expectedContext = new(new KafkaStatistics(), "{}", Substitute.For<IKafkaConsumer>());
        KafkaConsumerStatisticsCallbackContext? receivedContext = null;
        KafkaConsumerConfigurationBuilder builder = GetBuilderWithValidConfigurationAndEndpoint();

        builder.OnStatistics(context => receivedContext = context).ShouldBeSameAs(builder);

        IKafkaConsumerStatisticsCallback callback = GetSingleCallback<IKafkaConsumerStatisticsCallback>(builder);
        callback.OnConsumerStatistics(expectedContext);

        receivedContext.ShouldBeSameAs(expectedContext);
    }

    private static TCallback GetSingleCallback<TCallback>(KafkaConsumerConfigurationBuilder builder)
        where TCallback : class =>
        builder.Build().Callbacks
            .ShouldHaveSingleItem()
            .GetHandler(Substitute.For<IServiceProvider>())
            .ShouldBeAssignableTo<TCallback>()
            .ShouldNotBeNull();

    private sealed class TestCallback : IKafkaPartitionsAssignedCallback
    {
        public void OnPartitionsAssigned(KafkaPartitionsAssignedCallbackContext context)
        {
        }
    }
}
