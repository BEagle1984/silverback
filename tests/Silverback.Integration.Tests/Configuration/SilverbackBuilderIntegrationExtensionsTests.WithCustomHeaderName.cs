// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Headers;
using Silverback.Messaging.Messages;
using Silverback.Tests.Logging;
using Xunit;

namespace Silverback.Tests.Integration.Configuration;

public partial class SilverbackBuilderIntegrationExtensionsTests
{
    [Fact]
    public void WithCustomHeaderName_ShouldAddMapping()
    {
        ServiceCollection serviceCollection = [];

        SilverbackBuilder builder = serviceCollection
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker();

        SilverbackBuilder result = builder.WithCustomHeaderName("x-default", "x-custom");

        result.ShouldBeSameAs(builder);

        using ServiceProvider serviceProvider = serviceCollection.BuildServiceProvider();
        ICustomHeadersMappings mappings = serviceProvider.GetRequiredService<ICustomHeadersMappings>();

        mappings.Count.ShouldBe(1);

        MessageHeaderCollection headers = new() { { "x-default", "value" } };
        mappings.Apply(headers);

        headers.Contains("x-default").ShouldBeFalse();
        headers.GetValue("x-custom").ShouldBe("value");
    }

    [Fact]
    public void WithCustomHeaderName_ShouldThrow_WhenNotConnectedToMessageBroker()
    {
        SilverbackBuilder builder = new ServiceCollection().AddSilverback();

        Action act = () => builder.WithCustomHeaderName("x-default", "x-custom");

        Exception exception = act.ShouldThrow<InvalidOperationException>();
        exception.Message.ShouldBe("ICustomHeadersMappings not found, WithConnectionToMessageBroker has not been called.");
    }
}
