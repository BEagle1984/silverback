// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Configuration;
using Silverback.Util;
using Xunit;

namespace Silverback.Tests.Integration.Configuration;

public partial class SilverbackBuilderIntegrationExtensionsTests
{
    [Fact]
    public void AddBrokerClientsConfigurator_ShouldAddConfigurator_WhenGenericArgumentIsSpecified()
    {
        SilverbackBuilder builder = new ServiceCollection().AddSilverback();

        SilverbackBuilder result = builder.AddBrokerClientsConfigurator<TestBrokerClientsConfigurator>();

        result.ShouldBeSameAs(builder);
        IReadOnlyList<ServiceDescriptor> descriptors = builder.Services.GetAll<IBrokerClientsConfigurator>();
        descriptors.Count.ShouldBe(1);
        descriptors[0].ImplementationType.ShouldBe(typeof(TestBrokerClientsConfigurator));
        descriptors[0].Lifetime.ShouldBe(ServiceLifetime.Scoped);
    }

    [Fact]
    public void AddBrokerClientsConfigurator_ShouldAddConfigurator_WhenTypeIsSpecified()
    {
        SilverbackBuilder builder = new ServiceCollection().AddSilverback();
        Type implementationType = typeof(TestBrokerClientsConfigurator);

        SilverbackBuilder result = builder.AddBrokerClientsConfigurator(implementationType);

        result.ShouldBeSameAs(builder);
        IReadOnlyList<ServiceDescriptor> descriptors = builder.Services.GetAll<IBrokerClientsConfigurator>();
        descriptors.Count.ShouldBe(1);
        descriptors[0].ImplementationType.ShouldBe(typeof(TestBrokerClientsConfigurator));
        descriptors[0].Lifetime.ShouldBe(ServiceLifetime.Scoped);
    }

    [Fact]
    public void AddBrokerClientsConfigurator_ShouldAddConfigurator_WhenFactoryIsSpecified()
    {
        SilverbackBuilder builder = new ServiceCollection().AddSilverback();
        TestBrokerClientsConfigurator configurator = new();

        SilverbackBuilder result = builder.AddBrokerClientsConfigurator(_ => configurator);

        result.ShouldBeSameAs(builder);
        IReadOnlyList<ServiceDescriptor> descriptors = builder.Services.GetAll<IBrokerClientsConfigurator>();
        descriptors.Count.ShouldBe(1);
        descriptors[0].ImplementationFactory.ShouldNotBeNull();
        descriptors[0].ImplementationFactory!.Invoke(Substitute.For<IServiceProvider>()).ShouldBeSameAs(configurator);
        descriptors[0].Lifetime.ShouldBe(ServiceLifetime.Scoped);
    }

    private sealed class TestBrokerClientsConfigurator : IBrokerClientsConfigurator
    {
        public void Configure(BrokerClientsConfigurationBuilder builder)
        {
            // Nothing to configure
        }
    }
}
