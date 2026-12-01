// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Util;
using Xunit;

namespace Silverback.Tests.Integration.Configuration;

public partial class SilverbackBuilderIntegrationExtensionsTests
{
    [Fact]
    public void AddTransientBrokerBehavior_ShouldAddBehavior_WhenTypeIsSpecified()
    {
        SilverbackBuilder builder = new ServiceCollection().AddSilverback();
        Type implementationType = typeof(TestBrokerBehavior);

        SilverbackBuilder result = builder.AddTransientBrokerBehavior(implementationType);

        result.ShouldBeSameAs(builder);
        IReadOnlyList<ServiceDescriptor> descriptors = builder.Services.GetAll<IBrokerBehavior>();
        descriptors.Count.ShouldBe(1);
        descriptors[0].ImplementationType.ShouldBe(typeof(TestBrokerBehavior));
        descriptors[0].Lifetime.ShouldBe(ServiceLifetime.Transient);
    }

    [Fact]
    public void AddTransientBrokerBehavior_ShouldAddBehavior_WhenGenericArgumentIsSpecified()
    {
        SilverbackBuilder builder = new ServiceCollection().AddSilverback();

        SilverbackBuilder result = builder.AddTransientBrokerBehavior<TestBrokerBehavior>();

        result.ShouldBeSameAs(builder);
        IReadOnlyList<ServiceDescriptor> descriptors = builder.Services.GetAll<IBrokerBehavior>();
        descriptors.Count.ShouldBe(1);
        descriptors[0].ImplementationType.ShouldBe(typeof(TestBrokerBehavior));
        descriptors[0].Lifetime.ShouldBe(ServiceLifetime.Transient);
    }

    [Fact]
    public void AddTransientBrokerBehavior_ShouldAddBehavior_WhenFactoryIsSpecified()
    {
        SilverbackBuilder builder = new ServiceCollection().AddSilverback();
        TestBrokerBehavior behavior = new();

        SilverbackBuilder result = builder.AddTransientBrokerBehavior(_ => behavior);

        result.ShouldBeSameAs(builder);
        IReadOnlyList<ServiceDescriptor> descriptors = builder.Services.GetAll<IBrokerBehavior>();
        descriptors.Count.ShouldBe(1);
        descriptors[0].ImplementationFactory.ShouldNotBeNull();
        descriptors[0].ImplementationFactory!.Invoke(Substitute.For<IServiceProvider>()).ShouldBeSameAs(behavior);
        descriptors[0].Lifetime.ShouldBe(ServiceLifetime.Transient);
    }

    [Fact]
    public void AddSingletonBrokerBehavior_ShouldAddBehavior_WhenTypeIsSpecified()
    {
        SilverbackBuilder builder = new ServiceCollection().AddSilverback();
        Type implementationType = typeof(TestBrokerBehavior);

        SilverbackBuilder result = builder.AddSingletonBrokerBehavior(implementationType);

        result.ShouldBeSameAs(builder);
        IReadOnlyList<ServiceDescriptor> descriptors = builder.Services.GetAll<IBrokerBehavior>();
        descriptors.Count.ShouldBe(1);
        descriptors[0].ImplementationType.ShouldBe(typeof(TestBrokerBehavior));
        descriptors[0].Lifetime.ShouldBe(ServiceLifetime.Singleton);
    }

    [Fact]
    public void AddSingletonBrokerBehavior_ShouldAddBehavior_WhenGenericArgumentIsSpecified()
    {
        SilverbackBuilder builder = new ServiceCollection().AddSilverback();

        SilverbackBuilder result = builder.AddSingletonBrokerBehavior<TestBrokerBehavior>();

        result.ShouldBeSameAs(builder);
        IReadOnlyList<ServiceDescriptor> descriptors = builder.Services.GetAll<IBrokerBehavior>();
        descriptors.Count.ShouldBe(1);
        descriptors[0].ImplementationType.ShouldBe(typeof(TestBrokerBehavior));
        descriptors[0].Lifetime.ShouldBe(ServiceLifetime.Singleton);
    }

    [Fact]
    public void AddSingletonBrokerBehavior_ShouldAddBehavior_WhenFactoryIsSpecified()
    {
        SilverbackBuilder builder = new ServiceCollection().AddSilverback();
        TestBrokerBehavior behavior = new();

        SilverbackBuilder result = builder.AddSingletonBrokerBehavior(_ => behavior);

        result.ShouldBeSameAs(builder);
        IReadOnlyList<ServiceDescriptor> descriptors = builder.Services.GetAll<IBrokerBehavior>();
        descriptors.Count.ShouldBe(1);
        descriptors[0].ImplementationFactory.ShouldNotBeNull();
        descriptors[0].ImplementationFactory!.Invoke(Substitute.For<IServiceProvider>()).ShouldBeSameAs(behavior);
        descriptors[0].Lifetime.ShouldBe(ServiceLifetime.Singleton);
    }

    [Fact]
    public void AddSingletonBrokerBehavior_ShouldAddBehavior_WhenInstanceIsSpecified()
    {
        SilverbackBuilder builder = new ServiceCollection().AddSilverback();
        TestBrokerBehavior behavior = new();

        SilverbackBuilder result = builder.AddSingletonBrokerBehavior(behavior);

        result.ShouldBeSameAs(builder);
        IReadOnlyList<ServiceDescriptor> descriptors = builder.Services.GetAll<IBrokerBehavior>();
        descriptors.Count.ShouldBe(1);
        descriptors[0].ImplementationInstance.ShouldBeSameAs(behavior);
        descriptors[0].Lifetime.ShouldBe(ServiceLifetime.Singleton);
    }

    private sealed class TestBrokerBehavior : IBrokerBehavior;
}
