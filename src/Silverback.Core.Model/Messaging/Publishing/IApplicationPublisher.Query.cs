// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Subscribers;

namespace Silverback.Messaging.Publishing;

/// <content>
///     Defines the <c>ExecuteQuery</c>/<c>ExecuteQueryAsync</c> methods.
/// </content>
public partial interface IApplicationPublisher
{
    /// <summary>
    ///     Executes the specified query forwarding it to its subscribers via the message bus and the
    ///     method will not complete until all subscribers have processed it (unless using Silverback.Integration to produce and consume
    ///     the message through a message broker).
    /// </summary>
    /// <typeparam name="TResult">
    ///     The type of the result that is expected to be returned by the subscribers.
    /// </typeparam>
    /// <param name="queryMessage">
    ///     The query to be executed.
    /// </param>
    /// <param name="throwIfUnhandled">
    ///     A boolean value indicating whether an exception must be thrown if no subscriber is handling the message.
    /// </param>
    /// <returns>
    ///     The query result.
    /// </returns>
    /// <exception cref="UnhandledMessageException">
    ///     <paramref name="throwIfUnhandled" /> is <c>true</c> and no subscriber handled the query.
    /// </exception>
    /// <exception cref="SubscribedMethodInvocationException">
    ///     A subscribed method has an invalid signature, for example no argument resolver can be found for one of its parameters.
    /// </exception>
    /// <exception cref="NotSupportedException">
    ///     A subscriber returned an <see cref="IAsyncEnumerable{T}" /> of a message type that is a struct.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     The query wasn't handled by exactly one subscriber returning a result.
    /// </exception>
    TResult ExecuteQuery<TResult>(IQuery<TResult> queryMessage, bool throwIfUnhandled = true);

    /// <summary>
    ///     Executes the specified query forwarding it to its subscribers via the message bus and the
    ///     method will not complete until all subscribers have processed it (unless using Silverback.Integration to produce and consume
    ///     the message through a message broker).
    /// </summary>
    /// <typeparam name="TResult">
    ///     The type of the result that is expected to be returned by the subscribers.
    /// </typeparam>
    /// <param name="queryMessage">
    ///     The query to be executed.
    /// </param>
    /// <param name="cancellationToken">
    ///     The <see cref="CancellationToken" /> that can be used to cancel the operation.
    /// </param>
    /// <returns>
    ///     A <see cref="ValueTask" /> representing the asynchronous operation. The ValueTask result contains the
    ///     query result.
    /// </returns>
    /// <exception cref="UnhandledMessageException">
    ///     No subscriber handled the query.
    /// </exception>
    /// <exception cref="SubscribedMethodInvocationException">
    ///     A subscribed method has an invalid signature, for example no argument resolver can be found for one of its parameters.
    /// </exception>
    /// <exception cref="NotSupportedException">
    ///     A subscriber returned an <see cref="IAsyncEnumerable{T}" /> of a message type that is a struct.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     The query wasn't handled by exactly one subscriber returning a result.
    /// </exception>
    ValueTask<TResult> ExecuteQueryAsync<TResult>(IQuery<TResult> queryMessage, CancellationToken cancellationToken = default);

    /// <summary>
    ///     Executes the specified query forwarding it to its subscribers via the message bus and the
    ///     method will not complete until all subscribers have processed it (unless using Silverback.Integration to produce and consume
    ///     the message through a message broker).
    /// </summary>
    /// <typeparam name="TResult">
    ///     The type of the result that is expected to be returned by the subscribers.
    /// </typeparam>
    /// <param name="queryMessage">
    ///     The query to be executed.
    /// </param>
    /// <param name="throwIfUnhandled">
    ///     A boolean value indicating whether an exception must be thrown if no subscriber is handling the message.
    /// </param>
    /// <param name="cancellationToken">
    ///     The <see cref="CancellationToken" /> that can be used to cancel the operation.
    /// </param>
    /// <returns>
    ///     A <see cref="ValueTask{TResult}" /> representing the asynchronous operation. The ValueTask result contains the
    ///     query result.
    /// </returns>
    /// <exception cref="UnhandledMessageException">
    ///     <paramref name="throwIfUnhandled" /> is <c>true</c> and no subscriber handled the query.
    /// </exception>
    /// <exception cref="SubscribedMethodInvocationException">
    ///     A subscribed method has an invalid signature, for example no argument resolver can be found for one of its parameters.
    /// </exception>
    /// <exception cref="NotSupportedException">
    ///     A subscriber returned an <see cref="IAsyncEnumerable{T}" /> of a message type that is a struct.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     The query wasn't handled by exactly one subscriber returning a result.
    /// </exception>
    ValueTask<TResult> ExecuteQueryAsync<TResult>(
        IQuery<TResult> queryMessage,
        bool throwIfUnhandled,
        CancellationToken cancellationToken = default);
}
