// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Broker.Kafka.Mocks;
using Silverback.Messaging.Configuration.Kafka;
using Silverback.Testing;
using Silverback.Tests.Logging;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Testing.Testing;

public partial class KafkaTestingHelperTests
{
    private const string CommitTimeoutMessage = "Timeout elapsed before all message offsets could be committed";

    private static readonly TimeSpan CommitWaitTimeout = TimeSpan.FromMilliseconds(100);

    public enum CommitWaitOverload
    {
        EndpointNames,
        Timeout,
        ThrowTimeoutException,
        ThrowTimeoutExceptionAndTimeout,
        ThrowTimeoutExceptionAndTimeoutWithoutEndpoints,
        CancellationToken,
        ThrowTimeoutExceptionAndCancellationToken
    }

    [Theory]
    [InlineData(CommitWaitOverload.EndpointNames)]
    [InlineData(CommitWaitOverload.Timeout)]
    [InlineData(CommitWaitOverload.ThrowTimeoutException)]
    [InlineData(CommitWaitOverload.ThrowTimeoutExceptionAndTimeout)]
    [InlineData(CommitWaitOverload.CancellationToken)]
    [InlineData(CommitWaitOverload.ThrowTimeoutExceptionAndCancellationToken)]
    public async Task WaitUntilAllMessagesAreCommittedAsync_ShouldWaitCommitOfTopicsOfSpecifiedEndpoints(CommitWaitOverload overload)
    {
        IMockedConsumerGroup group = Substitute.For<IMockedConsumerGroup>();
        await using StartedServiceProvider serviceProvider = await CreateServiceProviderForCommitWaitAsync(group);
        KafkaTestingHelper helper = CreateHelper(serviceProvider);
        using CancellationTokenSource cancellationTokenSource = new(TestTimeout);

        await WaitUntilAllMessagesAreCommittedAsync(helper, overload, true, TestTimeout, cancellationTokenSource.Token)
            .AsTask()
            .WaitAsync(TestTimeout);

        GetWaitedTopicNames(group, nameof(IMockedConsumerGroup.WaitUntilAllMessagesAreCommittedAsync)).ShouldBe(["topic1", "topic2"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WaitUntilAllMessagesAreCommittedAsync_ShouldWaitCommitOfAllTopics_WhenNoEndpointIsSpecified(bool useDefaultTimeout)
    {
        IMockedConsumerGroup group = Substitute.For<IMockedConsumerGroup>();
        await using StartedServiceProvider serviceProvider = await CreateServiceProviderForCommitWaitAsync(group);
        KafkaTestingHelper helper = CreateHelper(serviceProvider);

        Task wait = useDefaultTimeout
            ? helper.WaitUntilAllMessagesAreCommittedAsync(true).AsTask()
            : helper.WaitUntilAllMessagesAreCommittedAsync(true, TestTimeout).AsTask();
        await wait.WaitAsync(TestTimeout);

        GetWaitedTopicNames(group, nameof(IMockedConsumerGroup.WaitUntilAllMessagesAreCommittedAsync)).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("dynamic")]
    [InlineData("topic-{0}")]
    public async Task WaitUntilAllMessagesAreCommittedAsync_ShouldWaitCommitOfAllTopics_WhenProducerEndpointTopicIsDynamic(string endpointName)
    {
        IMockedConsumerGroup group = Substitute.For<IMockedConsumerGroup>();
        await using StartedServiceProvider serviceProvider = await CreateServiceProviderAsync(
            ConfigureDynamicProducerEndpoints,
            services => services.AddSingleton(CreateConsumerGroupsSubstitute(group)));

        await serviceProvider.GetRequiredService<IKafkaTestingHelper>().WaitUntilAllMessagesAreCommittedAsync(TestTimeout, endpointName);

        GetWaitedTopicNames(group, nameof(IMockedConsumerGroup.WaitUntilAllMessagesAreCommittedAsync)).ShouldBeEmpty();
    }

    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    [Theory]
    [InlineData(CommitWaitOverload.Timeout)]
    [InlineData(CommitWaitOverload.ThrowTimeoutExceptionAndTimeout)]
    [InlineData(CommitWaitOverload.ThrowTimeoutExceptionAndTimeoutWithoutEndpoints)]
    [InlineData(CommitWaitOverload.CancellationToken)]
    [InlineData(CommitWaitOverload.ThrowTimeoutExceptionAndCancellationToken)]
    public async Task WaitUntilAllMessagesAreCommittedAsync_ShouldThrowTimeoutException_WhenTimeoutElapses(CommitWaitOverload overload)
    {
        IMockedConsumerGroup group = Substitute.For<IMockedConsumerGroup>();
        group.WaitUntilAllMessagesAreCommittedAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns(call => new ValueTask(Task.Delay(Timeout.InfiniteTimeSpan, call.Arg<CancellationToken>())));
        await using StartedServiceProvider serviceProvider = await CreateServiceProviderForCommitWaitAsync(group);
        KafkaTestingHelper helper = CreateHelper(serviceProvider);
        using CancellationTokenSource cancellationTokenSource = new(CommitWaitTimeout);

        TimeoutException exception = await Should.ThrowAsync<TimeoutException>(
            WaitUntilAllMessagesAreCommittedAsync(helper, overload, true, CommitWaitTimeout, cancellationTokenSource.Token)
                .AsTask()
                .WaitAsync(TestTimeout));

        exception.Message.ShouldBe(CommitTimeoutMessage);
    }

    [Theory]
    [InlineData(CommitWaitOverload.EndpointNames)]
    [InlineData(CommitWaitOverload.Timeout)]
    [InlineData(CommitWaitOverload.ThrowTimeoutException)]
    [InlineData(CommitWaitOverload.ThrowTimeoutExceptionAndTimeout)]
    [InlineData(CommitWaitOverload.ThrowTimeoutExceptionAndTimeoutWithoutEndpoints)]
    [InlineData(CommitWaitOverload.CancellationToken)]
    [InlineData(CommitWaitOverload.ThrowTimeoutExceptionAndCancellationToken)]
    public async Task WaitUntilAllMessagesAreCommittedAsync_ShouldThrowTimeoutException_WhenWaitIsCanceled(CommitWaitOverload overload)
    {
        IMockedConsumerGroup group = CreateCanceledCommitWaitConsumerGroup();
        await using StartedServiceProvider serviceProvider = await CreateServiceProviderForCommitWaitAsync(group);
        KafkaTestingHelper helper = CreateHelper(serviceProvider);
        using CancellationTokenSource cancellationTokenSource = new(TestTimeout);

        TimeoutException exception = await Should.ThrowAsync<TimeoutException>(
            WaitUntilAllMessagesAreCommittedAsync(helper, overload, true, TestTimeout, cancellationTokenSource.Token)
                .AsTask()
                .WaitAsync(TestTimeout));

        exception.Message.ShouldBe(CommitTimeoutMessage);
    }

    [Theory]
    [InlineData(CommitWaitOverload.ThrowTimeoutException)]
    [InlineData(CommitWaitOverload.ThrowTimeoutExceptionAndTimeout)]
    [InlineData(CommitWaitOverload.ThrowTimeoutExceptionAndTimeoutWithoutEndpoints)]
    [InlineData(CommitWaitOverload.ThrowTimeoutExceptionAndCancellationToken)]
    public async Task WaitUntilAllMessagesAreCommittedAsync_ShouldLogWarning_WhenWaitIsCanceledAndThrowTimeoutExceptionIsFalse(
        CommitWaitOverload overload)
    {
        IMockedConsumerGroup group = CreateCanceledCommitWaitConsumerGroup();
        LoggerSubstitute<KafkaTestingHelper> logger = new(LogLevel.Trace);
        await using StartedServiceProvider serviceProvider = await CreateServiceProviderForCommitWaitAsync(group);
        KafkaTestingHelper helper = CreateHelper(serviceProvider, logger);
        using CancellationTokenSource cancellationTokenSource = new(TestTimeout);

        await WaitUntilAllMessagesAreCommittedAsync(helper, overload, false, TestTimeout, cancellationTokenSource.Token)
            .AsTask()
            .WaitAsync(TestTimeout);

        logger.Received(LogLevel.Warning, typeof(OperationCanceledException), CommitTimeoutMessage);
    }

    // The consumers are enumerated in the order of the dictionary keyed by their names, which depends on both the names and the
    // registration order, so both are swapped to cover either enumeration order
    [Theory]
    [InlineData("consumer1", "consumer2", true)]
    [InlineData("consumer1", "consumer2", false)]
    [InlineData("consumer2", "consumer1", true)]
    [InlineData("consumer2", "consumer1", false)]
    public async Task WaitUntilAllMessagesAreCommittedAsync_ShouldPreferConsumerEndpointFriendlyNameOverTopicName(
        string friendlyNameConsumerName,
        string topicNameConsumerName,
        bool registerFriendlyNameMatchFirst)
    {
        IMockedConsumerGroup group = Substitute.For<IMockedConsumerGroup>();
        await using StartedServiceProvider serviceProvider = await CreateServiceProviderAsync(
            clients =>
            {
                if (registerFriendlyNameMatchFirst)
                {
                    clients
                        .AddConsumer(friendlyNameConsumerName, ConfigureFriendlyNameMatch)
                        .AddConsumer(topicNameConsumerName, ConfigureTopicNameMatch);
                }
                else
                {
                    clients
                        .AddConsumer(topicNameConsumerName, ConfigureTopicNameMatch)
                        .AddConsumer(friendlyNameConsumerName, ConfigureFriendlyNameMatch);
                }
            },
            services => services.AddSingleton(CreateConsumerGroupsSubstitute(group)));
        KafkaTestingHelper helper = CreateHelper(serviceProvider);

        await helper.WaitUntilAllMessagesAreCommittedAsync(TestTimeout, "shared").AsTask().WaitAsync(TestTimeout);

        GetWaitedTopicNames(group, nameof(IMockedConsumerGroup.WaitUntilAllMessagesAreCommittedAsync)).ShouldBe(["topic1"]);

        static void ConfigureFriendlyNameMatch(KafkaConsumerConfigurationBuilder consumer) => consumer
            .WithGroupId("group1")
            .Consume("shared", endpoint => endpoint.ConsumeFrom("topic1"));

        static void ConfigureTopicNameMatch(KafkaConsumerConfigurationBuilder consumer) => consumer
            .WithGroupId("group2")
            .Consume("other", endpoint => endpoint.ConsumeFrom("shared"));
    }

    [Fact]
    public async Task WaitUntilAllMessagesAreCommittedAsync_ShouldThrow_WhenEndpointIsNotFound()
    {
        IMockedConsumerGroup group = Substitute.For<IMockedConsumerGroup>();
        await using StartedServiceProvider serviceProvider = await CreateServiceProviderForCommitWaitAsync(group);
        KafkaTestingHelper helper = CreateHelper(serviceProvider);

        Exception exception = await Should.ThrowAsync<InvalidOperationException>(
            helper.WaitUntilAllMessagesAreCommittedAsync(TestTimeout, "topic3").AsTask().WaitAsync(TestTimeout));

        exception.Message.ShouldBe("Endpoint 'topic3' not found.");
    }

    [Fact]
    public async Task WaitUntilAllMessagesAreCommittedAsync_ShouldReturnImmediately_WhenMockedKafkaIsNotRegistered()
    {
        await using ServiceProvider serviceProvider = new ServiceCollection().BuildServiceProvider();
        KafkaTestingHelper helper = CreateHelper(serviceProvider);

        await Should.NotThrowAsync(helper.WaitUntilAllMessagesAreCommittedAsync(TestTimeout, "unknown").AsTask().WaitAsync(TestTimeout));
    }

    private static Task<StartedServiceProvider> CreateServiceProviderForCommitWaitAsync(IMockedConsumerGroup group) =>
        CreateServiceProviderAsync(
            clients => clients
                .AddProducer(producer => producer.Produce<object>("producer", endpoint => endpoint.ProduceTo("topic1")))
                .AddConsumer(consumer => consumer
                    .WithGroupId("group1")
                    .Consume("consumer", endpoint => endpoint.ConsumeFrom("topic2"))),
            services => services.AddSingleton(CreateConsumerGroupsSubstitute(group)));

    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    private static IMockedConsumerGroup CreateCanceledCommitWaitConsumerGroup()
    {
        IMockedConsumerGroup group = Substitute.For<IMockedConsumerGroup>();
        group.WaitUntilAllMessagesAreCommittedAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromException(new OperationCanceledException()));

        return group;
    }

    private static ValueTask WaitUntilAllMessagesAreCommittedAsync(
        KafkaTestingHelper helper,
        CommitWaitOverload overload,
        bool throwTimeoutException,
        TimeSpan timeout,
        CancellationToken cancellationToken) =>
        overload switch
        {
            CommitWaitOverload.EndpointNames => helper.WaitUntilAllMessagesAreCommittedAsync("producer", "consumer"),
            CommitWaitOverload.Timeout => helper.WaitUntilAllMessagesAreCommittedAsync(timeout, "producer", "consumer"),
            CommitWaitOverload.ThrowTimeoutException => helper.WaitUntilAllMessagesAreCommittedAsync(throwTimeoutException, "producer", "consumer"),
            CommitWaitOverload.ThrowTimeoutExceptionAndTimeout =>
                helper.WaitUntilAllMessagesAreCommittedAsync(throwTimeoutException, timeout, "producer", "consumer"),
            CommitWaitOverload.ThrowTimeoutExceptionAndTimeoutWithoutEndpoints =>
                helper.WaitUntilAllMessagesAreCommittedAsync(throwTimeoutException, timeout),
            CommitWaitOverload.CancellationToken => helper.WaitUntilAllMessagesAreCommittedAsync(cancellationToken, "producer", "consumer"),
            CommitWaitOverload.ThrowTimeoutExceptionAndCancellationToken =>
                helper.WaitUntilAllMessagesAreCommittedAsync(throwTimeoutException, cancellationToken, "producer", "consumer"),
            _ => throw new ArgumentOutOfRangeException(nameof(overload), overload, null)
        };
}
