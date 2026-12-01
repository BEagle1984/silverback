// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Silverback.Configuration;
using Silverback.ExtensibleFactories;
using Xunit;

namespace Silverback.Tests.Core.Configuration;

public partial class SilverbackBuilderTests
{
    private interface ITestTypeBasedFactory;

    [Fact]
    public void AddTypeBasedExtensibleFactory_ShouldRegisterFactoryOnce_WhenCalledTwice()
    {
        SilverbackBuilder builder = new ServiceCollection()
            .AddSilverback()
            .AddTypeBasedExtensibleFactory<ITestTypeBasedFactory, TestTypeBasedFactory>()
            .AddTypeBasedExtensibleFactory<ITestTypeBasedFactory, TestTypeBasedFactory>();

        builder.Services.Count(service => service.ServiceType == typeof(TestTypeBasedFactory)).ShouldBe(1);
        builder.Services.Count(service => service.ServiceType == typeof(ITestTypeBasedFactory)).ShouldBe(1);

        using ServiceProvider serviceProvider = builder.Services.BuildServiceProvider();
        serviceProvider.GetRequiredService<ITestTypeBasedFactory>()
            .ShouldBeSameAs(serviceProvider.GetRequiredService<TestTypeBasedFactory>());
    }

    private sealed class TestTypeBasedFactory : ITestTypeBasedFactory, ITypeBasedExtensibleFactory;
}
