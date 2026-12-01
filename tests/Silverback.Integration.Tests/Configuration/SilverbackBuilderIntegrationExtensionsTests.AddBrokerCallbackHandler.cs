// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Util;
using Xunit;

namespace Silverback.Tests.Integration.Configuration;

public partial class SilverbackBuilderIntegrationExtensionsTests
{
    [Fact]
    public void AddTransientBrokerClientCallback_ShouldAddCallback_WhenTypeIsSpecified()
    {
        SilverbackBuilder builder = new ServiceCollection().AddSilverback();
        Type implementationType = typeof(TestBrokerClientCallback);

        SilverbackBuilder result = builder.AddTransientBrokerClientCallback(implementationType);

        result.ShouldBeSameAs(builder);
        IReadOnlyList<ServiceDescriptor> descriptors = builder.Services.GetAll<IBrokerClientCallback>();
        descriptors.Count.ShouldBe(1);
        descriptors[0].ImplementationType.ShouldBe(typeof(TestBrokerClientCallback));
        descriptors[0].Lifetime.ShouldBe(ServiceLifetime.Transient);
    }

    [Fact]
    public void AddTransientBrokerClientCallback_ShouldAddCallback_WhenGenericArgumentIsSpecified()
    {
        SilverbackBuilder builder = new ServiceCollection().AddSilverback();

        SilverbackBuilder result = builder.AddTransientBrokerClientCallback<TestBrokerClientCallback>();

        result.ShouldBeSameAs(builder);
        IReadOnlyList<ServiceDescriptor> descriptors = builder.Services.GetAll<IBrokerClientCallback>();
        descriptors.Count.ShouldBe(1);
        descriptors[0].ImplementationType.ShouldBe(typeof(TestBrokerClientCallback));
        descriptors[0].Lifetime.ShouldBe(ServiceLifetime.Transient);
    }

    [Fact]
    public void AddTransientBrokerClientCallback_ShouldAddCallback_WhenFactoryIsSpecified()
    {
        SilverbackBuilder builder = new ServiceCollection().AddSilverback();
        TestBrokerClientCallback callback = new();

        SilverbackBuilder result = builder.AddTransientBrokerClientCallback(_ => callback);

        result.ShouldBeSameAs(builder);
        IReadOnlyList<ServiceDescriptor> descriptors = builder.Services.GetAll<IBrokerClientCallback>();
        descriptors.Count.ShouldBe(1);
        descriptors[0].ImplementationFactory.ShouldNotBeNull();
        descriptors[0].ImplementationFactory!.Invoke(Substitute.For<IServiceProvider>()).ShouldBeSameAs(callback);
        descriptors[0].Lifetime.ShouldBe(ServiceLifetime.Transient);
    }

    [Fact]
    public void AddScopedBrokerClientCallback_ShouldAddCallback_WhenTypeIsSpecified()
    {
        SilverbackBuilder builder = new ServiceCollection().AddSilverback();
        Type implementationType = typeof(TestBrokerClientCallback);

        SilverbackBuilder result = builder.AddScopedBrokerClientCallback(implementationType);

        result.ShouldBeSameAs(builder);
        IReadOnlyList<ServiceDescriptor> descriptors = builder.Services.GetAll<IBrokerClientCallback>();
        descriptors.Count.ShouldBe(1);
        descriptors[0].ImplementationType.ShouldBe(typeof(TestBrokerClientCallback));
        descriptors[0].Lifetime.ShouldBe(ServiceLifetime.Scoped);
    }

    [Fact]
    public void AddScopedBrokerClientCallback_ShouldAddCallback_WhenGenericArgumentIsSpecified()
    {
        SilverbackBuilder builder = new ServiceCollection().AddSilverback();

        SilverbackBuilder result = builder.AddScopedBrokerClientCallback<TestBrokerClientCallback>();

        result.ShouldBeSameAs(builder);
        IReadOnlyList<ServiceDescriptor> descriptors = builder.Services.GetAll<IBrokerClientCallback>();
        descriptors.Count.ShouldBe(1);
        descriptors[0].ImplementationType.ShouldBe(typeof(TestBrokerClientCallback));
        descriptors[0].Lifetime.ShouldBe(ServiceLifetime.Scoped);
    }

    [Fact]
    public void AddScopedBrokerClientCallback_ShouldAddCallback_WhenFactoryIsSpecified()
    {
        SilverbackBuilder builder = new ServiceCollection().AddSilverback();
        TestBrokerClientCallback callback = new();

        SilverbackBuilder result = builder.AddScopedBrokerClientCallback(_ => callback);

        result.ShouldBeSameAs(builder);
        IReadOnlyList<ServiceDescriptor> descriptors = builder.Services.GetAll<IBrokerClientCallback>();
        descriptors.Count.ShouldBe(1);
        descriptors[0].ImplementationFactory.ShouldNotBeNull();
        descriptors[0].ImplementationFactory!.Invoke(Substitute.For<IServiceProvider>()).ShouldBeSameAs(callback);
        descriptors[0].Lifetime.ShouldBe(ServiceLifetime.Scoped);
    }

    [Fact]
    public void AddSingletonBrokerClientCallback_ShouldAddCallback_WhenTypeIsSpecified()
    {
        SilverbackBuilder builder = new ServiceCollection().AddSilverback();
        Type implementationType = typeof(TestBrokerClientCallback);

        SilverbackBuilder result = builder.AddSingletonBrokerClientCallback(implementationType);

        result.ShouldBeSameAs(builder);
        IReadOnlyList<ServiceDescriptor> descriptors = builder.Services.GetAll<IBrokerClientCallback>();
        descriptors.Count.ShouldBe(1);
        descriptors[0].ImplementationType.ShouldBe(typeof(TestBrokerClientCallback));
        descriptors[0].Lifetime.ShouldBe(ServiceLifetime.Singleton);
    }

    [Fact]
    public void AddSingletonBrokerClientCallback_ShouldAddCallback_WhenGenericArgumentIsSpecified()
    {
        SilverbackBuilder builder = new ServiceCollection().AddSilverback();

        SilverbackBuilder result = builder.AddSingletonBrokerClientCallback<TestBrokerClientCallback>();

        result.ShouldBeSameAs(builder);
        IReadOnlyList<ServiceDescriptor> descriptors = builder.Services.GetAll<IBrokerClientCallback>();
        descriptors.Count.ShouldBe(1);
        descriptors[0].ImplementationType.ShouldBe(typeof(TestBrokerClientCallback));
        descriptors[0].Lifetime.ShouldBe(ServiceLifetime.Singleton);
    }

    [Fact]
    public void AddSingletonBrokerClientCallback_ShouldAddCallback_WhenFactoryIsSpecified()
    {
        SilverbackBuilder builder = new ServiceCollection().AddSilverback();
        TestBrokerClientCallback callback = new();

        SilverbackBuilder result = builder.AddSingletonBrokerClientCallback(_ => callback);

        result.ShouldBeSameAs(builder);
        IReadOnlyList<ServiceDescriptor> descriptors = builder.Services.GetAll<IBrokerClientCallback>();
        descriptors.Count.ShouldBe(1);
        descriptors[0].ImplementationFactory.ShouldNotBeNull();
        descriptors[0].ImplementationFactory!.Invoke(Substitute.For<IServiceProvider>()).ShouldBeSameAs(callback);
        descriptors[0].Lifetime.ShouldBe(ServiceLifetime.Singleton);
    }

    [Fact]
    public void AddSingletonBrokerClientCallback_ShouldAddCallback_WhenInstanceIsSpecified()
    {
        SilverbackBuilder builder = new ServiceCollection().AddSilverback();
        TestBrokerClientCallback callback = new();

        SilverbackBuilder result = builder.AddSingletonBrokerClientCallback(callback);

        result.ShouldBeSameAs(builder);
        IReadOnlyList<ServiceDescriptor> descriptors = builder.Services.GetAll<IBrokerClientCallback>();
        descriptors.Count.ShouldBe(1);
        descriptors[0].ImplementationInstance.ShouldBeSameAs(callback);
        descriptors[0].Lifetime.ShouldBe(ServiceLifetime.Singleton);
    }

    private sealed class TestBrokerClientCallback : IBrokerClientCallback;
}
