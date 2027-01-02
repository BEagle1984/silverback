// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Messaging.Configuration;
using Silverback.Tests.Integration.E2E.TestTypes.Messages;
using Xunit;

namespace Silverback.Tests.Integration.E2E;

[Trait("Type", "E2E")]
[Trait("Broker", "Kafka")]
public class ApplicationStoppingTests
{
    [Theory]
    [InlineData(BrokerClientConnectionMode.Startup)]
    [InlineData(BrokerClientConnectionMode.AfterStartup)]
    public async Task StopApplication_ShouldStopHost_WhenInitializedHandlerWaitsForDisconnecting(BrokerClientConnectionMode mode)
    {
        TimeSpan timeout = TimeSpan.FromSeconds(15);
        TaskCompletionSource handlerStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource disconnecting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using IHost host = new HostBuilder()
            .ConfigureServices(services => services
                .AddLogging()
                .AddSilverback()
                .WithConnectionToMessageBroker(options => options
                    .AddMockedKafka()
                    .WithConnectionOptions(new BrokerClientConnectionOptions { Mode = mode }))
                .AddKafkaClients(clients => clients
                    .WithBootstrapServers("PLAINTEXT://e2e")
                    .AddProducer(
                        "producer",
                        producer => producer.Produce<TestEventOne>(endpoint => endpoint.ProduceTo("shutdown-output"))))
                .AddCallback(serviceProvider => new ClientsConfiguredCallback(() =>
                {
                    IBrokerClient client = serviceProvider.GetRequiredService<IBrokerClientCollection>()["producer"];
                    client.Initialized.AddHandler(async _ =>
                    {
                        handlerStarted.TrySetResult();
                        await disconnecting.Task;
                    });
                    client.Disconnecting.AddHandler(_ =>
                    {
                        disconnecting.TrySetResult();

                        return ValueTask.CompletedTask;
                    });
                })))
            .Build();

        // Like an application that is stopped while it's starting
        Task runTask = host.RunAsync();
        await handlerStarted.Task.WaitAsync(timeout);
        host.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();

        await runTask.WaitAsync(timeout);
        disconnecting.Task.IsCompleted.ShouldBeTrue();
    }

    private sealed class ClientsConfiguredCallback : IBrokerClientsConfiguredCallback
    {
        private readonly Action _action;

        public ClientsConfiguredCallback(Action action)
        {
            _action = action;
        }

        public Task OnBrokerClientsConfiguredAsync(BrokerClientsConfiguredCallbackContext context)
        {
            _action.Invoke();

            return Task.CompletedTask;
        }
    }
}
