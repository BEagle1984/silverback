// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Consuming.ErrorHandling;
using Silverback.Tests.Integration.E2E.TestHost;
using Silverback.Tests.Integration.E2E.TestTypes.Messages;
using Xunit;

namespace Silverback.Tests.Integration.E2E.Kafka;

// The checks run in all the tests: these ones show that a failed check fails the test (see E2ETests)
[Trait("Type", "E2E")]
[Trait("Broker", "Kafka")]
public class DeliveryChecksTests
{
    private readonly ITestOutputHelper _testOutputHelper;

    public DeliveryChecksTests(ITestOutputHelper testOutputHelper)
    {
        _testOutputHelper = testOutputHelper;
    }

    [Fact]
    public async Task Dispose_ShouldFail_WhenMessageLeftConsumerWithoutOutcome()
    {
        FailingTest test = new(_testOutputHelper);

        // The second message is consumed only once the consumer is done with the first one, which otherwise could be released by the stop
        await test.ConsumeAsync("unresolved", "unresolved");

        await test.StopConsumerAsync();
        await AsyncTestingUtil.WaitAsync(() => test.Failures.Count > 0, TimeSpan.FromSeconds(10));

        ShouldAssertException exception = Should.Throw<ShouldAssertException>(test.Dispose);
        exception.Message.ShouldContain("The message default-e2e-topic[0]@0, and maybe others after it, was processed by");
        test.Failures.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Dispose_ShouldFail_WhenOffsetIsStoredPastMessageWithoutOutcome()
    {
        FailingTest test = new(_testOutputHelper);
        await test.ConsumeAsync("unresolved", "2", "3");

        await AsyncTestingUtil.WaitAsync(() => test.Failures.Count > 0, TimeSpan.FromSeconds(10));

        // Only once, and not for each following commit
        test.Failures.ShouldHaveSingleItem().ShouldContain("but the messages from the offset 0 have no outcome yet");
        Should.Throw<ShouldAssertException>(test.Dispose);
    }

    private sealed class FailingTest : KafkaTests
    {
        public FailingTest(ITestOutputHelper testOutputHelper)
            : base(testOutputHelper)
        {
        }

        public IReadOnlyCollection<string> Failures => Host.DeliveryChecks.Failures;

        public async Task ConsumeAsync(params string[] messages)
        {
            TestingCollection<string> received = [];

            await Host.ConfigureServicesAndRunAsync(services => services
                .AddLogging()
                .AddSilverback()
                .WithConnectionToMessageBroker(options => options
                    .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(1)))
                .AddKafkaClients(clients => clients
                    .WithBootstrapServers("PLAINTEXT://e2e")
                    .AddProducer(producer => producer.Produce<TestEventOne>(endpoint => endpoint.ProduceTo(DefaultTopicName)))
                    .AddConsumer(consumer => consumer
                        .WithGroupId(DefaultGroupId)
                        .CommitOffsetEach(1)
                        .Consume(endpoint => endpoint
                            .ConsumeFrom(DefaultTopicName)
                            .OnError(new NoOutcomeErrorPolicy()))))
                .AddDelegateSubscriber<TestEventOne>(HandleMessage));

            void HandleMessage(TestEventOne message)
            {
                received.Add(message.ContentEventOne!);

                if (message.ContentEventOne == "unresolved")
                    throw new InvalidOperationException("Test");
            }

            IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);

            foreach (string message in messages)
            {
                await producer.ProduceAsync(new TestEventOne { ContentEventOne = message });
            }

            await AsyncTestingUtil.WaitAsync(() => received.Count == messages.Length, TimeSpan.FromSeconds(10));
            received.ShouldBe(messages);
        }

        public Task StopConsumerAsync() =>
            Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single()
                .StopAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
    }

    // Handles the error without completing the transaction, unlike what is required from a custom policy
    private sealed class NoOutcomeErrorPolicy : IErrorPolicy, IErrorPolicyImplementation
    {
        public IErrorPolicyImplementation Build(IServiceProvider serviceProvider) => this;

        public bool CanHandle(ConsumerPipelineContext context, Exception exception) => true;

        public Task<bool> HandleErrorAsync(ConsumerPipelineContext context, Exception exception) => Task.FromResult(true);
    }
}
