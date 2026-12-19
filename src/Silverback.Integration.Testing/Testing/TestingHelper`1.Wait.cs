// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Silverback.Messaging.Broker;
using Silverback.Util;

namespace Silverback.Testing;

/// <content>
///     Implements the <c>Wait</c> methods.
/// </content>
[SuppressMessage("Performance", "CA1848:Use the LoggerMessage delegates", Justification = "Used for testing only")]
public abstract partial class TestingHelper
{
    /// <summary>
    ///     The default timeout for testing helper waits.
    /// </summary>
    /// <remarks>
    ///     The timeouts elapse in real time, also when a fake <see cref="TimeProvider" /> is registered.
    /// </remarks>
    protected static readonly TimeSpan DefaultWaitTimeout = TimeSpan.FromSeconds(30);

    /// <inheritdoc cref="ITestingHelper.WaitUntilConnectedAsync(TimeSpan?)" />
    public ValueTask WaitUntilConnectedAsync(TimeSpan? timeout = null) =>
        WaitUntilConnectedAsync(true, timeout);

    /// <inheritdoc cref="ITestingHelper.WaitUntilConnectedAsync(bool,TimeSpan?)" />
    public async ValueTask WaitUntilConnectedAsync(bool throwTimeoutException, TimeSpan? timeout = null)
    {
        // Awaited before disposing the token source, whose disposal would otherwise stop the timeout
        using CancellationTokenSource cancellationTokenSource = new(timeout ?? DefaultWaitTimeout);
        await WaitUntilConnectedAsync(throwTimeoutException, cancellationTokenSource.Token).ConfigureAwait(false);
    }

    /// <inheritdoc cref="ITestingHelper.WaitUntilConnectedAsync(CancellationToken)" />
    public ValueTask WaitUntilConnectedAsync(CancellationToken cancellationToken) =>
        WaitUntilConnectedAsync(true, cancellationToken);

    /// <inheritdoc cref="ITestingHelper.WaitUntilConnectedAsync(bool,CancellationToken)" />
    public async ValueTask WaitUntilConnectedAsync(bool throwTimeoutException, CancellationToken cancellationToken)
    {
        if (_consumers == null || _consumers.Count == 0)
            return;

        try
        {
            while (_consumers.Any(consumer => consumer.StatusInfo.Status < ConsumerStatus.Connected))
            {
                cancellationToken.ThrowIfCancellationRequested();

                await Task.Delay(10, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException ex)
        {
            const string message = "Timeout elapsed before the consumers successfully established a connection";

            if (throwTimeoutException)
                throw new TimeoutException(message);

            _logger.LogWarning(ex, message);
        }
    }

    /// <inheritdoc cref="ITestingHelper.WaitUntilAllMessagesAreConsumedAsync(string[])" />
    public ValueTask WaitUntilAllMessagesAreConsumedAsync(params string[] endpointNames) =>
        WaitUntilAllMessagesAreConsumedAsync(true, null, endpointNames);

    /// <inheritdoc cref="ITestingHelper.WaitUntilAllMessagesAreConsumedAsync(TimeSpan?,string[])" />
    public ValueTask WaitUntilAllMessagesAreConsumedAsync(TimeSpan? timeout, params string[] endpointNames) =>
        WaitUntilAllMessagesAreConsumedAsync(true, timeout, endpointNames);

    /// <inheritdoc cref="ITestingHelper.WaitUntilAllMessagesAreConsumedAsync(bool,string[])" />
    public ValueTask WaitUntilAllMessagesAreConsumedAsync(bool throwTimeoutException, params string[] endpointNames) =>
        WaitUntilAllMessagesAreConsumedAsync(throwTimeoutException, null, endpointNames);

    /// <inheritdoc cref="ITestingHelper.WaitUntilAllMessagesAreConsumedAsync(bool,TimeSpan?)" />
    public async ValueTask WaitUntilAllMessagesAreConsumedAsync(bool throwTimeoutException, TimeSpan? timeout = null)
    {
        using CancellationTokenSource cancellationTokenSource = new(timeout ?? DefaultWaitTimeout);
        await WaitUntilAllMessagesAreConsumedAsync(throwTimeoutException, cancellationTokenSource.Token).ConfigureAwait(false);
    }

    /// <inheritdoc cref="ITestingHelper.WaitUntilAllMessagesAreConsumedAsync(bool,TimeSpan?,string[])" />
    public async ValueTask WaitUntilAllMessagesAreConsumedAsync(bool throwTimeoutException, TimeSpan? timeout, params string[] endpointNames)
    {
        using CancellationTokenSource cancellationTokenSource = new(timeout ?? DefaultWaitTimeout);
        await WaitUntilAllMessagesAreConsumedAsync(throwTimeoutException, cancellationTokenSource.Token, endpointNames).ConfigureAwait(false);
    }

    /// <inheritdoc cref="ITestingHelper.WaitUntilAllMessagesAreConsumedAsync(CancellationToken,string[])" />
    public ValueTask WaitUntilAllMessagesAreConsumedAsync(CancellationToken cancellationToken, params string[] endpointNames) =>
        WaitUntilAllMessagesAreConsumedAsync(true, cancellationToken, endpointNames);

    /// <inheritdoc cref="ITestingHelper.WaitUntilAllMessagesAreConsumedAsync(bool,CancellationToken,string[])" />
    public ValueTask WaitUntilAllMessagesAreConsumedAsync(
        bool throwTimeoutException,
        CancellationToken cancellationToken,
        params string[] endpointNames) =>
        WaitUntilAllMessagesCoreAsync(
            WaitUntilAllMessagesAreConsumedCoreAsync,
            "Timeout elapsed before all messages could be consumed and processed",
            throwTimeoutException,
            endpointNames,
            cancellationToken);

    /// <inheritdoc cref="ITestingHelper.WaitUntilOutboxIsEmptyAsync(TimeSpan?)" />
    public ValueTask WaitUntilOutboxIsEmptyAsync(TimeSpan? timeout = null) => Outbox.WaitUntilEmptyAsync(timeout ?? DefaultWaitTimeout);

    /// <inheritdoc cref="ITestingHelper.WaitUntilOutboxIsEmptyAsync(CancellationToken)" />
    public ValueTask WaitUntilOutboxIsEmptyAsync(CancellationToken cancellationToken) => Outbox.WaitUntilEmptyAsync(cancellationToken);

    /// <inheritdoc cref="ITestingHelper.IsOutboxEmptyAsync" />
    public ValueTask<bool> IsOutboxEmptyAsync() => _outboxHelper.IsEmptyIgnoringErrorsAsync(null);

    /// <summary>
    ///     Returns a <see cref="ValueTask" /> that completes when all messages routed to the consumers have been processed.
    /// </summary>
    /// <remarks>
    ///     This method works with the mocked brokers only.
    /// </remarks>
    /// <param name="endpointNames">
    ///     The names of the endpoints to wait for. If not specified, or if one of them is the name of a producer endpoint of the tested
    ///     broker whose topic is resolved dynamically per message, all endpoints are considered.
    /// </param>
    /// <param name="cancellationToken">
    ///     A <see cref="CancellationToken" /> to observe while waiting for the task to complete.
    /// </param>
    /// <returns>
    ///     A <see cref="ValueTask" /> that completes when all messages have been processed.
    /// </returns>
    /// <exception cref="InvalidOperationException">
    ///     One of the <paramref name="endpointNames" /> doesn't match any endpoint.
    /// </exception>
    protected abstract Task WaitUntilAllMessagesAreConsumedCoreAsync(IReadOnlyCollection<string> endpointNames, CancellationToken cancellationToken);

    /// <summary>
    ///     Waits for the outbox and the specified broker operation, repeating if consumers produce more outbox messages.
    /// </summary>
    /// <param name="waitAction">The broker operation to await.</param>
    /// <param name="timeoutMessage">The message to log or include in the exception when the wait is canceled.</param>
    /// <param name="throwTimeoutException">Whether to throw instead of logging when the wait is canceled.</param>
    /// <param name="endpointNames">The endpoint names to wait for, or an empty array to consider all endpoints.</param>
    /// <param name="cancellationToken">The cancellation token to observe.</param>
    /// <returns>A task that completes when the broker operation and the outbox have completed.</returns>
    /// <exception cref="TimeoutException">
    ///     The <paramref name="throwTimeoutException" /> is <c>true</c> and the <paramref name="cancellationToken" /> was canceled before
    ///     the broker operation and the outbox completed.
    /// </exception>
    protected async ValueTask WaitUntilAllMessagesCoreAsync(
        Func<IReadOnlyCollection<string>, CancellationToken, Task> waitAction,
        string timeoutMessage,
        bool throwTimeoutException,
        string[] endpointNames,
        CancellationToken cancellationToken)
    {
        Check.NotNull(waitAction);

        try
        {
            do
            {
                cancellationToken.ThrowIfCancellationRequested();
                await WaitUntilOutboxIsEmptyAsync(cancellationToken).ConfigureAwait(false);

                await waitAction(endpointNames ?? [], cancellationToken).ConfigureAwait(false);
            }
            while (!await IsOutboxEmptyAsync().ConfigureAwait(false));
        }
        catch (OperationCanceledException ex)
        {
            if (throwTimeoutException)
                throw new TimeoutException(timeoutMessage);

            _logger.LogWarning(ex, "{Message}", timeoutMessage);
        }
    }
}
