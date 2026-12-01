// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Configuration;
using Silverback.Tests.Logging;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Configuration;

public class BrokerClientsBootstrapperTests
{
    [Fact]
    public async Task InitializeAllAsync_ShouldLogErrorAndContinue_WhenConfiguratorThrows()
    {
        RecordingBrokerClientsConfigurator recordingConfigurator = new();
        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services => services
            .AddLoggerSubstitute()
            .AddSilverback()
            .WithConnectionToMessageBroker()
            .AddBrokerClientsConfigurator<ThrowingBrokerClientsConfigurator>()
            .AddBrokerClientsConfigurator(_ => recordingConfigurator));
        BrokerClientsBootstrapper bootstrapper = serviceProvider.GetRequiredService<BrokerClientsBootstrapper>();
        LoggerSubstitute<BrokerClientsConfigurationBuilder> logger = (LoggerSubstitute<BrokerClientsConfigurationBuilder>)serviceProvider
            .GetRequiredService<ILogger<BrokerClientsConfigurationBuilder>>();

        await bootstrapper.InitializeAllAsync();

        logger.Received(
            LogLevel.Critical,
            typeof(InvalidOperationException),
            "Error occurred configuring endpoints | Configurator: ThrowingBrokerClientsConfigurator",
            1102);
        recordingConfigurator.ConfigureCount.ShouldBe(1);
    }

    private sealed class ThrowingBrokerClientsConfigurator : IBrokerClientsConfigurator
    {
        public void Configure(BrokerClientsConfigurationBuilder builder) => throw new InvalidOperationException("test");
    }

    private sealed class RecordingBrokerClientsConfigurator : IBrokerClientsConfigurator
    {
        public int ConfigureCount { get; private set; }

        public void Configure(BrokerClientsConfigurationBuilder builder) => ConfigureCount++;
    }
}
