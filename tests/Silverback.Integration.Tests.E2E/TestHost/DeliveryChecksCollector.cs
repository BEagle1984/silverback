// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using Microsoft.Extensions.Logging;
using Silverback.Diagnostics;

namespace Silverback.Tests.Integration.E2E.TestHost;

/// <summary>
///     Collects the failures of the internal checks of the consumers, which compare the outcomes tracked for the consumed messages with the
///     committed offsets and the sent acknowledgments.
/// </summary>
public sealed class DeliveryChecksCollector : ILoggerProvider, ILogger
{
    private readonly ConcurrentQueue<string> _failures = new();

    public IReadOnlyCollection<string> Failures => _failures;

    public ILogger CreateLogger(string categoryName) => this;

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull =>
        null;

    public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        if (eventId == IntegrationLogEvents.DeliveryCheckFailed.EventId)
            _failures.Enqueue(formatter(state, exception));
    }

    public void Dispose()
    {
        // Nothing to dispose
    }
}
