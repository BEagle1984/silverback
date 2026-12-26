// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Publishing;
using Silverback.Util;

namespace Silverback.Messaging.Subscribers;

/// <summary>
///     Republishes the messages returned by the subscribers, as opposed to the results, which are returned to the publisher. The message
///     types are configured in the <see cref="BusOptions" />.
/// </summary>
internal sealed class ReturnedMessagesRepublisher
{
    private readonly BusOptions _busOptions;

    public ReturnedMessagesRepublisher(BusOptions busOptions)
    {
        _busOptions = Check.NotNull(busOptions);
    }

    private enum ReturnValueKind
    {
        Result,

        Message,

        Collection,

        AsyncCollection,

        UnsupportedAsyncCollection
    }

    /// <summary>
    ///     Returns a value indicating whether the values of the specified type are messages to be republished, rather than results.
    /// </summary>
    /// <param name="type">
    ///     The type of the returned value or the result type declared by the subscriber.
    /// </param>
    /// <returns>
    ///     A value indicating whether the values of the specified type are republished.
    /// </returns>
    public bool IsReturnedMessage(Type type) => GetKind(type) != ReturnValueKind.Result;

    /// <summary>
    ///     Republishes the messages contained in the specified return value, one after the other.
    /// </summary>
    /// <remarks>
    ///     The <see cref="CancellationToken" /> of the original message isn't passed on. When a consumer stops, the message whose subscriber
    ///     already completed isn't always consumed again: its returned messages would be lost if they were canceled.
    /// </remarks>
    /// <param name="publisher">
    ///     The <see cref="Publisher" /> that published the original message.
    /// </param>
    /// <param name="returnValue">
    ///     The value returned by the subscriber.
    /// </param>
    /// <param name="resultType">
    ///     The result type expected by the publisher of the original message, or <c>null</c> if no result is expected.
    /// </param>
    /// <param name="executionFlow">
    ///     The flow of the original publishing. With <see cref="ExecutionFlow.Sync" />, the calling thread is blocked until all the
    ///     messages are republished and the returned task is already completed.
    /// </param>
    /// <returns>
    ///     A <see cref="ValueTask{TResult}" /> representing the asynchronous operation. The task result contains the (uncast) results of
    ///     the subscribers of the republished messages, which is empty if no result is expected, or <c>null</c> if the return value is
    ///     itself a result.
    /// </returns>
    /// <exception cref="NotSupportedException">
    ///     The return value is an <see cref="IAsyncEnumerable{T}" /> of a message type that is a struct.
    /// </exception>
    public async ValueTask<IReadOnlyCollection<object?>?> RepublishAsync(
        Publisher publisher,
        object returnValue,
        Type? resultType,
        ExecutionFlow executionFlow) =>
        GetKind(returnValue.GetType()) switch
        {
            ReturnValueKind.Message =>
                await RepublishMessageAsync(publisher, returnValue, resultType, executionFlow).ConfigureAwait(false),

            // Cast returns an enumerable of a reference type as is, and boxes the structs
            ReturnValueKind.Collection =>
                await RepublishAllAsync(publisher, ((IEnumerable)returnValue).Cast<object?>(), resultType, executionFlow)
                    .ConfigureAwait(false),
            ReturnValueKind.AsyncCollection when executionFlow == ExecutionFlow.Sync =>
                await RepublishAllBlockingAsync(publisher, (IAsyncEnumerable<object?>)returnValue, resultType).ConfigureAwait(false),
            ReturnValueKind.AsyncCollection =>
                await RepublishAllAsync(publisher, (IAsyncEnumerable<object?>)returnValue, resultType).ConfigureAwait(false),
            ReturnValueKind.UnsupportedAsyncCollection => throw new NotSupportedException(
                $"The messages returned as '{returnValue.GetType()}' cannot be republished, because an IAsyncEnumerable<T> of a " +
                "struct is not supported. Return an IEnumerable<T> or an IAsyncEnumerable<T> of a message interface implemented by the " +
                "struct (IMessage or an interface registered with HandleMessagesOfType)."),
            _ => null
        };

    // Being async, it keeps the changes that the behaviors and the subscribers make to the execution context (e.g. an AsyncLocal) from
    // reaching the next message and the enumerator
    private static async ValueTask<IReadOnlyCollection<object?>> RepublishMessageAsync(
        Publisher publisher,
        object message,
        Type? resultType,
        ExecutionFlow executionFlow)
    {
        ValueTask<IReadOnlyCollection<object?>> publishTask =
            publisher.PublishAsync(message, false, resultType, executionFlow, CancellationToken.None);

        // A behavior may complete the publishing on another thread even in the sync flow: block instead of awaiting, so that the rest
        // doesn't continue there (e.g. losing the ambient transaction)
        IReadOnlyCollection<object?> results = executionFlow == ExecutionFlow.Sync
            ? publishTask.SafeWait()
            : await publishTask.ConfigureAwait(false);

        return resultType == null ? [] : results;
    }

    private static async ValueTask<IReadOnlyCollection<object?>> RepublishAllAsync(
        Publisher publisher,
        IEnumerable<object?> messages,
        Type? resultType,
        ExecutionFlow executionFlow)
    {
        List<object?> results = [];

        foreach (object? message in messages)
        {
            if (message == null)
                continue;

            results.AddRange(await RepublishMessageAsync(publisher, message, resultType, executionFlow).ConfigureAwait(false));
        }

        return results;
    }

    private static async ValueTask<IReadOnlyCollection<object?>> RepublishAllAsync(
        Publisher publisher,
        IAsyncEnumerable<object?> messages,
        Type? resultType)
    {
        List<object?> results = [];

        await foreach (object? message in messages.ConfigureAwait(false))
        {
            if (message == null)
                continue;

            results.AddRange(await RepublishMessageAsync(publisher, message, resultType, ExecutionFlow.Async).ConfigureAwait(false));
        }

        return results;
    }

    // The messages are republished on the calling thread, which is blocked while waiting for the next one. The continuations that a
    // subscriber or the enumerable posted to its synchronization context or task scheduler (e.g. of a UI thread) wouldn't run in the
    // meantime, so both are hidden: the task is executed inline, and the async method restores the context for its caller.
    private static async ValueTask<IReadOnlyCollection<object?>> RepublishAllBlockingAsync(
        Publisher publisher,
        IAsyncEnumerable<object?> messages,
        Type? resultType)
    {
        SynchronizationContext.SetSynchronizationContext(null);

        Task<IReadOnlyCollection<object?>> republishTask = new(
            () => RepublishAllAsync(publisher, messages.ToBlockingEnumerable(), resultType, ExecutionFlow.Sync).SafeWait(),
            CancellationToken.None,
            TaskCreationOptions.DenyChildAttach);
        republishTask.RunSynchronously(TaskScheduler.Default);

        return await republishTask.ConfigureAwait(false);
    }

    private static bool HasElements(Type[] interfaceTypes, Type genericInterfaceDefinition, Func<Type, bool> elementTypePredicate) =>
        interfaceTypes.Any(interfaceType => interfaceType.IsGenericType &&
                                            interfaceType.GetGenericTypeDefinition() == genericInterfaceDefinition &&
                                            elementTypePredicate(interfaceType.GenericTypeArguments[0]));

    private ReturnValueKind GetKind(Type type)
    {
        // A boxed Nullable<T> is a boxed T
        Type underlyingType = Nullable.GetUnderlyingType(type) ?? type;

        // A message is published whole, even if it's also a collection of messages. The object type is checked last, because a plain
        // collection is an object too.
        if (_busOptions.MessageTypes.Any(messageType => messageType != typeof(object) && messageType.IsAssignableFrom(underlyingType)))
            return ReturnValueKind.Message;

        Type[] interfaceTypes = underlyingType.IsInterface
            ? [underlyingType, .. underlyingType.GetInterfaces()]
            : underlyingType.GetInterfaces();

        if (HasElements(interfaceTypes, typeof(IAsyncEnumerable<>), elementType => !elementType.IsValueType && IsMessageElement(elementType)))
            return ReturnValueKind.AsyncCollection;

        if (HasElements(interfaceTypes, typeof(IEnumerable<>), IsMessageElement))
            return ReturnValueKind.Collection;

        if (HasElements(interfaceTypes, typeof(IAsyncEnumerable<>), IsMessageElement))
            return ReturnValueKind.UnsupportedAsyncCollection;

        return _busOptions.MessageTypes.Contains(typeof(object)) ? ReturnValueKind.Message : ReturnValueKind.Result;
    }

    // The object type doesn't match the structs, so that e.g. a string or a byte[] isn't split into its elements
    private bool IsMessageElement(Type elementType) =>
        _busOptions.MessageTypes.Any(messageType => messageType.IsAssignableFrom(elementType) &&
                                                    (messageType != typeof(object) || !elementType.IsValueType));
}
