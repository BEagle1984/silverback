// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Subscribers;
using Silverback.Util;

namespace Silverback.Messaging.Publishing;

/// <summary>
///     Adds the <see cref="ExecuteCommand" /> and <see cref="ExecuteCommandAsync(IPublisher,ICommand,CancellationToken)" /> methods to the <see cref="IPublisher" /> interface.
/// </summary>
public static class CommandPublisherExtensions
{
    /// <summary>
    ///     Executes the specified command forwarding it to its subscribers via the message bus and the
    ///     method will not complete until all subscribers have processed it (unless using Silverback.Integration to produce and consume
    ///     the message through a message broker).
    /// </summary>
    /// <param name="publisher">
    ///     The <see cref="IPublisher" />.
    /// </param>
    /// <param name="commandMessage">
    ///     The command to be executed.
    /// </param>
    /// <param name="throwIfUnhandled">
    ///     A boolean value indicating whether an exception must be thrown if no subscriber is handling the message.
    /// </param>
    /// <exception cref="UnhandledMessageException">
    ///     <paramref name="throwIfUnhandled" /> is <c>true</c> and no subscriber handled the command.
    /// </exception>
    /// <exception cref="SubscribedMethodInvocationException">
    ///     A subscribed method has an invalid signature, for example no argument resolver can be found for one of its parameters.
    /// </exception>
    /// <exception cref="NotSupportedException">
    ///     A subscriber returned an <see cref="IAsyncEnumerable{T}" /> of a message type that is a struct.
    /// </exception>
    public static void ExecuteCommand(this IPublisher publisher, ICommand commandMessage, bool throwIfUnhandled = true) =>
        Check.NotNull(publisher).Publish(commandMessage, throwIfUnhandled);

    /// <summary>
    ///     Executes the specified command forwarding it to its subscribers via the message bus and the
    ///     method will not complete until all subscribers have processed it (unless using Silverback.Integration to produce and consume
    ///     the message through a message broker).
    /// </summary>
    /// <typeparam name="TResult">
    ///     The type of the result that is expected to be returned by the subscribers.
    /// </typeparam>
    /// <param name="publisher">
    ///     The <see cref="IPublisher" />.
    /// </param>
    /// <param name="commandMessage">
    ///     The command to be executed.
    /// </param>
    /// <param name="throwIfUnhandled">
    ///     A boolean value indicating whether an exception must be thrown if no subscriber is handling the message.
    /// </param>
    /// <returns>
    ///     The command result.
    /// </returns>
    /// <exception cref="UnhandledMessageException">
    ///     <paramref name="throwIfUnhandled" /> is <c>true</c> and no subscriber handled the command.
    /// </exception>
    /// <exception cref="SubscribedMethodInvocationException">
    ///     A subscribed method has an invalid signature, for example no argument resolver can be found for one of its parameters.
    /// </exception>
    /// <exception cref="NotSupportedException">
    ///     A subscriber returned an <see cref="IAsyncEnumerable{T}" /> of a message type that is a struct.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     The command wasn't handled by exactly one subscriber returning a result.
    /// </exception>
    public static TResult ExecuteCommand<TResult>(this IPublisher publisher, ICommand<TResult> commandMessage, bool throwIfUnhandled = true) =>
        Check.NotNull(publisher).Publish<TResult>(commandMessage, throwIfUnhandled).Single();

    /// <summary>
    ///     Executes the specified command forwarding it to its subscribers via the message bus and the
    ///     method will not complete until all subscribers have processed it (unless using Silverback.Integration to produce and consume
    ///     the message through a message broker).
    /// </summary>
    /// <param name="publisher">
    ///     The <see cref="IPublisher" />.
    /// </param>
    /// <param name="commandMessage">
    ///     The command to be executed.
    /// </param>
    /// <param name="cancellationToken">
    ///     The <see cref="CancellationToken" /> that can be used to cancel the operation.
    /// </param>
    /// <returns>
    ///     A <see cref="Task" /> representing the asynchronous operation.
    /// </returns>
    /// <exception cref="UnhandledMessageException">
    ///     No subscriber handled the command.
    /// </exception>
    /// <exception cref="SubscribedMethodInvocationException">
    ///     A subscribed method has an invalid signature, for example no argument resolver can be found for one of its parameters.
    /// </exception>
    /// <exception cref="NotSupportedException">
    ///     A subscriber returned an <see cref="IAsyncEnumerable{T}" /> of a message type that is a struct.
    /// </exception>
    public static Task ExecuteCommandAsync(
        this IPublisher publisher,
        ICommand commandMessage,
        CancellationToken cancellationToken = default) =>
        Check.NotNull(publisher).PublishAsync(commandMessage, true, cancellationToken);

    /// <summary>
    ///     Executes the specified command forwarding it to its subscribers via the message bus and the
    ///     method will not complete until all subscribers have processed it (unless using Silverback.Integration to produce and consume
    ///     the message through a message broker).
    /// </summary>
    /// <param name="publisher">
    ///     The <see cref="IPublisher" />.
    /// </param>
    /// <param name="commandMessage">
    ///     The command to be executed.
    /// </param>
    /// <param name="throwIfUnhandled">
    ///     A boolean value indicating whether an exception must be thrown if no subscriber is handling the message.
    /// </param>
    /// <param name="cancellationToken">
    ///     The <see cref="CancellationToken" /> that can be used to cancel the operation.
    /// </param>
    /// <returns>
    ///     A <see cref="Task" /> representing the asynchronous operation.
    /// </returns>
    /// <exception cref="UnhandledMessageException">
    ///     <paramref name="throwIfUnhandled" /> is <c>true</c> and no subscriber handled the command.
    /// </exception>
    /// <exception cref="SubscribedMethodInvocationException">
    ///     A subscribed method has an invalid signature, for example no argument resolver can be found for one of its parameters.
    /// </exception>
    /// <exception cref="NotSupportedException">
    ///     A subscriber returned an <see cref="IAsyncEnumerable{T}" /> of a message type that is a struct.
    /// </exception>
    public static Task ExecuteCommandAsync(
        this IPublisher publisher,
        ICommand commandMessage,
        bool throwIfUnhandled,
        CancellationToken cancellationToken = default) =>
        Check.NotNull(publisher).PublishAsync(commandMessage, throwIfUnhandled, cancellationToken);

    /// <summary>
    ///     Executes the specified command forwarding it to its subscribers via the message bus and the
    ///     method will not complete until all subscribers have processed it (unless using Silverback.Integration to produce and consume
    ///     the message through a message broker).
    /// </summary>
    /// <typeparam name="TResult">
    ///     The type of the result that is expected to be returned by the subscribers.
    /// </typeparam>
    /// <param name="publisher">
    ///     The <see cref="IPublisher" />.
    /// </param>
    /// <param name="commandMessage">
    ///     The command to be executed.
    /// </param>
    /// <param name="cancellationToken">
    ///     The <see cref="CancellationToken" /> that can be used to cancel the operation.
    /// </param>
    /// <returns>
    ///     A <see cref="Task{TResult}" /> representing the asynchronous operation. The Task result contains the
    ///     command result.
    /// </returns>
    /// <exception cref="UnhandledMessageException">
    ///     No subscriber handled the command.
    /// </exception>
    /// <exception cref="SubscribedMethodInvocationException">
    ///     A subscribed method has an invalid signature, for example no argument resolver can be found for one of its parameters.
    /// </exception>
    /// <exception cref="NotSupportedException">
    ///     A subscriber returned an <see cref="IAsyncEnumerable{T}" /> of a message type that is a struct.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     The command wasn't handled by exactly one subscriber returning a result.
    /// </exception>
    public static async Task<TResult> ExecuteCommandAsync<TResult>(
        this IPublisher publisher,
        ICommand<TResult> commandMessage,
        CancellationToken cancellationToken = default) =>
        (await Check.NotNull(publisher).PublishAsync<TResult>(commandMessage, true, cancellationToken).ConfigureAwait(false))
        .Single();

    /// <summary>
    ///     Executes the specified command forwarding it to its subscribers via the message bus and the
    ///     method will not complete until all subscribers have processed it (unless using Silverback.Integration to produce and consume
    ///     the message through a message broker).
    /// </summary>
    /// <typeparam name="TResult">
    ///     The type of the result that is expected to be returned by the subscribers.
    /// </typeparam>
    /// <param name="publisher">
    ///     The <see cref="IPublisher" />.
    /// </param>
    /// <param name="commandMessage">
    ///     The command to be executed.
    /// </param>
    /// <param name="throwIfUnhandled">
    ///     A boolean value indicating whether an exception must be thrown if no subscriber is handling the message.
    /// </param>
    /// <param name="cancellationToken">
    ///     The <see cref="CancellationToken" /> that can be used to cancel the operation.
    /// </param>
    /// <returns>
    ///     A <see cref="Task{TResult}" /> representing the asynchronous operation. The Task result contains the
    ///     command result.
    /// </returns>
    /// <exception cref="UnhandledMessageException">
    ///     <paramref name="throwIfUnhandled" /> is <c>true</c> and no subscriber handled the command.
    /// </exception>
    /// <exception cref="SubscribedMethodInvocationException">
    ///     A subscribed method has an invalid signature, for example no argument resolver can be found for one of its parameters.
    /// </exception>
    /// <exception cref="NotSupportedException">
    ///     A subscriber returned an <see cref="IAsyncEnumerable{T}" /> of a message type that is a struct.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     The command wasn't handled by exactly one subscriber returning a result.
    /// </exception>
    public static async Task<TResult> ExecuteCommandAsync<TResult>(
        this IPublisher publisher,
        ICommand<TResult> commandMessage,
        bool throwIfUnhandled,
        CancellationToken cancellationToken = default) =>
        (await Check.NotNull(publisher).PublishAsync<TResult>(commandMessage, throwIfUnhandled, cancellationToken).ConfigureAwait(false))
        .Single();
}
