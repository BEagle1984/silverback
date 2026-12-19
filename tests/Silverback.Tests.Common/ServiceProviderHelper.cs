// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;

namespace Silverback.Tests;

public static class ServiceProviderHelper
{
    public static IServiceProvider GetScopedServiceProvider(
        Action<IServiceCollection> servicesConfigurationAction,
        IHostApplicationLifetime? hostApplicationLifetime = null) =>
        GetServiceProvider(servicesConfigurationAction, hostApplicationLifetime).CreateScope().ServiceProvider;

    public static IServiceProvider GetServiceProvider(
        Action<IServiceCollection> servicesConfigurationAction,
        IHostApplicationLifetime? hostApplicationLifetime = null,
        bool validateScopes = true)
    {
        ServiceCollection services = [];
        services.AddSingleton(hostApplicationLifetime ?? Substitute.For<IHostApplicationLifetime>());

        servicesConfigurationAction(services);

        ServiceProviderOptions options = new() { ValidateScopes = validateScopes };
        return services.BuildServiceProvider(options);
    }

    public static IServiceProvider GetSubstitute(TimeProvider? timeProvider = null)
    {
        IServiceProvider serviceProvider = Substitute.For<IServiceProvider>();
        serviceProvider.GetService(typeof(TimeProvider)).Returns(timeProvider ?? TimeProvider.System);

        return serviceProvider;
    }
}
