// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using JetBrains.Annotations;
using Silverback.Util;

namespace Silverback.Messaging.Broker;

internal sealed class BrokerClientCollection : IBrokerClientCollection, IDisposable, IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, IBrokerClient> _clients = [];

    public int Count => _clients.Count;

    public IBrokerClient this[string name] => _clients[name];

    public void Add(IBrokerClient client)
    {
        if (!_clients.TryAdd(client.Name, client))
            throw new InvalidOperationException($"A client with name '{client.Name}' has already been added.");
    }

    public ValueTask ConnectAllAsync() => CallAll(client => client.ConnectAsync()).AwaitAllAsync();

    public ValueTask DisconnectAllAsync() => CallAll(client => client.DisconnectAsync()).AwaitAllAsync();

    /// <summary>
    ///     Lets all the clients accept a connect (see <see cref="BrokerClient.AcceptConnect" />), without waiting for it.
    /// </summary>
    /// <param name="isRetry">
    ///     A value indicating whether a connect that failed is repeated.
    /// </param>
    /// <returns>
    ///     The accepted calls.
    /// </returns>
    public IReadOnlyCollection<AcceptedCall> AcceptConnects(bool isRetry) =>
        AcceptAll(client => client.AcceptConnect(isRetry), client => client.ConnectAsync());

    /// <summary>
    ///     Lets all the clients accept a disconnect (see <see cref="BrokerClient.AcceptDisconnect" />), without waiting for it.
    /// </summary>
    /// <param name="isFinal">
    ///     A value indicating whether the connects must be ignored from now on, until <see cref="AllowConnects" /> is called.
    /// </param>
    /// <returns>
    ///     The accepted calls.
    /// </returns>
    public IReadOnlyCollection<AcceptedCall> AcceptDisconnects(bool isFinal) =>
        AcceptAll(client => client.AcceptDisconnect(isFinal), client => client.DisconnectAsync());

    /// <summary>
    ///     Lets the clients be connected again after a final disconnect (see <see cref="AcceptDisconnects" />).
    /// </summary>
    public void AllowConnects()
    {
        foreach (BrokerClient client in _clients.Values.OfType<BrokerClient>())
        {
            client.AllowConnect();
        }
    }

    public void Dispose() => _clients.Values.DisposeAll();

    public ValueTask DisposeAsync() => _clients.Values.DisposeAllAsync();

    [MustDisposeResource]
    public IEnumerator<IBrokerClient> GetEnumerator() => _clients.Values.GetEnumerator();

    [MustDisposeResource]
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    // Turns also an exception thrown synchronously into a failed task, for the other clients to be called nevertheless
    private static async Task CallAsync(IBrokerClient client, Func<IBrokerClient, ValueTask> call) =>
        await call.Invoke(client).ConfigureAwait(false);

    private static AcceptedCall AcceptCall(IBrokerClient client, Func<IBrokerClient, ValueTask> call)
    {
        bool wasConnected = client.Status is ClientStatus.Initialized or ClientStatus.Initializing;

        return new AcceptedCall(CallAsync(client, call), CanWait: true) { WasConnected = wasConnected };
    }

    // A client that isn't a BrokerClient (e.g. mocked) can only be called through the interface
    private List<AcceptedCall> AcceptAll(Func<BrokerClient, AcceptedCall> acceptCall, Func<IBrokerClient, ValueTask> call) =>
    [
        .. _clients.Values.Select(client => client is BrokerClient brokerClient
            ? acceptCall.Invoke(brokerClient)
            : AcceptCall(client, call))
    ];

    // The clients are called one after the other on the calling thread, by which they recognize the calls from inside. They only accept the
    // call before returning.
    private List<ValueTask> CallAll(Func<IBrokerClient, ValueTask> call) =>
        [.. _clients.Values.Select(client => new ValueTask(CallAsync(client, call)))];
}
