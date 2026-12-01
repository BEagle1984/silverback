// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Consuming.ErrorHandling;
using Silverback.Util;
using Xunit;

namespace Silverback.Tests.Integration.Configuration;

public partial class SilverbackBuilderIntegrationExtensionsTests
{
    [Fact]
    public void AddTransientErrorPolicyCallback_ShouldAddCallback_WhenTypeIsSpecified()
    {
        SilverbackBuilder builder = new ServiceCollection().AddSilverback();
        Type implementationType = typeof(TestErrorPolicyCallback);

        SilverbackBuilder result = builder.AddTransientErrorPolicyCallback(implementationType);

        result.ShouldBeSameAs(builder);
        IReadOnlyList<ServiceDescriptor> descriptors = builder.Services.GetAll<IErrorPolicyCallback>();
        descriptors.Count.ShouldBe(1);
        descriptors[0].ImplementationType.ShouldBe(typeof(TestErrorPolicyCallback));
        descriptors[0].Lifetime.ShouldBe(ServiceLifetime.Transient);
    }

    [Fact]
    public void AddTransientErrorPolicyCallback_ShouldAddCallback_WhenGenericArgumentIsSpecified()
    {
        SilverbackBuilder builder = new ServiceCollection().AddSilverback();

        SilverbackBuilder result = builder.AddTransientErrorPolicyCallback<TestErrorPolicyCallback>();

        result.ShouldBeSameAs(builder);
        IReadOnlyList<ServiceDescriptor> descriptors = builder.Services.GetAll<IErrorPolicyCallback>();
        descriptors.Count.ShouldBe(1);
        descriptors[0].ImplementationType.ShouldBe(typeof(TestErrorPolicyCallback));
        descriptors[0].Lifetime.ShouldBe(ServiceLifetime.Transient);
    }

    [Fact]
    public void AddTransientErrorPolicyCallback_ShouldAddCallback_WhenFactoryIsSpecified()
    {
        SilverbackBuilder builder = new ServiceCollection().AddSilverback();
        TestErrorPolicyCallback callback = new();

        SilverbackBuilder result = builder.AddTransientErrorPolicyCallback(_ => callback);

        result.ShouldBeSameAs(builder);
        IReadOnlyList<ServiceDescriptor> descriptors = builder.Services.GetAll<IErrorPolicyCallback>();
        descriptors.Count.ShouldBe(1);
        descriptors[0].ImplementationFactory.ShouldNotBeNull();
        descriptors[0].ImplementationFactory!.Invoke(Substitute.For<IServiceProvider>()).ShouldBeSameAs(callback);
        descriptors[0].Lifetime.ShouldBe(ServiceLifetime.Transient);
    }

    [Fact]
    public void AddScopedErrorPolicyCallback_ShouldAddCallback_WhenTypeIsSpecified()
    {
        SilverbackBuilder builder = new ServiceCollection().AddSilverback();
        Type implementationType = typeof(TestErrorPolicyCallback);

        SilverbackBuilder result = builder.AddScopedErrorPolicyCallback(implementationType);

        result.ShouldBeSameAs(builder);
        IReadOnlyList<ServiceDescriptor> descriptors = builder.Services.GetAll<IErrorPolicyCallback>();
        descriptors.Count.ShouldBe(1);
        descriptors[0].ImplementationType.ShouldBe(typeof(TestErrorPolicyCallback));
        descriptors[0].Lifetime.ShouldBe(ServiceLifetime.Scoped);
    }

    [Fact]
    public void AddScopedErrorPolicyCallback_ShouldAddCallback_WhenGenericArgumentIsSpecified()
    {
        SilverbackBuilder builder = new ServiceCollection().AddSilverback();

        SilverbackBuilder result = builder.AddScopedErrorPolicyCallback<TestErrorPolicyCallback>();

        result.ShouldBeSameAs(builder);
        IReadOnlyList<ServiceDescriptor> descriptors = builder.Services.GetAll<IErrorPolicyCallback>();
        descriptors.Count.ShouldBe(1);
        descriptors[0].ImplementationType.ShouldBe(typeof(TestErrorPolicyCallback));
        descriptors[0].Lifetime.ShouldBe(ServiceLifetime.Scoped);
    }

    [Fact]
    public void AddScopedErrorPolicyCallback_ShouldAddCallback_WhenFactoryIsSpecified()
    {
        SilverbackBuilder builder = new ServiceCollection().AddSilverback();
        TestErrorPolicyCallback callback = new();

        SilverbackBuilder result = builder.AddScopedErrorPolicyCallback(_ => callback);

        result.ShouldBeSameAs(builder);
        IReadOnlyList<ServiceDescriptor> descriptors = builder.Services.GetAll<IErrorPolicyCallback>();
        descriptors.Count.ShouldBe(1);
        descriptors[0].ImplementationFactory.ShouldNotBeNull();
        descriptors[0].ImplementationFactory!.Invoke(Substitute.For<IServiceProvider>()).ShouldBeSameAs(callback);
        descriptors[0].Lifetime.ShouldBe(ServiceLifetime.Scoped);
    }

    [Fact]
    public void AddSingletonErrorPolicyCallback_ShouldAddCallback_WhenTypeIsSpecified()
    {
        SilverbackBuilder builder = new ServiceCollection().AddSilverback();
        Type implementationType = typeof(TestErrorPolicyCallback);

        SilverbackBuilder result = builder.AddSingletonErrorPolicyCallback(implementationType);

        result.ShouldBeSameAs(builder);
        IReadOnlyList<ServiceDescriptor> descriptors = builder.Services.GetAll<IErrorPolicyCallback>();
        descriptors.Count.ShouldBe(1);
        descriptors[0].ImplementationType.ShouldBe(typeof(TestErrorPolicyCallback));
        descriptors[0].Lifetime.ShouldBe(ServiceLifetime.Singleton);
    }

    [Fact]
    public void AddSingletonErrorPolicyCallback_ShouldAddCallback_WhenGenericArgumentIsSpecified()
    {
        SilverbackBuilder builder = new ServiceCollection().AddSilverback();

        SilverbackBuilder result = builder.AddSingletonErrorPolicyCallback<TestErrorPolicyCallback>();

        result.ShouldBeSameAs(builder);
        IReadOnlyList<ServiceDescriptor> descriptors = builder.Services.GetAll<IErrorPolicyCallback>();
        descriptors.Count.ShouldBe(1);
        descriptors[0].ImplementationType.ShouldBe(typeof(TestErrorPolicyCallback));
        descriptors[0].Lifetime.ShouldBe(ServiceLifetime.Singleton);
    }

    [Fact]
    public void AddSingletonErrorPolicyCallback_ShouldAddCallback_WhenFactoryIsSpecified()
    {
        SilverbackBuilder builder = new ServiceCollection().AddSilverback();
        TestErrorPolicyCallback callback = new();

        SilverbackBuilder result = builder.AddSingletonErrorPolicyCallback(_ => callback);

        result.ShouldBeSameAs(builder);
        IReadOnlyList<ServiceDescriptor> descriptors = builder.Services.GetAll<IErrorPolicyCallback>();
        descriptors.Count.ShouldBe(1);
        descriptors[0].ImplementationFactory.ShouldNotBeNull();
        descriptors[0].ImplementationFactory!.Invoke(Substitute.For<IServiceProvider>()).ShouldBeSameAs(callback);
        descriptors[0].Lifetime.ShouldBe(ServiceLifetime.Singleton);
    }

    [Fact]
    public void AddSingletonErrorPolicyCallback_ShouldAddCallback_WhenInstanceIsSpecified()
    {
        SilverbackBuilder builder = new ServiceCollection().AddSilverback();
        TestErrorPolicyCallback callback = new();

        SilverbackBuilder result = builder.AddSingletonErrorPolicyCallback(callback);

        result.ShouldBeSameAs(builder);
        IReadOnlyList<ServiceDescriptor> descriptors = builder.Services.GetAll<IErrorPolicyCallback>();
        descriptors.Count.ShouldBe(1);
        descriptors[0].ImplementationInstance.ShouldBeSameAs(callback);
        descriptors[0].Lifetime.ShouldBe(ServiceLifetime.Singleton);
    }

    private sealed class TestErrorPolicyCallback : IErrorPolicyCallback;
}
