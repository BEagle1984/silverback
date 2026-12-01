// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Sequences;
using Silverback.Messaging.Sequences.Chunking;
using Silverback.Util;
using Xunit;

namespace Silverback.Tests.Integration.Configuration;

public partial class SilverbackBuilderIntegrationExtensionsTests
{
    [Fact]
    public void AddTransientSequenceReader_ShouldAddReader_WhenTypeIsSpecified()
    {
        SilverbackBuilder builder = new ServiceCollection().AddSilverback();
        Type implementationType = typeof(ChunkSequenceReader);

        SilverbackBuilder result = builder.AddTransientSequenceReader(implementationType);

        result.ShouldBeSameAs(builder);
        IReadOnlyList<ServiceDescriptor> descriptors = builder.Services.GetAll<ISequenceReader>();
        descriptors.Count.ShouldBe(1);
        descriptors[0].ImplementationType.ShouldBe(typeof(ChunkSequenceReader));
        descriptors[0].Lifetime.ShouldBe(ServiceLifetime.Transient);
    }

    [Fact]
    public void AddTransientSequenceReader_ShouldAddReader_WhenGenericArgumentIsSpecified()
    {
        SilverbackBuilder builder = new ServiceCollection().AddSilverback();

        SilverbackBuilder result = builder.AddTransientSequenceReader<ChunkSequenceReader>();

        result.ShouldBeSameAs(builder);
        IReadOnlyList<ServiceDescriptor> descriptors = builder.Services.GetAll<ISequenceReader>();
        descriptors.Count.ShouldBe(1);
        descriptors[0].ImplementationType.ShouldBe(typeof(ChunkSequenceReader));
        descriptors[0].Lifetime.ShouldBe(ServiceLifetime.Transient);
    }

    [Fact]
    public void AddTransientSequenceReader_ShouldAddReader_WhenFactoryIsSpecified()
    {
        SilverbackBuilder builder = new ServiceCollection().AddSilverback();
        ISequenceReader reader = Substitute.For<ISequenceReader>();

        SilverbackBuilder result = builder.AddTransientSequenceReader(_ => reader);

        result.ShouldBeSameAs(builder);
        IReadOnlyList<ServiceDescriptor> descriptors = builder.Services.GetAll<ISequenceReader>();
        descriptors.Count.ShouldBe(1);
        descriptors[0].ImplementationFactory.ShouldNotBeNull();
        descriptors[0].ImplementationFactory!.Invoke(Substitute.For<IServiceProvider>()).ShouldBeSameAs(reader);
        descriptors[0].Lifetime.ShouldBe(ServiceLifetime.Transient);
    }

    [Fact]
    public void AddSingletonSequenceReader_ShouldAddReader_WhenTypeIsSpecified()
    {
        SilverbackBuilder builder = new ServiceCollection().AddSilverback();
        Type implementationType = typeof(ChunkSequenceReader);

        SilverbackBuilder result = builder.AddSingletonSequenceReader(implementationType);

        result.ShouldBeSameAs(builder);
        IReadOnlyList<ServiceDescriptor> descriptors = builder.Services.GetAll<ISequenceReader>();
        descriptors.Count.ShouldBe(1);
        descriptors[0].ImplementationType.ShouldBe(typeof(ChunkSequenceReader));
        descriptors[0].Lifetime.ShouldBe(ServiceLifetime.Singleton);
    }

    [Fact]
    public void AddSingletonSequenceReader_ShouldAddReader_WhenGenericArgumentIsSpecified()
    {
        SilverbackBuilder builder = new ServiceCollection().AddSilverback();

        SilverbackBuilder result = builder.AddSingletonSequenceReader<ChunkSequenceReader>();

        result.ShouldBeSameAs(builder);
        IReadOnlyList<ServiceDescriptor> descriptors = builder.Services.GetAll<ISequenceReader>();
        descriptors.Count.ShouldBe(1);
        descriptors[0].ImplementationType.ShouldBe(typeof(ChunkSequenceReader));
        descriptors[0].Lifetime.ShouldBe(ServiceLifetime.Singleton);
    }

    [Fact]
    public void AddSingletonSequenceReader_ShouldAddReader_WhenFactoryIsSpecified()
    {
        SilverbackBuilder builder = new ServiceCollection().AddSilverback();
        ISequenceReader reader = Substitute.For<ISequenceReader>();

        SilverbackBuilder result = builder.AddSingletonSequenceReader(_ => reader);

        result.ShouldBeSameAs(builder);
        IReadOnlyList<ServiceDescriptor> descriptors = builder.Services.GetAll<ISequenceReader>();
        descriptors.Count.ShouldBe(1);
        descriptors[0].ImplementationFactory.ShouldNotBeNull();
        descriptors[0].ImplementationFactory!.Invoke(Substitute.For<IServiceProvider>()).ShouldBeSameAs(reader);
        descriptors[0].Lifetime.ShouldBe(ServiceLifetime.Singleton);
    }

    [Fact]
    public void AddSingletonSequenceReader_ShouldAddReader_WhenInstanceIsSpecified()
    {
        SilverbackBuilder builder = new ServiceCollection().AddSilverback();
        ISequenceReader reader = Substitute.For<ISequenceReader>();

        SilverbackBuilder result = builder.AddSingletonSequenceReader(reader);

        result.ShouldBeSameAs(builder);
        IReadOnlyList<ServiceDescriptor> descriptors = builder.Services.GetAll<ISequenceReader>();
        descriptors.Count.ShouldBe(1);
        descriptors[0].ImplementationInstance.ShouldBeSameAs(reader);
        descriptors[0].Lifetime.ShouldBe(ServiceLifetime.Singleton);
    }
}
