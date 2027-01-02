// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shouldly;
using Silverback.Configuration;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Messaging.Broker.Mqtt;
using Silverback.Messaging.Configuration;
using Silverback.Tests.Integration.E2E.TestTypes;
using Silverback.Tests.Integration.E2E.TestTypes.Logging;
using Silverback.Tests.Integration.E2E.TestTypes.Messages;
using Xunit;

namespace Silverback.Tests.Integration.E2E;

// Runs its own host instead of the one of E2ETests, since the application is stopped while it's still starting
[Trait("Type", "E2E")]
[Trait("Broker", "MQTT")]
public class ClientsConnectedCallbackShutdownTests
{
    [Theory]
    [InlineData(BrokerClientConnectionMode.Startup)]
    [InlineData(BrokerClientConnectionMode.AfterStartup)]
    public async Task StopAsync_ShouldCancelClientsConnectedCallback_WhenPublishingToUnavailableBroker(BrokerClientConnectionMode mode)
    {
        TimeSpan timeout = TimeSpan.FromSeconds(15);
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using LogEventsCollector logEventsCollector = new();
        int callsCount = 0;

        using IHost application = BuildHostWithUnavailableBroker(
            mode,
            logEventsCollector,
            async (producer, context) =>
            {
                Interlocked.Increment(ref callsCount);
                ValueTask<IBrokerMessageIdentifier?> producing = producer.ProduceAsync(
                    new TestEventOne(),
                    cancellationToken: context.CancellationToken);
                started.TrySetResult();
                await producing;
            });

        await StartAndStopAsync(application, started.Task, timeout);

        callsCount.ShouldBe(1);
        logEventsCollector.Count(IntegrationLogEvents.BrokerClientsInitializationError.EventId).ShouldBe(0);
        logEventsCollector.Count(IntegrationLogEvents.CallbackError.EventId).ShouldBe(0);
        application.Services.GetRequiredService<IBrokerClientCollection>().Single().Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Theory]
    [InlineData(BrokerClientConnectionMode.Startup)]
    [InlineData(BrokerClientConnectionMode.AfterStartup)]
    public async Task StopAsync_ShouldLogError_WhenClientsConnectedCallbackFailsForOtherReason(BrokerClientConnectionMode mode)
    {
        TimeSpan timeout = TimeSpan.FromSeconds(15);
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using LogEventsCollector logEventsCollector = new();

        using IHost application = BuildHostWithUnavailableBroker(
            mode,
            logEventsCollector,
            async (_, context) =>
            {
                TaskCompletionSource canceled = new(TaskCreationOptions.RunContinuationsAsynchronously);
                await using CancellationTokenRegistration registration = context.CancellationToken.Register(() => canceled.TrySetResult());
                started.TrySetResult();
                await canceled.Task;
                throw new InvalidOperationException("test");
            });

        await StartAndStopAsync(application, started.Task, timeout);

        logEventsCollector.Count(IntegrationLogEvents.BrokerClientsInitializationError.EventId).ShouldBe(1);
        application.Services.GetRequiredService<IBrokerClientCollection>().Single().Status.ShouldBe(ClientStatus.Disconnected);
    }

    private static IHost BuildHostWithUnavailableBroker(
        BrokerClientConnectionMode mode,
        LogEventsCollector logEventsCollector,
        Func<IProducer, BrokerClientsConnectedCallbackContext, Task> onConnected)
    {
        IHost application = new HostBuilder()
            .ConfigureServices(services =>
            {
                services.AddLogging(logging => logging.AddProvider(logEventsCollector))
                    .AddSilverback()
                    .WithConnectionToMessageBroker(options =>
                    {
                        options.AddMockedMqtt();

                        if (mode == BrokerClientConnectionMode.Startup)
                            options.ConnectAtStartup();
                        else
                            options.ConnectAfterStartup();
                    })
                    .AddMqttClients(clients => clients
                        .ConnectViaTcp("e2e-mqtt-broker")
                        .AddClient(client => client
                            .WithClientId("shutdown-producer")
                            .Produce<TestEventOne>(endpoint => endpoint.ProduceTo("shutdown-output"))))
                    .AddCallback(serviceProvider => new ProducingBrokerClientsConnectedCallback(
                        serviceProvider.GetRequiredService<IProducerCollection>().Single(),
                        onConnected));
                services.AddSingleton<IMqttNetClientFactory, RecordingMqttNetClientFactory>();
            })
            .Build();

        ((RecordingMqttNetClientFactory)application.Services.GetRequiredService<IMqttNetClientFactory>()).IsBrokerUnavailable = true;

        return application;
    }

    // When the clients connect at startup, the host is still starting and its start is canceled
    private static async Task StartAndStopAsync(IHost application, Task callbackStarted, TimeSpan timeout)
    {
        Task starting = Task.Run(() => application.StartAsync());
        await callbackStarted.WaitAsync(timeout);

        application.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
        _ = await Record.ExceptionAsync(() => starting.WaitAsync(timeout));
        starting.IsCompleted.ShouldBeTrue();

        await application.StopAsync().WaitAsync(timeout);
    }

    private sealed class ProducingBrokerClientsConnectedCallback : IBrokerClientsConnectedCallback
    {
        private readonly IProducer _producer;

        private readonly Func<IProducer, BrokerClientsConnectedCallbackContext, Task> _handler;

        public ProducingBrokerClientsConnectedCallback(
            IProducer producer,
            Func<IProducer, BrokerClientsConnectedCallbackContext, Task> handler)
        {
            _producer = producer;
            _handler = handler;
        }

        public Task OnBrokerClientsConnectedAsync(BrokerClientsConnectedCallbackContext context) => _handler.Invoke(_producer, context);
    }
}
