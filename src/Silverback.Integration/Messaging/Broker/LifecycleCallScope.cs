// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Threading;

namespace Silverback.Messaging.Broker;

/// <summary>
///     Marks the calls made by the handlers and callbacks of a client, for its lifecycle methods to recognize the calls from inside: the ones
///     made by code that a transition of the client is, or can be, waiting for. Such a call would wait for itself.
/// </summary>
/// <remarks>
///     The mark also reaches the tasks that the handlers start. It ends with the scope: the tasks that outlive it can wait like any other
///     code.
/// </remarks>
internal sealed class LifecycleCallScope
{
    private static readonly AsyncLocal<LifecycleCallScope?> CurrentScope = new();

    [ThreadStatic]
    private static BrokerClient? _callingBackClient;

    private readonly BrokerClient _client;

    private readonly bool _isHoldingBackClient;

    private bool _isEnded;

    /// <summary>
    ///     Initializes a new instance of the <see cref="LifecycleCallScope" /> class.
    /// </summary>
    /// <param name="client">
    ///     The client that invokes the handlers.
    /// </param>
    /// <param name="isHoldingBackClient">
    ///     A value indicating whether a transition of the client waits for the handlers. It's <c>false</c> only for the
    ///     <see cref="BrokerClient.Initialized" /> ones.
    /// </param>
    public LifecycleCallScope(BrokerClient client, bool isHoldingBackClient)
    {
        _client = client;
        _isHoldingBackClient = isHoldingBackClient;
    }

    /// <summary>
    ///     Gets a value indicating whether the calling code is a handler or callback of any client, or belongs to the processing of any
    ///     consumer.
    /// </summary>
    public static bool IsInsideAny => _callingBackClient != null || Current != null || IsProcessing;

    private static LifecycleCallScope? Current => CurrentScope.Value is { _isEnded: false } scope ? scope : null;

    private static bool IsProcessing => ChannelIncarnation.Current is { Dead.IsCompleted: false };

    /// <summary>
    ///     Checks whether the transitions of the specified client can be waiting for the calling code.
    /// </summary>
    /// <param name="client">
    ///     The client.
    /// </param>
    /// <returns>
    ///     <c>true</c> if the call comes from inside, otherwise <c>false</c>.
    /// </returns>
    public static bool IsInside(BrokerClient client) =>
        _callingBackClient == client ||
        Current is { _isHoldingBackClient: true } scope && scope._client == client ||
        ChannelIncarnation.GetCallingProcessing(client) != null;

    /// <summary>
    ///     Checks whether the calling code can wait for the specified client to carry out its request.
    /// </summary>
    /// <param name="client">
    ///     The client.
    /// </param>
    /// <param name="isInTransition">
    ///     A value indicating whether the client is already connecting, disconnecting or about to be stopped. The code called from inside
    ///     another client waits only for a transition that it begins itself: the handlers of two clients could otherwise wait for each other.
    /// </param>
    /// <returns>
    ///     <c>true</c> if the calling code can wait, otherwise <c>false</c>.
    /// </returns>
    public static bool CanWaitFor(BrokerClient client, bool isInTransition)
    {
        if (IsInside(client))
            return false;

        return !isInTransition || !IsInsideOther(client);
    }

    /// <summary>
    ///     Invokes a synchronous callback that a disconnection of the client waits for. The calls are recognized only on the thread that
    ///     executes the callback, since flowing a value for each produced message would slow down producing.
    /// </summary>
    /// <typeparam name="TArg">
    ///     The type of the argument.
    /// </typeparam>
    /// <param name="client">
    ///     The client.
    /// </param>
    /// <param name="callback">
    ///     The callback.
    /// </param>
    /// <param name="argument">
    ///     The argument to be passed to the callback.
    /// </param>
    public static void InvokeCallback<TArg>(BrokerClient client, Action<TArg> callback, TArg argument)
    {
        BrokerClient? previousClient = _callingBackClient;
        _callingBackClient = client;

        try
        {
            callback.Invoke(argument);
        }
        finally
        {
            _callingBackClient = previousClient;
        }
    }

    /// <summary>
    ///     Marks the code executed by the calling async method from now on, and the tasks that it starts.
    /// </summary>
    public void Enter() => CurrentScope.Value = this;

    /// <summary>
    ///     Ends the scope, once the client doesn't wait for the handlers anymore.
    /// </summary>
    public void End() => _isEnded = true;

    // The client doesn't wait for its own Initialized handlers
    private static bool IsInsideOther(BrokerClient client) =>
        _callingBackClient != null || Current is { } scope && scope._client != client || IsProcessing;
}
