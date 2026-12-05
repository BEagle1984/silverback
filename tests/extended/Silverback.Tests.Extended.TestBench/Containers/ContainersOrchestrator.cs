// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Docker.DotNet;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using Microsoft.Extensions.Logging;
using Silverback.Tests.Extended.TestBench.Producer;
using Silverback.Tests.Extended.TestBench.Utils;
using Silverback.Tests.Extended.TestBench.ViewModel;
using Silverback.Tests.Extended.TestBench.ViewModel.Containers;

namespace Silverback.Tests.Extended.TestBench.Containers;

public sealed class ContainersOrchestrator : IDisposable
{
    private const int InitialInstancesCount = 2;

    private readonly Dictionary<string, int> _containersCounters = [];

    private readonly List<ContainerInstanceViewModel> _containers = [];

    private readonly MainViewModel _mainViewModel;

    private readonly MessagesTracker _messagesTracker;

    private readonly ILogger<ContainersOrchestrator> _logger;

    private readonly ILoggerFactory _loggerFactory;

    private readonly SemaphoreSlim _semaphore = new(1, 1);

    private bool _disposed;

    public ContainersOrchestrator(
        MainViewModel mainViewModel,
        MessagesTracker messagesTracker,
        ILoggerFactory loggerFactory)
    {
        _mainViewModel = mainViewModel;
        _messagesTracker = messagesTracker;
        _logger = loggerFactory.CreateLogger<ContainersOrchestrator>();
        _loggerFactory = loggerFactory;
    }

    public Task InitDefaultInstancesAsync() => SetInstancesAsync(InitialInstancesCount);

    public Task SetInstancesAsync(int count) => SetInstancesAsync(DockerImagesBuilder.DefaultImage, count);

    public Task SetInstancesAsync(DockerImage dockerImage, int count) =>
        ExecuteExclusivelyAsync(async () =>
        {
            ContainerInstanceViewModel[] existingContainers = GetExistingContainers(dockerImage);

            if (existingContainers.Length < count)
                await IncrementInstancesAsync(dockerImage, count, existingContainers).ConfigureAwait(false);
            else if (existingContainers.Length > count)
                await DecrementInstancesAsync(dockerImage, count, existingContainers).ConfigureAwait(false);
        });

    public Task ScaleOutAsync() => ScaleOutAsync(DockerImagesBuilder.DefaultImage);

    public Task ScaleOutAsync(DockerImage dockerImage) =>
        ExecuteExclusivelyAsync(() =>
        {
            ContainerInstanceViewModel[] existingContainers = GetExistingContainers(dockerImage);
            return IncrementInstancesAsync(dockerImage, existingContainers.Length + 1, existingContainers);
        });

    public Task ScaleInAsync() => ScaleInAsync(DockerImagesBuilder.DefaultImage);

    public Task ScaleInAsync(DockerImage dockerImage) =>
        ExecuteExclusivelyAsync(() =>
        {
            ContainerInstanceViewModel[] existingContainers = GetExistingContainers(dockerImage);

            return existingContainers.Length == 0
                ? Task.CompletedTask
                : DecrementInstancesAsync(dockerImage, existingContainers.Length - 1, existingContainers);
        });

    // Called on the UI thread when the host is disposed. It blocks until the containers are stopped, so the work runs on the thread
    // pool and nothing it waits for (including a scaling operation in progress) may need the UI thread.
    public void Dispose() => Task.Run(DisposeCoreAsync).GetAwaiter().GetResult();

    private static async Task<IContainer> StartContainerAsync(DockerImage dockerImage, string containerName, bool isRetry = false)
    {
        IContainer container = new ContainerBuilder($"{dockerImage.Name}:{dockerImage.Tag}")
            .WithName(containerName)
            .WithBindMount(FileSystemHelper.LogsFolder, "/logs", AccessMode.ReadWrite)
            .WithEnvironment("CONTAINER_NAME", containerName)
            .WithEnvironment("LOG_PATH", $"/logs/{containerName}.log")
            .WithNetwork("silverback_default")
            .Build();

        try
        {
            await container.StartAsync().ConfigureAwait(false);

            return container;
        }
        catch (DockerApiException exception) when (exception.StatusCode == HttpStatusCode.Conflict && !isRetry)
        {
            await container.DisposeAsync().ConfigureAwait(false);

            // A container with the same name is left over from a previous session (e.g. the reaper didn't remove it yet)
            await RemoveContainerAsync(containerName).ConfigureAwait(false);

            return await StartContainerAsync(dockerImage, containerName, true).ConfigureAwait(false);
        }
        catch
        {
            await container.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task RemoveContainerAsync(string containerName)
    {
        using DockerClient dockerClient = TestcontainersSettings.OS.DockerEndpointAuthConfig
            .GetDockerClientBuilder(ResourceReaper.DefaultSessionId)
            .Build();

        try
        {
            await dockerClient.Containers.RemoveContainerAsync(
                    containerName,
                    new Docker.DotNet.Models.ContainerRemoveParameters { Force = true, RemoveVolumes = true })
                .ConfigureAwait(false);
        }
        catch (DockerContainerNotFoundException)
        {
            // Removed by the reaper in the meantime
        }
    }

    private async Task ExecuteExclusivelyAsync(Func<Task> action)
    {
        await _semaphore.WaitAsync().ConfigureAwait(false);

        try
        {
            if (_disposed)
                return;

            await action().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // The scaling operations are fired and forgotten by the UI commands and the random scaler
            _logger.LogError(exception, "Failed to scale the containers");
            throw;
        }
        finally
        {
            _semaphore.Release();
        }
    }

    private async Task DisposeCoreAsync()
    {
        await _semaphore.WaitAsync().ConfigureAwait(false);

        try
        {
            if (_disposed)
                return;

            _disposed = true;

            await Task.WhenAll(_containers.Select(container => container.StopAsync())).ConfigureAwait(false);
        }
        finally
        {
            _semaphore.Release();
        }
    }

    // Oldest first, so that scaling in stops the oldest containers
    private ContainerInstanceViewModel[] GetExistingContainers(DockerImage dockerImage) =>
    [
        .. _containers
            .Where(container => container.Image == dockerImage && container.Status == ContainerStatus.Running)
    ];

    private async Task IncrementInstancesAsync(DockerImage dockerImage, int count, ContainerInstanceViewModel[] existingContainers)
    {
        _logger.LogInformation(
            "Increasing {ImageName} instances from {CurrentCount} to {DesiredCount}",
            dockerImage.Name,
            existingContainers.Length,
            count);

        for (int i = 0; i < count - existingContainers.Length; i++)
        {
            string containerName = $"{dockerImage.Name}-{GetNextContainerIndex(dockerImage.Name)}";
            IContainer container = await StartContainerAsync(dockerImage, containerName).ConfigureAwait(false);

            ContainerInstanceViewModel containerInstance = new(
                containerName,
                dockerImage,
                container,
                _messagesTracker,
                _mainViewModel,
                _loggerFactory);

            _containers.Add(containerInstance);

            // Not awaited: the UI thread may be blocked waiting for this operation to complete (see Dispose)
            _ = Application.Current.Dispatcher.InvokeAsync(() => _mainViewModel.ContainerInstances.Insert(0, containerInstance));

            _logger.LogInformation("Started container {ContainerName}", containerName);
        }
    }

    private async Task DecrementInstancesAsync(DockerImage dockerImage, int count, ContainerInstanceViewModel[] existingContainers)
    {
        _logger.LogInformation(
            "Decrementing {ImageName} instances from {CurrentCount} to {DesiredCount}",
            dockerImage.Name,
            existingContainers.Length,
            count);

        foreach (ContainerInstanceViewModel container in existingContainers.Take(existingContainers.Length - count))
        {
            await container.StopAsync().ConfigureAwait(false);
        }
    }

    private int GetNextContainerIndex(string imageName)
    {
        _containersCounters.TryGetValue(imageName, out int currentCount);
        return _containersCounters[imageName] = currentCount + 1;
    }
}
