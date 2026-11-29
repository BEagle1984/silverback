// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Consuming;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Publishing;
using Silverback.Testing;
using Silverback.Tests.Logging;
using Silverback.Tests.Types;
using Silverback.Tests.Types.Domain;
using Xunit;

namespace Silverback.Tests.Integration.Testing.Configuration;

public class SilverbackBuilderIntegrationTestingExtensionsTests
{
    [Fact]
    public void AddIntegrationSpy_ShouldRegisterSingletonSpy()
    {
        IServiceProvider serviceProvider = GetServiceProvider(builder => builder.AddIntegrationSpy());
        using IServiceScope otherScope = serviceProvider.CreateScope();

        IIntegrationSpy spy = serviceProvider.GetRequiredService<IIntegrationSpy>();

        spy.ShouldBeSameAs(serviceProvider.GetRequiredService<IntegrationSpy>());
        spy.ShouldBeSameAs(otherScope.ServiceProvider.GetRequiredService<IIntegrationSpy>());
    }

    [Fact]
    public void AddIntegrationSpy_ShouldAddProducerBehaviorsAtBothEndsOfPipeline()
    {
        IServiceProvider serviceProvider = GetServiceProvider(builder => builder.AddIntegrationSpy());

        IReadOnlyList<IProducerBehavior> behaviors = serviceProvider
            .GetRequiredService<IBrokerBehaviorsProvider<IProducerBehavior>>()
            .GetBehaviorsList();

        behaviors[0].ShouldBeOfType<OutboundSpyBrokerBehavior>();
        behaviors[^1].ShouldBeOfType<RawOutboundSpyBrokerBehavior>();
    }

    [Fact]
    public void AddIntegrationSpy_ShouldAddConsumerBehaviors()
    {
        IServiceProvider serviceProvider = GetServiceProvider(builder => builder.AddIntegrationSpy());

        List<IConsumerBehavior> behaviors =
        [
            .. serviceProvider
                .GetRequiredService<IBrokerBehaviorsProvider<IConsumerBehavior>>()
                .GetBehaviorsList()
        ];

        behaviors[0].ShouldBeOfType<RawInboundSpyBrokerBehavior>();
        int publisherIndex = behaviors.FindIndex(behavior => behavior is PublisherConsumerBehavior);
        behaviors[publisherIndex - 1].ShouldBeOfType<InboundSpyBrokerBehavior>();
    }

    [Fact]
    public async Task AddIntegrationSpy_ShouldAddBehaviorsForwardingToRegisteredSpy()
    {
        IServiceProvider serviceProvider = GetServiceProvider(builder => builder.AddIntegrationSpy());
        IntegrationSpy spy = serviceProvider.GetRequiredService<IntegrationSpy>();
        RawInboundEnvelope envelope = CreateRawInboundEnvelope();

        IConsumerBehavior behavior = serviceProvider
            .GetRequiredService<IBrokerBehaviorsProvider<IConsumerBehavior>>()
            .GetBehaviorsList()[0];
        await behavior.HandleAsync(
            ConsumerPipelineContextHelper.CreateSubstitute(envelope),
            (_, _) => ValueTask.CompletedTask,
            CancellationToken.None);

        spy.RawInboundEnvelopes.ShouldBe([envelope]);
    }

    [Fact]
    public async Task AddIntegrationSpy_ShouldNotAddSubscriber_WhenAttachSubscriberIsFalse()
    {
        IServiceProvider serviceProvider = GetServiceProvider(builder => builder.AddIntegrationSpy());
        IntegrationSpy spy = serviceProvider.GetRequiredService<IntegrationSpy>();

        await serviceProvider.GetRequiredService<IPublisher>().PublishAsync(new InboundEnvelope(CreateRawInboundEnvelope(), new TestEventOne()));

        spy.InboundEnvelopes.ShouldBeEmpty();
    }

    [Fact]
    public Task AddIntegrationSpy_ShouldAddSubscriberInsteadOfInboundBehavior_WhenAttachSubscriberIsTrue()
    {
        IServiceProvider serviceProvider = GetServiceProvider(builder => builder.AddIntegrationSpy(true));

        return AssertSubscriberInsteadOfInboundBehaviorAsync(serviceProvider);
    }

    [Fact]
    public Task AddIntegrationSpyAndSubscriber_ShouldAddSubscriberInsteadOfInboundBehavior()
    {
        IServiceProvider serviceProvider = GetServiceProvider(builder => builder.AddIntegrationSpyAndSubscriber());

        return AssertSubscriberInsteadOfInboundBehaviorAsync(serviceProvider);
    }

    private static async Task AssertSubscriberInsteadOfInboundBehaviorAsync(IServiceProvider serviceProvider)
    {
        IntegrationSpy spy = serviceProvider.GetRequiredService<IntegrationSpy>();
        InboundEnvelope envelope = new(CreateRawInboundEnvelope(), new TestEventOne());

        await serviceProvider.GetRequiredService<IPublisher>().PublishAsync(envelope);

        spy.InboundEnvelopes.ShouldBe([envelope]);
        IReadOnlyList<IConsumerBehavior> consumerBehaviors = serviceProvider
            .GetRequiredService<IBrokerBehaviorsProvider<IConsumerBehavior>>()
            .GetBehaviorsList();
        consumerBehaviors.ShouldNotContain(behavior => behavior is InboundSpyBrokerBehavior);
        consumerBehaviors.ShouldContain(behavior => behavior is RawInboundSpyBrokerBehavior);
        IReadOnlyList<IProducerBehavior> producerBehaviors = serviceProvider
            .GetRequiredService<IBrokerBehaviorsProvider<IProducerBehavior>>()
            .GetBehaviorsList();
        producerBehaviors.ShouldContain(behavior => behavior is OutboundSpyBrokerBehavior);
        producerBehaviors.ShouldContain(behavior => behavior is RawOutboundSpyBrokerBehavior);
    }

    private static IServiceProvider GetServiceProvider(Action<SilverbackBuilder> configure) =>
        ServiceProviderHelper.GetScopedServiceProvider(services =>
        {
            SilverbackBuilder builder = services
                .AddFakeLogger()
                .AddSilverback()
                .WithConnectionToMessageBroker();
            configure(builder);
        });

    private static RawInboundEnvelope CreateRawInboundEnvelope() =>
        new(
            Stream.Null,
            null,
            TestConsumerEndpoint.GetDefault(),
            Substitute.For<IConsumer>(),
            new TestOffset());
}
