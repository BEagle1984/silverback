// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using System.Windows.Input;
using Confluent.Kafka;
using DotNet.Testcontainers.Containers;
using Microsoft.Extensions.Logging;
using Silverback.Tests.Extended.TestBench.Containers;
using Silverback.Tests.Extended.TestBench.Producer;
using Silverback.Tests.Extended.TestBench.ViewModel.Framework;

namespace Silverback.Tests.Extended.TestBench.ViewModel.Containers;

public class ContainerInstanceViewModel : ViewModelBase
{
    private readonly IContainer _container;

    private readonly ILogger<ContainerInstanceViewModel> _logger;

    private readonly System.Threading.Lock _stopLock = new();

    private Task? _stopTask;

    public ContainerInstanceViewModel(
        string name,
        DockerImage image,
        IContainer container,
        MessagesTracker messagesTracker,
        MainViewModel mainViewModel,
        ILoggerFactory loggerFactory)
    {
        Name = name;
        Image = image;
        _container = container;
        LogParser = new ContainerLogParser(
            this,
            mainViewModel,
            messagesTracker,
            loggerFactory.CreateLogger<ContainerLogParser>());

        _logger = loggerFactory.CreateLogger<ContainerInstanceViewModel>();

        StopCommand = new AsyncRelayCommand(
            StopAsync,
            () => Status == ContainerStatus.Running);
    }

    public ICommand StopCommand { get; }

    // Not IContainer.Name, which Testcontainers reports with Docker's leading slash
    public string Name { get; }

    public DockerImage Image { get; }

    public ContainerLogParser LogParser { get; }

    public ContainerStatisticsViewModel Statistics { get; } = new();

    public ObservableCollection<TopicPartition> AssignedKafkaPartitions { get; } = [];

    public ObservableCollection<string> SubscribedMqttTopics { get; } = [];

    public DateTime? Started
    {
        get;
        private set => SetProperty(ref field, value, nameof(Started));
    }

    public DateTime? Stopped
    {
        get;
        private set => SetProperty(ref field, value, nameof(Stopped));
    }

    public ContainerStatus Status
    {
        get;
        private set => SetProperty(ref field, value, nameof(Status));
    } = ContainerStatus.Starting;

    public void SetStarted(DateTime started)
    {
        Started = started;
        Status = ContainerStatus.Running;
    }

    public void SetStopped(DateTime stopped)
    {
        Stopped = stopped;
        Status = ContainerStatus.Stopped;
    }

    // Both the Stop button and the orchestrator (scale in, shutdown) can stop the same container: they share a single stop
    public Task StopAsync()
    {
        lock (_stopLock)
        {
            return _stopTask ??= Task.Run(StopCoreAsync);
        }
    }

    private async Task StopCoreAsync()
    {
        // Stopped before being disposed, because DisposeAsync kills the container and the consumer wouldn't leave its group
        try
        {
            Status = ContainerStatus.Stopping;
            await _container.StopAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Failed to stop container {ContainerName} gracefully", Name);
        }

        try
        {
            await _container.DisposeAsync().ConfigureAwait(false);

            _logger.LogInformation("Stopped container {ContainerName}", Name);
        }
        catch (Exception exception)
        {
            // The resource reaper removes the container when the test bench exits
            _logger.LogError(exception, "Failed to remove container {ContainerName}", Name);
        }
    }
}
