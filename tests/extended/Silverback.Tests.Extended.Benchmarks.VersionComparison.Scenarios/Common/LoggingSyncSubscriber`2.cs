// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Logging;

namespace Silverback.Tests.Extended.Benchmarks.VersionComparison.Scenarios.Common;

/// <summary>
///     A sync subscriber that only logs the message, at a disabled level.
/// </summary>
/// <typeparam name="TMessage">
///     The type of the message.
/// </typeparam>
/// <typeparam name="TMarker">
///     Any type that makes the subscriber type unique, to register several subscribers of the same message.
/// </typeparam>
/// <remarks>
///     The unique types can't derive from a common subscriber, since Silverback ignores the inherited methods that aren't explicitly
///     marked as subscribers.
/// </remarks>
public class LoggingSyncSubscriber<TMessage, TMarker>
{
    private readonly ILogger _logger;

    public LoggingSyncSubscriber(ILogger<LoggingSyncSubscriber<TMessage, TMarker>> logger)
    {
        _logger = logger;
    }

    [SuppressMessage("ReSharper", "UnusedMember.Global", Justification = "Invoked by Silverback")]
    public void HandleMessage(TMessage message) => _logger.LogDebug("Received message: {Message}", message);
}
