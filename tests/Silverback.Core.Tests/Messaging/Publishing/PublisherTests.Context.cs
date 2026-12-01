// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Publishing;
using Silverback.Tests.Logging;
using Xunit;

namespace Silverback.Tests.Core.Messaging.Publishing;

public partial class PublisherTests
{
    [Fact]
    public void Context_ShouldReturnScopedContext_WhenPublisherIsResolvedInScope()
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback());
        IPublisher publisher = serviceProvider.GetRequiredService<IPublisher>();

        ISilverbackContext context = publisher.Context;

        context.ShouldBeSameAs(serviceProvider.GetRequiredService<ISilverbackContext>());
        publisher.Context.ShouldBeSameAs(context);
    }

    [Fact]
    public void Context_ShouldReturnNewContext_WhenPublisherIsResolvedFromRootServiceProvider()
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback());
        IPublisher publisher1 = serviceProvider.GetRequiredService<IPublisher>();
        IPublisher publisher2 = serviceProvider.GetRequiredService<IPublisher>();

        ISilverbackContext context = publisher1.Context;

        context.ServiceProvider.ShouldBeSameAs(serviceProvider.GetRequiredService<IServiceProvider>());
        publisher1.Context.ShouldBeSameAs(context);
        publisher2.Context.ShouldNotBeSameAs(context);
    }
}
