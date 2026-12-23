// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Concurrent;
using System.Linq;
using JetBrains.Annotations;
using Microsoft.Extensions.Logging;

namespace Silverback.Tests.Logging;

public class LoggerSubstitute : ILogger
{
    private readonly LoggerSubstituteFactory _factory;

    private readonly ConcurrentQueue<ReceivedCall> _receivedCalls = new();

    public LoggerSubstitute(ILoggerFactory factory)
    {
        _factory = (LoggerSubstituteFactory)factory;
    }

    public LogLevel MinLevel => _factory.MinLevel;

    [AssertionMethod]
    public void Received(
        LogLevel logLevel,
        Type? exceptionType,
        string? message = null,
        int? eventId = null,
        string? exceptionMessage = null,
        int? expectedCount = null)
    {
        int count = CountMatchingCalls(logLevel, exceptionType, message, eventId, exceptionMessage);

        if (expectedCount == null ? count > 0 : count == expectedCount)
            return;

        string receivedCallsDump = string.Join(
            ", ",
            _receivedCalls.Select(call =>
                $"\r\n* {call.LogLevel}, \"{call.Message}\", {call.Exception?.GetType().Name ?? "no exception"}, {call.EventId}"));
        string expectedCountDescription = expectedCount == null ? "any" : $"{expectedCount}";
        throw new LoggerSubstituteException(
            $"{count} matching calls received (expected: {expectedCountDescription}). Received calls: {receivedCallsDump}");
    }

    [AssertionMethod]
    public void DidNotReceive(
        LogLevel logLevel,
        Type? exceptionType,
        string? message = null,
        int? eventId = null,
        string? exceptionMessage = null)
    {
        if (CountMatchingCalls(logLevel, exceptionType, message, eventId, exceptionMessage) == 0)
            return;

        string receivedCallDump = $"{logLevel}, \"{message}\", {exceptionType?.Name ?? "no exception"}, {eventId}";
        throw new LoggerSubstituteException($"Received unexpected call: {receivedCallDump}");
    }

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        _receivedCalls.Enqueue(new ReceivedCall(logLevel, exception, formatter.Invoke(state, exception), eventId.Id));

    public bool IsEnabled(LogLevel logLevel) => logLevel >= _factory.MinLevel;

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    private int CountMatchingCalls(
        LogLevel logLevel,
        Type? exceptionType,
        string? message,
        int? eventId,
        string? exceptionMessage) =>
        _receivedCalls.Count(call =>
            call.LogLevel == logLevel &&
            call.Exception?.GetType() == exceptionType
            && (message == null || call.Message == message)
            && (eventId == null || call.EventId == eventId)
            && (exceptionMessage == null || call.Exception?.Message == exceptionMessage));

    private sealed class ReceivedCall
    {
        public ReceivedCall(LogLevel logLevel, Exception? exception, string message, int eventId)
        {
            LogLevel = logLevel;
            Exception = exception;
            Message = message;
            EventId = eventId;
        }

        public LogLevel LogLevel { get; }

        public Exception? Exception { get; }

        public int EventId { get; }

        public string Message { get; }
    }
}
