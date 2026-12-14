// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Publishing;
using Silverback.Testing;
using Silverback.Tests.Logging;
using Silverback.Tests.Types;
using Silverback.Tests.Types.Domain;
using Xunit;

namespace Silverback.Tests.Integration.Testing.Testing;

public class InboundSpySubscriberTests
{
    [Fact]
    public async Task OnInbound_ShouldAddPublishedInboundEnvelopes()
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services =>
            services
                .AddFakeLogger()
                .AddSingleton<IntegrationSpy>()
                .AddSilverback()
                .AddSingletonSubscriber<InboundSpySubscriber>());
        IntegrationSpy spy = serviceProvider.GetRequiredService<IntegrationSpy>();
        IPublisher publisher = serviceProvider.GetRequiredService<IPublisher>();
        InboundEnvelope<TestEventOne> envelope1 = CreateEnvelope();
        InboundEnvelope<TestEventOne> envelope2 = CreateEnvelope();

        await publisher.PublishAsync(envelope1);
        await publisher.PublishAsync(envelope2);

        spy.InboundEnvelopes.ShouldBe([envelope1, envelope2]);
    }

    [Fact]
    public async Task OnInbound_ShouldIgnoreEnvelope_WhenMessageIsNotDeserialized()
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services =>
            services
                .AddFakeLogger()
                .AddSingleton<IntegrationSpy>()
                .AddSilverback()
                .AddSingletonSubscriber<InboundSpySubscriber>());
        IntegrationSpy spy = serviceProvider.GetRequiredService<IntegrationSpy>();
        IPublisher publisher = serviceProvider.GetRequiredService<IPublisher>();

        await publisher.PublishAsync(
            new InboundEnvelope(
                Stream.Null,
                null,
                TestConsumerEndpoint.GetDefault(),
                Substitute.For<IConsumer>(),
                new TestOffset()));

        spy.InboundEnvelopes.ShouldBeEmpty();
    }

    private static InboundEnvelope<TestEventOne> CreateEnvelope() =>
        new(
            new TestEventOne(),
            Stream.Null,
            null,
            TestConsumerEndpoint.GetDefault(),
            Substitute.For<IConsumer>(),
            new TestOffset());
}
