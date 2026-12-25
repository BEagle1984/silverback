// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Shouldly;
using Silverback.Lock;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Producing.TransactionalOutbox;
using Silverback.Testing;
using Silverback.Tests.Logging;
using Silverback.Tests.Types;
using Xunit;

namespace Silverback.Tests.Integration.Testing.Testing;

public partial class TestingHelperTests
{
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromMilliseconds(100);

    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(5);

    [Fact]
    public void Spy_ShouldReturnRegisteredSpy()
    {
        IIntegrationSpy spy = Substitute.For<IIntegrationSpy>();
        TestTestingHelper testingHelper = CreateTestingHelper(services => services.AddSingleton(spy));

        testingHelper.Spy.ShouldBeSameAs(spy);
    }

    [Fact]
    public void Spy_ShouldThrow_WhenSpyIsNotRegistered()
    {
        TestTestingHelper testingHelper = CreateTestingHelper();

        InvalidOperationException exception = Should.Throw<InvalidOperationException>(() => testingHelper.Spy);

        exception.Message.ShouldBe(
            "The IIntegrationSpy couldn't be resolved. Register it calling AddIntegrationSpy or AddIntegrationSpyAndSubscriber.");
    }

    [Theory]
    [InlineData("producer1", "producer-topic1")]
    [InlineData("producer-topic1", "producer-topic1")]
    [InlineData("consumer1", "consumer-topic1")]
    [InlineData("consumer-topic1", "consumer-topic1")]
    public void GetEndpointRawName_ShouldReturnRawNameOfMatchingEndpoint(string endpointName, string expectedRawName)
    {
        TestTestingHelper testingHelper = CreateTestingHelper(
            services => services
                .AddSingleton<IProducerCollection>(new TestProducerCollection { CreateProducer("producer-topic1", "producer1") })
                .AddSingleton<IConsumerCollection>(new ConsumerCollection { CreateConsumer("consumer", "consumer-topic1", "consumer1") }));

        string rawName = testingHelper.GetRawName(endpointName);

        rawName.ShouldBe(expectedRawName);
    }

    [Fact]
    public void GetEndpointRawName_ShouldPreferProducerEndpoint()
    {
        TestTestingHelper testingHelper = CreateTestingHelper(
            services => services
                .AddSingleton<IProducerCollection>(new TestProducerCollection { CreateProducer("producer-topic", "shared") })
                .AddSingleton<IConsumerCollection>(new ConsumerCollection { CreateConsumer("consumer", "consumer-topic", "shared") }));

        string rawName = testingHelper.GetRawName("shared");

        rawName.ShouldBe("producer-topic");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GetEndpointRawName_ShouldPreferConsumerEndpointFriendlyNameOverRawName(bool registerFriendlyNameMatchFirst)
    {
        IConsumer friendlyNameConsumer = CreateConsumer("consumer1", "topic1", "shared");
        IConsumer rawNameConsumer = CreateConsumer("consumer2", "shared", "endpoint2");
        TestConsumerCollection consumers = registerFriendlyNameMatchFirst
            ? [friendlyNameConsumer, rawNameConsumer]
            : [rawNameConsumer, friendlyNameConsumer];
        TestTestingHelper testingHelper = CreateTestingHelper(services => services.AddSingleton<IConsumerCollection>(consumers));

        string rawName = testingHelper.GetRawName("shared");

        rawName.ShouldBe("topic1");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GetEndpointRawName_ShouldThrow_WhenEndpointIsNotFound(bool registerClients)
    {
        TestTestingHelper testingHelper = registerClients
            ? CreateTestingHelper(
                services => services
                    .AddSingleton<IProducerCollection>(new TestProducerCollection { CreateProducer("producer-topic", "producer") })
                    .AddSingleton<IConsumerCollection>(new ConsumerCollection { CreateConsumer("consumer", "consumer-topic", "consumer") }))
            : CreateTestingHelper();

        InvalidOperationException exception = Should.Throw<InvalidOperationException>(() => testingHelper.GetRawName("unknown"));

        exception.Message.ShouldBe("Endpoint 'unknown' not found.");
    }

    [Fact]
    public void GetEndpointRawName_ShouldThrow_WhenNameIsOneOfTheTopicsOfConsumerEndpoint()
    {
        TestTestingHelper testingHelper = CreateTestingHelper(
            services => services.AddSingleton<IConsumerCollection>(
                new ConsumerCollection { CreateConsumer("consumer", new TestConsumerEndpointConfiguration("topic1", "topic2")) }));

        testingHelper.GetRawName("topic1,topic2").ShouldBe("topic1,topic2");
        Should.Throw<InvalidOperationException>(() => testingHelper.GetRawName("topic1"));
    }

    private static TestTestingHelper CreateTestingHelper(ConsumerStatus consumerStatus)
    {
        IConsumerStatusInfo statusInfo = Substitute.For<IConsumerStatusInfo>();
        statusInfo.Status.Returns(consumerStatus);
        IConsumer consumer = Substitute.For<IConsumer>();
        consumer.StatusInfo.Returns(statusInfo);

        return CreateTestingHelper(services => services.AddSingleton<IConsumerCollection>(new ConsumerCollection { consumer }));
    }

    private static TestTestingHelper CreateTestingHelper(OutboxWorkerService outboxWorkerService) =>
        CreateTestingHelper(services => services.AddSingleton<IHostedService>(outboxWorkerService));

    private static TestTestingHelper CreateTestingHelper(
        Action<IServiceCollection>? configureServices = null,
        ILogger<TestTestingHelper>? logger = null)
    {
        ServiceCollection services = [];

        // The clock is frozen, while the waits and their timeouts elapse in real time
        services.AddSingleton<TimeProvider>(new FakeTimeProvider());

        configureServices?.Invoke(services);

        return new TestTestingHelper(services.BuildServiceProvider(), logger ?? new LoggerSubstitute<TestTestingHelper>(LogLevel.Trace));
    }

    private static IProducer CreateProducer(string topic, string? friendlyName = null)
    {
        IProducer producer = Substitute.For<IProducer>();
        producer.EndpointConfiguration.Returns(
            new TestProducerEndpointConfiguration(topic)
            {
                FriendlyName = friendlyName
            });

        return producer;
    }

    private static IConsumer CreateConsumer(string name, params TestConsumerEndpointConfiguration[] endpointConfigurations)
    {
        IConsumer consumer = Substitute.For<IConsumer>();
        consumer.Name.Returns(name);
        consumer.EndpointsConfiguration.Returns(endpointConfigurations);

        return consumer;
    }

    private static IConsumer CreateConsumer(string name, string topic, string? friendlyName) =>
        CreateConsumer(
            name,
            new TestConsumerEndpointConfiguration(topic)
            {
                FriendlyName = friendlyName
            });

    private static OutboxWorkerService CreateOutboxWorkerService(IOutboxWorker outboxWorker) =>
        new(
            new OutboxWorkerSettings(new TestOutboxSettings(), null)
            {
                Interval = TimeSpan.FromHours(1)
            },
            outboxWorker,
            Substitute.For<IDistributedLock>(),
            TimeProvider.System,
            new SilverbackLoggerSubstitute<OutboxWorkerService>());

    private sealed record TestOutboxSettings : OutboxSettings
    {
        public override DistributedLockSettings? GetCompatibleLockSettings() => null;
    }

    private sealed class TestProducerCollection : List<IProducer>, IProducerCollection
    {
        public IProducer GetProducerForEndpoint(string endpointName) => throw new NotSupportedException();

        public IReadOnlyCollection<IProducer> GetProducersForMessage(Type messageType) => throw new NotSupportedException();
    }

    private sealed class TestTestingHelper : TestingHelper
    {
        public TestTestingHelper(IServiceProvider serviceProvider, ILogger<TestTestingHelper> logger)
            : base(serviceProvider, logger)
        {
        }

        public Func<IConsumerCollection, string, IProducer?> ProducerForConsumerFactory { get; set; } = (_, _) => null;

        public Func<IReadOnlyCollection<string>, CancellationToken, Task> WaitAction { get; set; } = (_, _) => Task.CompletedTask;

        public bool ResolveTopics { get; set; } = true;

        public string GetRawName(string endpointName) => GetEndpointRawName(endpointName);

        internal override IConsumer? GetConsumerForTopic(IReadOnlyCollection<IConsumer> consumers, string topic) =>
            ResolveTopics
                ? consumers.FirstOrDefault(consumer => consumer.EndpointsConfiguration
                    .Cast<TestConsumerEndpointConfiguration>()
                    .Any(endpoint => endpoint.TopicNames.Contains(topic)))
                : base.GetConsumerForTopic(consumers, topic);

        protected override IProducer? GetProducerForConsumer(IConsumerCollection consumers, string endpointName) =>
            ProducerForConsumerFactory(consumers, endpointName);

        protected override Task WaitUntilAllMessagesAreConsumedCoreAsync(
            IReadOnlyCollection<string> endpointNames,
            CancellationToken cancellationToken) =>
            WaitAction(endpointNames, cancellationToken);
    }
}
