// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Silverback.Testing;

/// <content>
///     Declares the Kafka commit wait methods.
/// </content>
public partial interface IKafkaTestingHelper
{
    /// <summary>
    ///     Returns a <see cref="ValueTask" /> that completes when the offsets of all messages routed to the consumers
    ///     have been committed to the mocked Kafka broker.
    /// </summary>
    /// <remarks>
    ///     This method works with the mocked Kafka broker only and does not force offset commits.
    /// </remarks>
    /// <param name="endpointNames">
    ///     The names of the endpoints to wait for. If not specified, or if one of them is the name of a producer endpoint of the tested
    ///     broker whose topic is resolved dynamically per message, all endpoints are considered.
    /// </param>
    /// <returns>
    ///     A <see cref="ValueTask" /> that completes when all message offsets have been committed.
    /// </returns>
    /// <exception cref="TimeoutException">
    ///     The default timeout elapsed before all message offsets were committed.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     One of the <paramref name="endpointNames" /> doesn't match any endpoint.
    /// </exception>
    ValueTask WaitUntilAllMessagesAreCommittedAsync(params string[] endpointNames);

    /// <summary>
    ///     Returns a <see cref="ValueTask" /> that completes when the offsets of all messages routed to the consumers
    ///     have been committed to the mocked Kafka broker.
    /// </summary>
    /// <remarks>
    ///     This method works with the mocked Kafka broker only and does not force offset commits.
    /// </remarks>
    /// <param name="timeout">
    ///     The time to wait for the message offsets to be committed. The default is 30 seconds.
    /// </param>
    /// <param name="endpointNames">
    ///     The names of the endpoints to wait for. If not specified, or if one of them is the name of a producer endpoint of the tested
    ///     broker whose topic is resolved dynamically per message, all endpoints are considered.
    /// </param>
    /// <returns>
    ///     A <see cref="ValueTask" /> that completes when all message offsets have been committed.
    /// </returns>
    /// <exception cref="TimeoutException">
    ///     The timeout elapsed before all message offsets were committed.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     One of the <paramref name="endpointNames" /> doesn't match any endpoint.
    /// </exception>
    ValueTask WaitUntilAllMessagesAreCommittedAsync(TimeSpan? timeout, params string[] endpointNames);

    /// <summary>
    ///     Returns a <see cref="ValueTask" /> that completes when the offsets of all messages routed to the consumers
    ///     have been committed to the mocked Kafka broker.
    /// </summary>
    /// <remarks>
    ///     This method works with the mocked Kafka broker only and does not force offset commits.
    /// </remarks>
    /// <param name="throwTimeoutException">
    ///     A value specifying whether a <see cref="TimeoutException" /> has to be thrown when the offsets aren't committed before the
    ///     timeout elapses.
    /// </param>
    /// <param name="endpointNames">
    ///     The names of the endpoints to wait for. If not specified, or if one of them is the name of a producer endpoint of the tested
    ///     broker whose topic is resolved dynamically per message, all endpoints are considered.
    /// </param>
    /// <returns>
    ///     A <see cref="ValueTask" /> that completes when all message offsets have been committed.
    /// </returns>
    /// <exception cref="TimeoutException">
    ///     The <paramref name="throwTimeoutException" /> is <c>true</c> and the default timeout elapsed before all message offsets were
    ///     committed.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     One of the <paramref name="endpointNames" /> doesn't match any endpoint.
    /// </exception>
    ValueTask WaitUntilAllMessagesAreCommittedAsync(bool throwTimeoutException, params string[] endpointNames);

    /// <summary>
    ///     Returns a <see cref="ValueTask" /> that completes when the offsets of all messages routed to the consumers
    ///     have been committed to the mocked Kafka broker.
    /// </summary>
    /// <remarks>
    ///     This method works with the mocked Kafka broker only and does not force offset commits.
    /// </remarks>
    /// <param name="throwTimeoutException">
    ///     A value specifying whether a <see cref="TimeoutException" /> has to be thrown when the offsets aren't committed before the
    ///     timeout elapses.
    /// </param>
    /// <param name="timeout">
    ///     The time to wait for the message offsets to be committed. The default is 30 seconds.
    /// </param>
    /// <returns>
    ///     A <see cref="ValueTask" /> that completes when all message offsets have been committed.
    /// </returns>
    /// <exception cref="TimeoutException">
    ///     The <paramref name="throwTimeoutException" /> is <c>true</c> and the timeout elapsed before all message offsets were committed.
    /// </exception>
    ValueTask WaitUntilAllMessagesAreCommittedAsync(bool throwTimeoutException, TimeSpan? timeout = null);

    /// <summary>
    ///     Returns a <see cref="ValueTask" /> that completes when the offsets of all messages routed to the consumers
    ///     have been committed to the mocked Kafka broker.
    /// </summary>
    /// <remarks>
    ///     This method works with the mocked Kafka broker only and does not force offset commits.
    /// </remarks>
    /// <param name="throwTimeoutException">
    ///     A value specifying whether a <see cref="TimeoutException" /> has to be thrown when the offsets aren't committed before the
    ///     timeout elapses.
    /// </param>
    /// <param name="timeout">
    ///     The time to wait for the message offsets to be committed. The default is 30 seconds.
    /// </param>
    /// <param name="endpointNames">
    ///     The names of the endpoints to wait for. If not specified, or if one of them is the name of a producer endpoint of the tested
    ///     broker whose topic is resolved dynamically per message, all endpoints are considered.
    /// </param>
    /// <returns>
    ///     A <see cref="ValueTask" /> that completes when all message offsets have been committed.
    /// </returns>
    /// <exception cref="TimeoutException">
    ///     The <paramref name="throwTimeoutException" /> is <c>true</c> and the timeout elapsed before all message offsets were committed.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     One of the <paramref name="endpointNames" /> doesn't match any endpoint.
    /// </exception>
    ValueTask WaitUntilAllMessagesAreCommittedAsync(bool throwTimeoutException, TimeSpan? timeout, params string[] endpointNames);

    /// <summary>
    ///     Returns a <see cref="ValueTask" /> that completes when the offsets of all messages routed to the consumers
    ///     have been committed to the mocked Kafka broker.
    /// </summary>
    /// <remarks>
    ///     This method works with the mocked Kafka broker only and does not force offset commits.
    /// </remarks>
    /// <param name="cancellationToken">
    ///     A <see cref="CancellationToken" /> to observe while waiting for the task to complete.
    /// </param>
    /// <param name="endpointNames">
    ///     The names of the endpoints to wait for. If not specified, or if one of them is the name of a producer endpoint of the tested
    ///     broker whose topic is resolved dynamically per message, all endpoints are considered.
    /// </param>
    /// <returns>
    ///     A <see cref="ValueTask" /> that completes when all message offsets have been committed.
    /// </returns>
    /// <exception cref="TimeoutException">
    ///     The <paramref name="cancellationToken" /> was canceled before all message offsets were committed.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     One of the <paramref name="endpointNames" /> doesn't match any endpoint.
    /// </exception>
    ValueTask WaitUntilAllMessagesAreCommittedAsync(CancellationToken cancellationToken, params string[] endpointNames);

    /// <summary>
    ///     Returns a <see cref="ValueTask" /> that completes when the offsets of all messages routed to the consumers
    ///     have been committed to the mocked Kafka broker.
    /// </summary>
    /// <remarks>
    ///     This method works with the mocked Kafka broker only and does not force offset commits.
    /// </remarks>
    /// <param name="throwTimeoutException">
    ///     A value specifying whether a <see cref="TimeoutException" /> has to be thrown when the offsets
    ///     aren't committed before the <see cref="CancellationToken" /> is canceled.
    /// </param>
    /// <param name="cancellationToken">
    ///     A <see cref="CancellationToken" /> to observe while waiting for the task to complete.
    /// </param>
    /// <param name="endpointNames">
    ///     The names of the endpoints to wait for. If not specified, or if one of them is the name of a producer endpoint of the tested
    ///     broker whose topic is resolved dynamically per message, all endpoints are considered.
    /// </param>
    /// <returns>
    ///     A <see cref="ValueTask" /> that completes when all message offsets have been committed.
    /// </returns>
    /// <exception cref="TimeoutException">
    ///     The <paramref name="throwTimeoutException" /> is <c>true</c> and the <paramref name="cancellationToken" /> was canceled before
    ///     all message offsets were committed.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     One of the <paramref name="endpointNames" /> doesn't match any endpoint.
    /// </exception>
    ValueTask WaitUntilAllMessagesAreCommittedAsync(
        bool throwTimeoutException,
        CancellationToken cancellationToken,
        params string[] endpointNames);
}
