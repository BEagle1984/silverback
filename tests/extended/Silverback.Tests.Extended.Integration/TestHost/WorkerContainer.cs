// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Threading.Tasks;
using DotNet.Testcontainers.Containers;

namespace Silverback.Tests.Extended.Integration.TestHost;

public sealed class WorkerContainer : IAsyncDisposable
{
    private readonly IContainer _container;

    public WorkerContainer(string name, IContainer container)
    {
        Name = name;
        _container = container;
    }

    // Not IContainer.Name, which Testcontainers reports with Docker's leading slash
    public string Name { get; }

    public Task StartAsync() => _container.StartAsync();

    public Task StopAsync() => _container.StopAsync();

    public Task<long> GetExitCodeAsync() => _container.GetExitCodeAsync();

    // IContainer.State isn't refreshed when the container exits on its own
    public async Task<bool> IsRunningAsync()
    {
        string running = await DockerTestsFixture.RunDockerAsync(TimeSpan.FromSeconds(20), "inspect", "--format", "{{.State.Running}}", Name);

        return bool.Parse(running.Trim());
    }

    public ValueTask DisposeAsync() => _container.DisposeAsync();
}
