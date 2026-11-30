// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Silverback.Testing;

/// <content>
///     Declares the <c>Wait</c> methods.
/// </content>
public partial interface ITestingHelper
{
    /// <summary>
    ///     Returns a <see cref="ValueTask" /> that completes when all consumers are connected and ready.
    /// </summary>
    /// <param name="timeout">
    ///     The time to wait for the consumers to connect. The default is 30 seconds.
    /// </param>
    /// <returns>
    ///     A <see cref="ValueTask" /> that completes when all consumers are successfully connected and ready.
    /// </returns>
    /// <exception cref="TimeoutException">
    ///     The timeout elapsed before all consumers were connected.
    /// </exception>
    ValueTask WaitUntilConnectedAsync(TimeSpan? timeout = null);

    /// <summary>
    ///     Returns a <see cref="ValueTask" /> that completes when all consumers are connected and ready.
    /// </summary>
    /// <param name="throwTimeoutException">
    ///     A value specifying whether a <see cref="TimeoutException" /> has to be thrown when the connection isn't established before the
    ///     timeout elapses.
    /// </param>
    /// <param name="timeout">
    ///     The time to wait for the consumers to connect. The default is 30 seconds.
    /// </param>
    /// <returns>
    ///     A <see cref="ValueTask" /> that completes when all consumers are successfully connected and ready.
    /// </returns>
    /// <exception cref="TimeoutException">
    ///     The <paramref name="throwTimeoutException" /> is <c>true</c> and the timeout elapsed before all consumers were connected.
    /// </exception>
    ValueTask WaitUntilConnectedAsync(bool throwTimeoutException, TimeSpan? timeout = null);

    /// <summary>
    ///     Returns a <see cref="ValueTask" /> that completes when all consumers are connected and ready.
    /// </summary>
    /// <param name="cancellationToken">
    ///     A <see cref="CancellationToken" /> to observe while waiting for the task to complete.
    /// </param>
    /// <returns>
    ///     A <see cref="ValueTask" /> that completes when all consumers are successfully connected and ready.
    /// </returns>
    /// <exception cref="TimeoutException">
    ///     The <paramref name="cancellationToken" /> was canceled before all consumers were connected.
    /// </exception>
    ValueTask WaitUntilConnectedAsync(CancellationToken cancellationToken);

    /// <summary>
    ///     Returns a <see cref="ValueTask" /> that completes when all consumers are connected and ready.
    /// </summary>
    /// <param name="throwTimeoutException">
    ///     A value specifying whether a <see cref="TimeoutException" /> has to be thrown when the connection isn't established before the
    ///     <see cref="CancellationToken" /> is canceled.
    /// </param>
    /// <param name="cancellationToken">
    ///     A <see cref="CancellationToken" /> to observe while waiting for the task to complete.
    /// </param>
    /// <returns>
    ///     A <see cref="Task" /> that completes when all consumers are successfully connected and ready.
    /// </returns>
    /// <exception cref="TimeoutException">
    ///     The <paramref name="throwTimeoutException" /> is <c>true</c> and the <paramref name="cancellationToken" /> was canceled before
    ///     all consumers were connected.
    /// </exception>
    ValueTask WaitUntilConnectedAsync(bool throwTimeoutException, CancellationToken cancellationToken);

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
    /// <returns>
    ///     A <see cref="ValueTask" /> that completes when all messages have been processed.
    /// </returns>
    /// <exception cref="TimeoutException">
    ///     The default timeout elapsed before all messages were consumed and processed.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     One of the <paramref name="endpointNames" /> doesn't match any endpoint.
    /// </exception>
    ValueTask WaitUntilAllMessagesAreConsumedAsync(params string[] endpointNames);

    /// <summary>
    ///     Returns a <see cref="ValueTask" /> that completes when all messages routed to the consumers have been processed.
    /// </summary>
    /// <remarks>
    ///     This method works with the mocked brokers only.
    /// </remarks>
    /// <param name="timeout">
    ///     The time to wait for the messages to be consumed and processed. The default is 30 seconds.
    /// </param>
    /// <param name="endpointNames">
    ///     The names of the endpoints to wait for. If not specified, or if one of them is the name of a producer endpoint of the tested
    ///     broker whose topic is resolved dynamically per message, all endpoints are considered.
    /// </param>
    /// <returns>
    ///     A <see cref="ValueTask" /> that completes when all messages have been processed.
    /// </returns>
    /// <exception cref="TimeoutException">
    ///     The timeout elapsed before all messages were consumed and processed.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     One of the <paramref name="endpointNames" /> doesn't match any endpoint.
    /// </exception>
    ValueTask WaitUntilAllMessagesAreConsumedAsync(TimeSpan? timeout, params string[] endpointNames);

    /// <summary>
    ///     Returns a <see cref="ValueTask" /> that completes when all messages routed to the consumers have been processed.
    /// </summary>
    /// <remarks>
    ///     This method works with the mocked brokers only.
    /// </remarks>
    /// <param name="throwTimeoutException">
    ///     A value specifying whether a <see cref="TimeoutException" /> has to be thrown when the messages aren't consumed before the
    ///     timeout elapses.
    /// </param>
    /// <param name="endpointNames">
    ///     The names of the endpoints to wait for. If not specified, or if one of them is the name of a producer endpoint of the tested
    ///     broker whose topic is resolved dynamically per message, all endpoints are considered.
    /// </param>
    /// <returns>
    ///     A <see cref="ValueTask" /> that completes when all messages have been processed.
    /// </returns>
    /// <exception cref="TimeoutException">
    ///     The <paramref name="throwTimeoutException" /> is <c>true</c> and the default timeout elapsed before all messages were consumed
    ///     and processed.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     One of the <paramref name="endpointNames" /> doesn't match any endpoint.
    /// </exception>
    ValueTask WaitUntilAllMessagesAreConsumedAsync(bool throwTimeoutException, params string[] endpointNames);

    /// <summary>
    ///     Returns a <see cref="ValueTask" /> that completes when all messages routed to the consumers have been processed.
    /// </summary>
    /// <remarks>
    ///     This method works with the mocked brokers only.
    /// </remarks>
    /// <param name="throwTimeoutException">
    ///     A value specifying whether a <see cref="TimeoutException" /> has to be thrown when the messages aren't consumed before the
    ///     timeout elapses.
    /// </param>
    /// <param name="timeout">
    ///     The time to wait for the messages to be consumed and processed. The default is 30 seconds.
    /// </param>
    /// <returns>
    ///     A <see cref="ValueTask" /> that completes when all messages have been processed.
    /// </returns>
    /// <exception cref="TimeoutException">
    ///     The <paramref name="throwTimeoutException" /> is <c>true</c> and the timeout elapsed before all messages were consumed and
    ///     processed.
    /// </exception>
    ValueTask WaitUntilAllMessagesAreConsumedAsync(bool throwTimeoutException, TimeSpan? timeout = null);

    /// <summary>
    ///     Returns a <see cref="ValueTask" /> that completes when all messages routed to the consumers have been processed.
    /// </summary>
    /// <remarks>
    ///     This method works with the mocked brokers only.
    /// </remarks>
    /// <param name="throwTimeoutException">
    ///     A value specifying whether a <see cref="TimeoutException" /> has to be thrown when the messages aren't consumed before the
    ///     timeout elapses.
    /// </param>
    /// <param name="timeout">
    ///     The time to wait for the messages to be consumed and processed. The default is 30 seconds.
    /// </param>
    /// <param name="endpointNames">
    ///     The names of the endpoints to wait for. If not specified, or if one of them is the name of a producer endpoint of the tested
    ///     broker whose topic is resolved dynamically per message, all endpoints are considered.
    /// </param>
    /// <returns>
    ///     A <see cref="ValueTask" /> that completes when all messages have been processed.
    /// </returns>
    /// <exception cref="TimeoutException">
    ///     The <paramref name="throwTimeoutException" /> is <c>true</c> and the timeout elapsed before all messages were consumed and
    ///     processed.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     One of the <paramref name="endpointNames" /> doesn't match any endpoint.
    /// </exception>
    ValueTask WaitUntilAllMessagesAreConsumedAsync(bool throwTimeoutException, TimeSpan? timeout, params string[] endpointNames);

    /// <summary>
    ///     Returns a <see cref="ValueTask" /> that completes when all messages routed to the consumers have been processed.
    /// </summary>
    /// <remarks>
    ///     This method works with the mocked brokers only.
    /// </remarks>
    /// <param name="cancellationToken">
    ///     A <see cref="CancellationToken" /> to observe while waiting for the task to complete.
    /// </param>
    /// <param name="endpointNames">
    ///     The names of the endpoints to wait for. If not specified, or if one of them is the name of a producer endpoint of the tested
    ///     broker whose topic is resolved dynamically per message, all endpoints are considered.
    /// </param>
    /// <returns>
    ///     A <see cref="ValueTask" /> that completes when all messages have been processed.
    /// </returns>
    /// <exception cref="TimeoutException">
    ///     The <paramref name="cancellationToken" /> was canceled before all messages were consumed and processed.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     One of the <paramref name="endpointNames" /> doesn't match any endpoint.
    /// </exception>
    ValueTask WaitUntilAllMessagesAreConsumedAsync(CancellationToken cancellationToken, params string[] endpointNames);

    /// <summary>
    ///     Returns a <see cref="ValueTask" /> that completes when all messages routed to the consumers have been processed.
    /// </summary>
    /// <remarks>
    ///     This method works with the mocked brokers only.
    /// </remarks>
    /// <param name="throwTimeoutException">
    ///     A value specifying whether a <see cref="TimeoutException" /> has to be thrown when the messages
    ///     aren't consumed before the <see cref="CancellationToken" /> is canceled.
    /// </param>
    /// <param name="cancellationToken">
    ///     A <see cref="CancellationToken" /> to observe while waiting for the task to complete.
    /// </param>
    /// <param name="endpointNames">
    ///     The names of the endpoints to wait for. If not specified, or if one of them is the name of a producer endpoint of the tested
    ///     broker whose topic is resolved dynamically per message, all endpoints are considered.
    /// </param>
    /// <returns>
    ///     A <see cref="ValueTask" /> that completes when all messages have been processed.
    /// </returns>
    /// <exception cref="TimeoutException">
    ///     The <paramref name="throwTimeoutException" /> is <c>true</c> and the <paramref name="cancellationToken" /> was canceled before
    ///     all messages were consumed and processed.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     One of the <paramref name="endpointNames" /> doesn't match any endpoint.
    /// </exception>
    ValueTask WaitUntilAllMessagesAreConsumedAsync(
        bool throwTimeoutException,
        CancellationToken cancellationToken,
        params string[] endpointNames);

    /// <summary>
    ///     Returns a <see cref="ValueTask" /> that completes when all messages stored in the outbox have been produced.
    /// </summary>
    /// <param name="timeout">
    ///     The time to wait for the messages to be consumed and processed. The default is 30 seconds.
    /// </param>
    /// <returns>
    ///     A <see cref="ValueTask" /> that completes when the outbox is empty.
    /// </returns>
    /// <remarks>
    ///     Only the outboxes actively drained by a registered and not paused outbox worker are considered (see
    ///     <see cref="IOutboxTestingHelper" />).
    /// </remarks>
    /// <exception cref="TimeoutException">
    ///     The timeout elapsed before the outbox was emptied.
    /// </exception>
    ValueTask WaitUntilOutboxIsEmptyAsync(TimeSpan? timeout = null);

    /// <summary>
    ///     Returns a <see cref="ValueTask" /> that completes when all messages stored in the outbox have been produced.
    /// </summary>
    /// <param name="cancellationToken">
    ///     A <see cref="CancellationToken" /> to observe while waiting for the task to complete.
    /// </param>
    /// <returns>
    ///     A <see cref="ValueTask" /> that completes when the outbox is empty.
    /// </returns>
    /// <remarks>
    ///     Only the outboxes actively drained by a registered and not paused outbox worker are considered (see
    ///     <see cref="IOutboxTestingHelper" />).
    /// </remarks>
    /// <exception cref="OperationCanceledException">
    ///     The <paramref name="cancellationToken" /> was canceled before the outbox was emptied.
    /// </exception>
    ValueTask WaitUntilOutboxIsEmptyAsync(CancellationToken cancellationToken);

    /// <summary>
    ///     Checks whether the outbox (table) is empty.
    /// </summary>
    /// <returns>
    ///     A <see cref="ValueTask{TResult}" /> representing the asynchronous operation. The task result contains
    ///     <c>true</c> if the outbox is empty, otherwise <c>false</c>.
    /// </returns>
    /// <remarks>
    ///     Only the outboxes actively drained by a registered and not paused outbox worker are considered (see
    ///     <see cref="IOutboxTestingHelper" />).
    /// </remarks>
    ValueTask<bool> IsOutboxEmptyAsync();
}
