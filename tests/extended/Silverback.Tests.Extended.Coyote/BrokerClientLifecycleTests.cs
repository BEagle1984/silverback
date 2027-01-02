// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Coyote.Random;
using Microsoft.Coyote.Specifications;
using Microsoft.Coyote.SystematicTesting;
using Microsoft.Extensions.DependencyInjection;
using Silverback.Configuration;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;

namespace Silverback.Tests.Extended.Coyote;

/// <summary>
///     Each test is executed many times by Coyote, which explores a different interleaving of its tasks every time and detects the deadlocks.
/// </summary>
public static class BrokerClientLifecycleTests
{
    /// <summary>
    ///     Two calls made after a failed connect must share a single connection, instead of one disconnecting the connection of the other.
    /// </summary>
    /// <returns>
    ///     A <see cref="Task" /> representing the asynchronous operation.
    /// </returns>
    [Test]
    public static async Task ConnectAsync_ShouldConnectOnce_WhenCalledConcurrentlyAfterFailure()
    {
        await using TestBrokerClient client = CreateClient();
        int initializedFailures = 1;
        int disconnectingFailures = 1;
        client.Initialized.AddHandler(_ => FailIf(initializedFailures-- > 0));
        client.Disconnecting.AddHandler(_ => FailIf(disconnectingFailures-- > 0));

        try
        {
            await client.ConnectAsync();
            Specification.Assert(false, "The first connect was expected to fail.");
        }
        catch (InvalidOperationException)
        {
            // Expected
        }

        int connectCount = client.ConnectCount;

        await Task.WhenAll(
            Task.Run(async () => await client.ConnectAsync()),
            Task.Run(async () => await client.ConnectAsync()));

        Specification.Assert(client.Status == ClientStatus.Initialized, $"Status: {client.Status}");
        Specification.Assert(client.ConnectCount == connectCount + 1, $"Connected {client.ConnectCount - connectCount} times");
    }

    /// <summary>
    ///     Whatever is called concurrently, also by the handlers, the calls return and the client follows the last one.
    /// </summary>
    /// <returns>
    ///     A <see cref="Task" /> representing the asynchronous operation.
    /// </returns>
    [Test]
    public static async Task LifecycleCalls_ShouldLetLatestRequestWin_WhenCalledConcurrently()
    {
        Generator generator = Generator.Create();
        await using TestBrokerClient client = CreateClient();
        bool isHandlerCalling = true;

        ValueTask CallOnceAsync(BrokerClient callingClient)
        {
            if (!isHandlerCalling)
                return ValueTask.CompletedTask;

            isHandlerCalling = false;

            return CallAsync(callingClient, generator.NextInteger(3));
        }

        AsyncEvent<BrokerClient>[] events = [client.Initializing, client.Initialized, client.Disconnecting, client.Disconnected];
        events[generator.NextInteger(events.Length)].AddHandler(CallOnceAsync);

        int[] calls = [.. Enumerable.Range(0, 3).Select(_ => generator.NextInteger(3))];
        await Task.WhenAll(calls.Select(call => Task.Run(async () => await CallAsync(client, call))));

        isHandlerCalling = false;
        bool isConnecting = generator.NextBoolean();
        await CallAsync(client, isConnecting ? 0 : 1);

        ClientStatus expectedStatus = isConnecting ? ClientStatus.Initialized : ClientStatus.Disconnected;
        Specification.Assert(client.Status == expectedStatus, $"Status: {client.Status}, expected: {expectedStatus}");
    }

    /// <summary>
    ///     A client that is disposed while it's being used always ends up disconnected.
    /// </summary>
    /// <returns>
    ///     A <see cref="Task" /> representing the asynchronous operation.
    /// </returns>
    [Test]
    public static async Task DisposeAsync_ShouldLeaveClientDisconnected_WhenCalledConcurrently()
    {
        Generator generator = Generator.Create();
        await using TestBrokerClient client = CreateClient();
        int firstCall = generator.NextInteger(3);
        int secondCall = generator.NextInteger(3);

        await Task.WhenAll(
            Task.Run(async () => await CallAsync(client, firstCall)),
            Task.Run(async () => await CallAsync(client, secondCall)),
            Task.Run(async () => await client.DisposeAsync()));

        Specification.Assert(client.Status == ClientStatus.Disconnected, $"Status: {client.Status}");
        Specification.Assert(!client.IsConnected, "The connection is still open.");
    }

    private static TestBrokerClient CreateClient()
    {
        ServiceCollection services = new();
        services.AddLogging();
        services.AddSilverback();

        return new TestBrokerClient(services.BuildServiceProvider().GetRequiredService<ISilverbackLogger<TestBrokerClient>>());
    }

    private static ValueTask CallAsync(BrokerClient client, int call) =>
        call switch
        {
            0 => client.ConnectAsync(),
            1 => client.DisconnectAsync(),
            _ => client.ReconnectAsync()
        };

    private static ValueTask FailIf(bool isFailing) =>
        isFailing ? throw new InvalidOperationException("Handler failed.") : ValueTask.CompletedTask;

    // Checks that the client never connects or disconnects twice in a row, nor while another transition is running
    private sealed class TestBrokerClient : BrokerClient
    {
        private bool _isInTransition;

        public TestBrokerClient(ISilverbackLogger logger)
            : base("test-client", TimeProvider.System, logger)
        {
        }

        public int ConnectCount { get; private set; }

        public bool IsConnected { get; private set; }

        protected override async ValueTask ConnectCoreAsync()
        {
            ConnectCount++;
            await ChangeConnectionAsync(true);
        }

        protected override async ValueTask DisconnectCoreAsync() => await ChangeConnectionAsync(false);

        private async Task ChangeConnectionAsync(bool isConnecting)
        {
            Specification.Assert(!_isInTransition, "Two transitions are running at the same time.");
            Specification.Assert(IsConnected != isConnecting, $"Already {(isConnecting ? "connected" : "disconnected")}.");

            _isInTransition = true;
            await Task.Yield();
            IsConnected = isConnecting;
            _isInTransition = false;
        }
    }
}
