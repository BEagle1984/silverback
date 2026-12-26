// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Silverback.Messaging.Subscribers;

namespace Silverback.Messaging.Publishing;

/// <summary>
///     Publishes messages via the message bus, forwarding them to the subscribers.
/// </summary>
/// <remarks>
///     When a message is routed to a message broker endpoint, the exceptions thrown while producing it (see <c>IProducer</c> in
///     Silverback.Integration) propagate to the caller as well.
/// </remarks>
public interface IPublisher
{
    /// <summary>
    ///     Gets the <see cref="ISilverbackContext" /> in the current scope.
    /// </summary>
    ISilverbackContext Context { get; }

    /// <summary>
    ///     Publishes the specified message to its subscribers via the message bus and the method will not complete until all subscribers have
    ///     processed it (unless using Silverback.Integration to produce and consume the message through a message broker).
    /// </summary>
    /// <param name="message">
    ///     The message to be published.
    /// </param>
    /// <param name="throwIfUnhandled">
    ///     A boolean value indicating whether an exception must be thrown if no subscriber is handling the
    ///     message.
    /// </param>
    /// <exception cref="UnhandledMessageException">
    ///     <paramref name="throwIfUnhandled" /> is <c>true</c> and no subscriber handled the message.
    /// </exception>
    /// <exception cref="SubscribedMethodInvocationException">
    ///     A subscribed method has an invalid signature, for example no argument resolver can be found for one of its parameters.
    /// </exception>
    /// <exception cref="NotSupportedException">
    ///     A subscriber returned an <see cref="IAsyncEnumerable{T}" /> of a message type that is a struct.
    /// </exception>
    void Publish(object message, bool throwIfUnhandled = false);

    /// <summary>
    ///     Publishes the specified message to its subscribers via the message bus and the method will not complete until all subscribers have
    ///     processed it (unless using Silverback.Integration to produce and consume the message through a message broker).
    /// </summary>
    /// <typeparam name="TResult">
    ///     The type of the result that is expected to be returned by the subscribers.
    /// </typeparam>
    /// <param name="message">
    ///     The message to be published.
    /// </param>
    /// <param name="throwIfUnhandled">
    ///     A boolean value indicating whether an exception must be thrown if no subscriber is handling the
    ///     message.
    /// </param>
    /// <returns>
    ///     A collection of <typeparamref name="TResult" />, since multiple subscribers could handle the message
    ///     and return a value.
    /// </returns>
    /// <exception cref="UnhandledMessageException">
    ///     <paramref name="throwIfUnhandled" /> is <c>true</c> and no subscriber handled the message.
    /// </exception>
    /// <exception cref="SubscribedMethodInvocationException">
    ///     A subscribed method has an invalid signature, for example no argument resolver can be found for one of its parameters.
    /// </exception>
    /// <exception cref="NotSupportedException">
    ///     A subscriber returned an <see cref="IAsyncEnumerable{T}" /> of a message type that is a struct.
    /// </exception>
    IReadOnlyCollection<TResult> Publish<TResult>(object message, bool throwIfUnhandled = false);

    /// <summary>
    ///     Publishes the specified message to its subscribers via the message bus and the <see cref="Task" /> will not complete until all
    ///     subscribers have processed it (unless using Silverback.Integration to produce and consume the message through a message broker).
    /// </summary>
    /// <param name="message">
    ///     The message to be published.
    /// </param>
    /// <param name="cancellationToken">
    ///     The <see cref="CancellationToken" /> that can be used to cancel the operation.
    /// </param>
    /// <returns>
    ///     A <see cref="Task" /> representing the asynchronous operation.
    /// </returns>
    /// <exception cref="SubscribedMethodInvocationException">
    ///     A subscribed method has an invalid signature, for example no argument resolver can be found for one of its parameters.
    /// </exception>
    /// <exception cref="NotSupportedException">
    ///     A subscriber returned an <see cref="IAsyncEnumerable{T}" /> of a message type that is a struct.
    /// </exception>
    Task PublishAsync(object message, CancellationToken cancellationToken = default);

    /// <summary>
    ///     Publishes the specified message to its subscribers via the message bus and the <see cref="Task" /> will not complete until all
    ///     subscribers have processed it (unless using Silverback.Integration to produce and consume the message through a message broker).
    /// </summary>
    /// <param name="message">
    ///     The message to be published.
    /// </param>
    /// <param name="throwIfUnhandled">
    ///     A boolean value indicating whether an exception must be thrown if no subscriber is handling the
    ///     message.
    /// </param>
    /// <param name="cancellationToken">
    ///     The <see cref="CancellationToken" /> that can be used to cancel the operation.
    /// </param>
    /// <returns>
    ///     A <see cref="Task" /> representing the asynchronous operation.
    /// </returns>
    /// <exception cref="UnhandledMessageException">
    ///     <paramref name="throwIfUnhandled" /> is <c>true</c> and no subscriber handled the message.
    /// </exception>
    /// <exception cref="SubscribedMethodInvocationException">
    ///     A subscribed method has an invalid signature, for example no argument resolver can be found for one of its parameters.
    /// </exception>
    /// <exception cref="NotSupportedException">
    ///     A subscriber returned an <see cref="IAsyncEnumerable{T}" /> of a message type that is a struct.
    /// </exception>
    Task PublishAsync(object message, bool throwIfUnhandled, CancellationToken cancellationToken = default);

    /// <summary>
    ///     Publishes the specified message to its subscribers via the message bus and the <see cref="Task" /> will not complete until all
    ///     subscribers have processed it (unless using Silverback.Integration to produce and consume the message through a message broker).
    /// </summary>
    /// <typeparam name="TResult">
    ///     The type of the result that is expected to be returned by the subscribers.
    /// </typeparam>
    /// <param name="message">
    ///     The message to be published.
    /// </param>
    /// <param name="cancellationToken">
    ///     The <see cref="CancellationToken" /> that can be used to cancel the operation.
    /// </param>
    /// <returns>
    ///     A <see cref="Task{TResult}" /> representing the asynchronous operation. The task result contains a
    ///     collection of <typeparamref name="TResult" />, since multiple subscribers could handle the message
    ///     and return a value.
    /// </returns>
    /// <exception cref="SubscribedMethodInvocationException">
    ///     A subscribed method has an invalid signature, for example no argument resolver can be found for one of its parameters.
    /// </exception>
    /// <exception cref="NotSupportedException">
    ///     A subscriber returned an <see cref="IAsyncEnumerable{T}" /> of a message type that is a struct.
    /// </exception>
    Task<IReadOnlyCollection<TResult>> PublishAsync<TResult>(object message, CancellationToken cancellationToken = default);

    /// <summary>
    ///     Publishes the specified message to its subscribers via the message bus and the <see cref="Task" /> will not complete until all
    ///     subscribers have processed it (unless using Silverback.Integration to produce and consume the message through a message broker).
    /// </summary>
    /// <typeparam name="TResult">
    ///     The type of the result that is expected to be returned by the subscribers.
    /// </typeparam>
    /// <param name="message">
    ///     The message to be published.
    /// </param>
    /// <param name="throwIfUnhandled">
    ///     A boolean value indicating whether an exception must be thrown if no subscriber is handling the
    ///     message.
    /// </param>
    /// <param name="cancellationToken">
    ///     The <see cref="CancellationToken" /> that can be used to cancel the operation.
    /// </param>
    /// <returns>
    ///     A <see cref="Task{TResult}" /> representing the asynchronous operation. The task result contains a
    ///     collection of <typeparamref name="TResult" />, since multiple subscribers could handle the message
    ///     and return a value.
    /// </returns>
    /// <exception cref="UnhandledMessageException">
    ///     <paramref name="throwIfUnhandled" /> is <c>true</c> and no subscriber handled the message.
    /// </exception>
    /// <exception cref="SubscribedMethodInvocationException">
    ///     A subscribed method has an invalid signature, for example no argument resolver can be found for one of its parameters.
    /// </exception>
    /// <exception cref="NotSupportedException">
    ///     A subscriber returned an <see cref="IAsyncEnumerable{T}" /> of a message type that is a struct.
    /// </exception>
    Task<IReadOnlyCollection<TResult>> PublishAsync<TResult>(object message, bool throwIfUnhandled, CancellationToken cancellationToken = default);
}
