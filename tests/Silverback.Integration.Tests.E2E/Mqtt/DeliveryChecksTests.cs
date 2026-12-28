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
using Silverback.Messaging.Publishing;
using Silverback.Tests.Integration.E2E.TestHost;
using Silverback.Tests.Integration.E2E.TestTypes.Messages;
using Xunit;

namespace Silverback.Tests.Integration.E2E.Mqtt;

// The checks run in all the tests: these ones show that a failed check fails the test (see E2ETests)
[Trait("Type", "E2E")]
[Trait("Broker", "MQTT")]
public class DeliveryChecksTests
{
    private readonly ITestOutputHelper _testOutputHelper;

    public DeliveryChecksTests(ITestOutputHelper testOutputHelper)
    {
        _testOutputHelper = testOutputHelper;
    }

    [Fact]
    public async Task Dispose_ShouldFail_WhenUnresolvedMessageIsAcknowledged()
    {
        FailingTest test = new(_testOutputHelper);

        await test.ConsumeAsync(context => context.Consumer.CommitAsync(context.Envelope.BrokerMessageIdentifier));
        await test.WaitForFailuresAsync(1);

        test.Failures.ShouldHaveSingleItem().ShouldContain("without being resolved.");
        Should.Throw<ShouldAssertException>(test.Dispose);
    }

    [Fact]
    public async Task Dispose_ShouldFail_WhenUnresolvedMessageIsNotReplayed()
    {
        FailingTest test = new(_testOutputHelper);

        // Rolled back only after it was acknowledged, i.e. when it can't be replayed anymore
        await test.ConsumeAsync(async context =>
        {
            await context.Consumer.CommitAsync(context.Envelope.BrokerMessageIdentifier);
            await context.TransactionManager.RollbackAsync(new InvalidOperationException("Test"), stopConsuming: false);
        });
        await test.StopConsumerAsync();
        await test.WaitForFailuresAsync(2);

        test.Failures.Count.ShouldBe(2);
        test.Failures.First().ShouldContain("without being resolved.");
        test.Failures.Last().ShouldContain("and maybe others after it, is unresolved but isn't processed again by");
        Should.Throw<ShouldAssertException>(test.Dispose);
    }

    [Fact]
    public async Task Dispose_ShouldFail_WhenMessageLeftConsumerWithoutOutcome()
    {
        FailingTest test = new(_testOutputHelper);

        await test.ConsumeAsync(_ => ValueTask.CompletedTask);
        await test.StopConsumerAsync();
        await test.WaitForFailuresAsync(3);

        // The message is also acknowledged by the reader, which doesn't know what happened to it
        test.Failures.Count.ShouldBe(3);
        test.Failures.ShouldContain(failure => failure.Contains("without being resolved.", StringComparison.Ordinal));
        test.Failures.ShouldContain(failure => failure.Contains("and maybe others after it, was processed by", StringComparison.Ordinal));
        test.Failures.ShouldContain(failure => failure.Contains("isn't processed again by", StringComparison.Ordinal));
        Should.Throw<ShouldAssertException>(test.Dispose);
    }

    private sealed class FailingTest : MqttTests
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

        public FailingTest(ITestOutputHelper testOutputHelper)
            : base(testOutputHelper)
        {
        }

        public IReadOnlyCollection<string> Failures => Host.DeliveryChecks.Failures;

        // The second message is consumed only once the consumer is done with the first one, which otherwise could be released by a stop
        public async Task ConsumeAsync(Func<ConsumerPipelineContext, ValueTask> handleError)
        {
            TestingCollection<string> received = [];

            await Host.ConfigureServicesAndRunAsync(services => services
                .AddLogging()
                .AddSilverback()
                .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
                .AddMqttClients(clients => clients
                    .ConnectViaTcp("e2e-mqtt-broker")
                    .AddClient(client => client
                        .WithClientId(DefaultClientId)
                        .Produce<TestEventOne>(endpoint => endpoint
                            .ProduceTo(DefaultTopicName)
                            .WithAtLeastOnceQoS())
                        .Consume<TestEventOne>(endpoint => endpoint
                            .ConsumeFrom(DefaultTopicName)
                            .WithAtLeastOnceQoS()
                            .OnError(new NoOutcomeErrorPolicy(handleError)))))
                .AddDelegateSubscriber<TestEventOne>(HandleMessage));

            void HandleMessage(TestEventOne message)
            {
                received.Add(message.ContentEventOne!);

                if (message.ContentEventOne == "unresolved")
                    throw new InvalidOperationException("Test");
            }

            IPublisher publisher = Host.ServiceProvider.GetRequiredService<IPublisher>();
            await publisher.PublishEventAsync(new TestEventOne { ContentEventOne = "unresolved" });
            await publisher.PublishEventAsync(new TestEventOne { ContentEventOne = "committed" });

            await AsyncTestingUtil.WaitAsync(() => received.Count == 2, Timeout);
            received.ShouldBe(["unresolved", "committed"]);
        }

        public Task StopConsumerAsync() =>
            Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single().StopAsync().AsTask().WaitAsync(Timeout);

        public Task WaitForFailuresAsync(int count) =>
            AsyncTestingUtil.WaitAsync(() => Failures.Count >= count, Timeout);
    }

    // Handles the error without committing or skipping the message, unlike what is required from a custom policy
    private sealed class NoOutcomeErrorPolicy : IErrorPolicy, IErrorPolicyImplementation
    {
        private readonly Func<ConsumerPipelineContext, ValueTask> _handleError;

        public NoOutcomeErrorPolicy(Func<ConsumerPipelineContext, ValueTask> handleError)
        {
            _handleError = handleError;
        }

        public IErrorPolicyImplementation Build(IServiceProvider serviceProvider) => this;

        public bool CanHandle(ConsumerPipelineContext context, Exception exception) => true;

        public async Task<bool> HandleErrorAsync(ConsumerPipelineContext context, Exception exception)
        {
            await _handleError(context);

            return true;
        }
    }
}
