// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using Shouldly;
using Xunit;

namespace Silverback.Tests.Extended.Integration.TestHost;

public sealed class ContainerTestRun : IAsyncDisposable
{
    private readonly List<WorkerContainer> _containers = [];

    private readonly ITestOutputHelper _output;

    public ContainerTestRun(ITestOutputHelper output)
    {
        _output = output;
        Prefix = $"stress-{DateTime.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid():N}";
        Artifacts = Path.Combine(DockerTestsFixture.RepositoryRoot, "tests/extended/artifacts", Prefix);
        Directory.CreateDirectory(Artifacts);
        _output.WriteLine($"Artifacts: {Artifacts}");
    }

    public string Prefix { get; }

    public string Artifacts { get; }

    public static Task<string> LogsAsync(WorkerContainer container) =>
        DockerTestsFixture.RunDockerAsync(TimeSpan.FromSeconds(20), "logs", "--timestamps", container.Name);

    public async Task<WorkerContainer> StartAsync(string member, params string[] environment)
    {
        string name = $"{Prefix}-{member}";
        ContainerBuilder builder = new ContainerBuilder(DockerTestsFixture.WorkerImage)
            .WithName(name)
            .WithNetwork("silverback_default")
            .WithBindMount(Artifacts, "/evidence", AccessMode.ReadWrite)
            .WithCreateParameterModifier(parameters => parameters.HostConfig!.CapAdd = ["SYS_PTRACE"])
            .WithEnvironment("PREFIX", Prefix)
            .WithEnvironment("MEMBER", member);

        foreach (string variable in environment)
        {
            string[] parts = variable.Split('=', 2);

            if (parts.Length != 2)
                throw new ArgumentException($"Expected KEY=VALUE, got '{variable}'.", nameof(environment));

            builder = builder.WithEnvironment(parts[0], parts[1]);
        }

        WorkerContainer container = new(name, builder.Build());
        _containers.Add(container);
        await File.WriteAllTextAsync(Path.Combine(Artifacts, $"{member}-settings.json"), JsonSerializer.Serialize(environment));
        await container.StartAsync();
        _output.WriteLine($"Started {name}");

        return container;
    }

    public async Task StopAsync(WorkerContainer container, bool requireSuccess = true)
    {
        await container.StopAsync().WaitAsync(TimeSpan.FromSeconds(40));

        if (requireSuccess)
            (await container.GetExitCodeAsync()).ShouldBe(0, $"{container.Name} should shut down gracefully");

        _output.WriteLine($"Stopped {container.Name}");
    }

    public async Task WaitForLogAsync(WorkerContainer container, string marker, TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;

        while (DateTime.UtcNow < deadline)
        {
            (await container.IsRunningAsync()).ShouldBeTrue($"{container.Name} exited before '{marker}'");

            if ((await LogsAsync(container)).Contains(marker, StringComparison.Ordinal))
                return;

            await Task.Delay(200);
        }

        throw new TimeoutException($"{container.Name} did not report '{marker}'. Artifacts: {Artifacts}. {await LogsAsync(container)}");
    }

    public async Task CaptureDiagnosticsAsync(WorkerContainer container)
    {
        if (!await container.IsRunningAsync())
            return;

        try
        {
            string stacks = await DockerTestsFixture.RunDockerAsync(
                TimeSpan.FromSeconds(20), "exec", container.Name, "/tools/dotnet-stack", "report", "--process-id", "1");

            await File.WriteAllTextAsync(Path.Combine(Artifacts, container.Name + "-stacks.txt"), stacks);
            await DockerTestsFixture.RunDockerAsync(
                TimeSpan.FromSeconds(40),
                [
                    "exec", container.Name,
                    "/tools/dotnet-dump", "collect",
                    "--process-id", "1",
                    "--type", "Mini",
                    "--output", "/evidence/" + container.Name + ".dmp"
                ]);
        }
        catch (Exception exception)
        {
            await File.WriteAllTextAsync(Path.Combine(Artifacts, container.Name + "-diagnostics-error.txt"), exception.ToString());
            _output.WriteLine($"Diagnostic capture failed: {exception.Message}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        List<Exception> errors = [];

        foreach (WorkerContainer container in _containers.AsEnumerable().Reverse())
        {
            try
            {
                if (await container.IsRunningAsync())
                {
                    // A container still running during disposal usually means the assertion failed before normal shutdown
                    await CaptureDiagnosticsAsync(container);
                    await StopAsync(container, false);
                }

                await File.WriteAllTextAsync(Path.Combine(Artifacts, $"{container.Name}.log"), await LogsAsync(container));
                await File.WriteAllTextAsync(
                    Path.Combine(Artifacts, $"{container.Name}-inspect.json"),
                    await DockerTestsFixture.RunDockerAsync(TimeSpan.FromSeconds(20), "inspect", container.Name));
            }
            catch (Exception exception)
            {
                errors.Add(exception);
                _output.WriteLine($"Artifact capture failed: {exception}");
            }
            finally
            {
                try
                {
                    await container.DisposeAsync();
                }
                catch (Exception exception)
                {
                    errors.Add(exception);
                }
            }
        }

        if (errors.Count > 0)
            throw new AggregateException("Stress container cleanup failed.", errors);
    }
}
