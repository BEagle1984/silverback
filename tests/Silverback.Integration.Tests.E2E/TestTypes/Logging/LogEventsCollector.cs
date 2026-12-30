// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Silverback.Diagnostics;

namespace Silverback.Tests.Integration.E2E.TestTypes.Logging;

public sealed partial class LogEventsCollector : ILoggerProvider, ILogger
{
    private readonly ConcurrentQueue<(EventId EventId, string Message, Exception? Exception)> _logEvents = new();

    private readonly Action<LogEventsCollector, string>? _onLogged;

    // The callback is invoked with this collector and each logged message, by the thread writing it and before the code that logged it goes
    // on: it can block that thread to force an interleaving
    public LogEventsCollector(Action<LogEventsCollector, string>? onLogged = null)
    {
        _onLogged = onLogged;
    }

    public bool Contains(EventId eventId, string text) =>
        _logEvents.Any(logEvent => logEvent.EventId == eventId && logEvent.Message.Contains(text, StringComparison.Ordinal));

    public int Count(EventId eventId, Func<Exception?, bool>? exceptionPredicate = null) =>
        _logEvents.Count(logEvent => logEvent.EventId == eventId && (exceptionPredicate == null || exceptionPredicate(logEvent.Exception)));

    // Whether a channel started stopping, because of a stop, a rollback or, with Kafka, a revocation: the trace is written after the
    // reading of the channel was canceled
    public bool ContainsChannelStopping() => CountChannelStoppings() > 0;

    public int CountChannelStoppings() =>
        _logEvents.Count(logEvent =>
            logEvent.EventId == IntegrationLogEvents.Tracing.EventId &&
            logEvent.Message.Contains("Stopping processing loop of channel", StringComparison.Ordinal));

    // How many times the channels went on to read the next message: the trace is written once the reader is done with the previous one
    public int CountChannelReadings() =>
        _logEvents.Count(logEvent =>
            logEvent.EventId == IntegrationLogEvents.Tracing.EventId &&
            logEvent.Message.Contains("Reading channel ", StringComparison.Ordinal));

    // Whether a stop is waiting for the consumer to stop: the trace is written after the reading of the channels was canceled
    public bool ContainsWaitingUntilConsumerStops() =>
        Contains(IntegrationLogEvents.Tracing.EventId, "Waiting until consumer stops...");

    // Whether the processing of a sequence (e.g. "BatchSequence batch-") was aborted, but not because of an error: the log is written
    // after the sequence was removed from its store and its processing was notified as completed
    public bool ContainsSequenceAborted(string sequenceTypeAndIdPrefix) =>
        Contains(IntegrationLogEvents.SequenceProcessingAborted.EventId, sequenceTypeAndIdPrefix);

    // Whether adding a message to a sequence of the specified type was canceled (e.g. refused because the timeout of the sequence elapsed):
    // the trace is written right after the cancellation, before waiting for the sequence to be processed
    public bool ContainsSequenceAddCanceled(string sequenceType) =>
        Contains(IntegrationLogEvents.Tracing.EventId, $"skipping add to {sequenceType} ");

    // Whether a sequence of the specified type started completing (e.g. because its max wait time elapsed): the trace is written right
    // before its streams are completed
    public bool ContainsSequenceCompleting(string sequenceType) =>
        Contains(IntegrationLogEvents.Tracing.EventId, $"Completing {sequenceType} ");

    // Whether the retry policy is waiting for its delay to elapse: the trace is written after the rollback, right before the delay starts
    public bool ContainsRetryDelayWaiting() =>
        Contains(IntegrationLogEvents.Tracing.EventId, "milliseconds before retrying to process the message(s)");

    // Whether the retry policy finished waiting for its delay, which elapsed or was interrupted (e.g. by a revocation)
    public bool ContainsRetryProcessing() =>
        Count(IntegrationLogEvents.RetryMessageProcessing.EventId) > 0;

    // Whether a fatal error was logged processing a consumed message (optionally only for the exceptions matching the predicate): the
    // exception reached the FatalExceptionLoggerConsumerBehavior, which disconnects the client
    public bool ContainsProcessingFatalError(Func<Exception?, bool>? exceptionPredicate = null) =>
        _logEvents.Any(logEvent =>
            logEvent.EventId == IntegrationLogEvents.ProcessingConsumedMessageFatalError.EventId &&
            (exceptionPredicate == null || exceptionPredicate(logEvent.Exception)));

    // The offsets stored by the Kafka consumers to be committed (the next offset to be consumed), in the order they were stored: the trace
    // is written right before the offset is stored
    public IReadOnlyList<long> GetStoredKafkaOffsets() =>
    [
        .. _logEvents
            .Where(logEvent => logEvent.EventId == IntegrationLogEvents.Tracing.EventId)
            .Select(logEvent => StoredOffsetRegex().Match(logEvent.Message))
            .Where(match => match.Success)
            .Select(match => long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture))
    ];

    public ILogger CreateLogger(string categoryName) => this;

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull =>
        null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        string message = formatter(state, exception);
        _logEvents.Enqueue((eventId, message, exception));
        _onLogged?.Invoke(this, message);
    }

    public void Dispose()
    {
        // Nothing to dispose
    }

    [GeneratedRegex(@"^Storing offset .+@(\d+) \|", RegexOptions.CultureInvariant)]
    private static partial Regex StoredOffsetRegex();
}
