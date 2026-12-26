// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Silverback.Diagnostics;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Publishing;
using Silverback.Messaging.Subscribers.ArgumentResolvers;
using Silverback.Messaging.Subscribers.ReturnValueHandlers;

namespace Silverback.Messaging.Subscribers;

internal static class SubscribedMethodInvoker
{
    public static async ValueTask<MethodInvocationResult> InvokeAsync(
        Publisher publisher,
        SubscribedMethod subscribedMethod,
        object message,
        Type? resultType,
        IServiceProvider serviceProvider,
        ExecutionFlow executionFlow,
        CancellationToken cancellationToken)
    {
        // The filters of a stream subscriber are applied to each message pushed into its stream, not to the stream provider
        if (subscribedMethod.MessageArgumentResolver is not IStreamEnumerableMessageArgumentResolver &&
            IsFiltered(subscribedMethod.Options.Filters, message))
        {
            return MethodInvocationResult.NotInvoked;
        }

        object?[] arguments = GetArgumentValuesArray(subscribedMethod, serviceProvider, cancellationToken);
        object? returnValue;
        switch (subscribedMethod.MessageArgumentResolver)
        {
            case ISingleMessageArgumentResolver singleMessageResolver:
                returnValue = await InvokeWithSingleMessageAsync(
                    message,
                    subscribedMethod,
                    arguments,
                    singleMessageResolver,
                    serviceProvider,
                    executionFlow,
                    out bool invoked).ConfigureAwait(false);

                if (!invoked)
                    return MethodInvocationResult.NotInvoked;

                // Void, Task and ValueTask subscribers don't contribute any result
                if (!subscribedMethod.ReturnType.ReturnsValue)
                    return MethodInvocationResult.Invoked;

                // A null returned by a subscriber declaring a return value is a valid result (e.g. a query for a nullable type),
                // unless the subscriber is declared to return the messages to be republished: then null means nothing to republish.
                // The declared type is forwarded to let the publisher match the null against the expected result type.
                if (returnValue == null)
                {
                    return subscribedMethod.ReturnsMessages
                        ? MethodInvocationResult.Invoked
                        : MethodInvocationResult.WithNullReturnValue(subscribedMethod.ReturnType.ResultType);
                }

                break;
            case IStreamEnumerableMessageArgumentResolver streamEnumerableResolver:
                returnValue = InvokeWithStreamEnumerableAsync(
                    (IMessageStreamProvider)message,
                    subscribedMethod,
                    arguments,
                    streamEnumerableResolver,
                    serviceProvider,
                    cancellationToken);

                break;
            default:
                throw new SubscribedMethodInvocationException($"The message argument resolver ({subscribedMethod.MessageArgumentResolver}) " + "must implement either ISingleMessageArgumentResolver, IEnumerableMessageArgumentResolver " + "or IStreamEnumerableMessageArgumentResolver.");
        }

        // The results of the messages republished by the return value handlers become the results of the subscriber
        IReadOnlyCollection<object?>? forwardedResults =
            await serviceProvider
                .GetRequiredService<ReturnValueHandlerService>()
                .HandleReturnValuesAsync(publisher, returnValue, resultType, executionFlow)
                .ConfigureAwait(false);

        return forwardedResults != null
            ? MethodInvocationResult.WithForwardedResults(forwardedResults)
            : MethodInvocationResult.WithReturnValue(returnValue);
    }

    private static bool IsFiltered(IReadOnlyCollection<IMessageFilter> filters, object message) =>
        filters.Count != 0 && !filters.All(filter => filter.MustProcess(message));

    private static object?[] GetArgumentValuesArray(
        SubscribedMethod method,
        IServiceProvider serviceProvider,
        CancellationToken cancellationToken)
    {
        object?[] values = new object?[method.Parameters.Count];

        for (int i = 1; i < method.Parameters.Count; i++)
        {
            Type parameterType = method.Parameters[i].ParameterType;

            values[i] = method.AdditionalArgumentsResolvers[i - 1].GetValue(parameterType, serviceProvider, cancellationToken);
        }

        return values;
    }

    private static ValueTask<object?> InvokeWithSingleMessageAsync(
        object? message,
        SubscribedMethod subscribedMethod,
        object?[] arguments,
        ISingleMessageArgumentResolver singleResolver,
        IServiceProvider serviceProvider,
        ExecutionFlow executionFlow,
        out bool invoked)
    {
        message = UnwrapIfNeeded(message, subscribedMethod);

        object target = subscribedMethod.ResolveTargetType(serviceProvider);
        arguments[0] = singleResolver.GetValue(message, subscribedMethod.MessageParameter.ParameterType);

        if (arguments[0] == null && singleResolver.SkipInvocationIfNull)
        {
            invoked = false;
            return ValueTask.FromResult<object?>(null);
        }

        invoked = true;
        return InvokeWithActivityAsync(subscribedMethod, target, arguments, executionFlow);
    }

    private static Task InvokeWithStreamEnumerableAsync(
        IMessageStreamProvider messageStreamProvider,
        SubscribedMethod subscribedMethod,
        object?[] arguments,
        IStreamEnumerableMessageArgumentResolver streamEnumerableResolver,
        IServiceProvider serviceProvider,
        CancellationToken cancellationToken)
    {
        object target = subscribedMethod.ResolveTargetType(serviceProvider);

        ILazyArgumentValue lazyStream = streamEnumerableResolver.GetValue(
            messageStreamProvider,
            subscribedMethod.MessageType,
            subscribedMethod.Options.Filters);

        return Task.Run(
            async () =>
            {
                try
                {
                    await lazyStream.WaitUntilCreatedAsync().ConfigureAwait(false);

                    arguments[0] = lazyStream.Value;
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                bool hasThrown = true;
                bool hasThrownCancellation = false;

                try
                {
                    await InvokeWithActivityWithoutBlockingAsync(subscribedMethod, target, arguments).ConfigureAwait(false);
                    hasThrown = false;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    hasThrownCancellation = true;
                    throw;
                }
                finally
                {
                    // The subscriber will not pull any further message: don't let the stream completion wait for it
                    (lazyStream as ILazyMessageStreamEnumerable)?.NotifySubscriberCompleted(
                        hasThrown,
                        hasThrown ? hasThrownCancellation : cancellationToken.IsCancellationRequested);
                }
            },
            CancellationToken.None); // The token is only checked when the subscriber returns, the invocation must run until completion
    }

    private static object? UnwrapIfNeeded(object? message, SubscribedMethod subscribedMethod) =>
        !typeof(IEnvelope).IsAssignableFrom(subscribedMethod.MessageType) &&
        message is IEnvelope envelope && subscribedMethod.MessageType.IsAssignableFrom(envelope.MessageType)
            ? envelope.Message
            : message;

    // A subscriber that may consume the stream synchronously blocks its thread until the stream completes: run it on a dedicated
    // thread rather than on the thread pool, which would otherwise starve when many streams are open at once (e.g. one batch per
    // partition), including the continuations that push the messages into those streams
    private static Task<object?> InvokeWithActivityWithoutBlockingAsync(SubscribedMethod subscribedMethod, object target, object?[] arguments) =>
        subscribedMethod.MayBlockOnStream
            ? Task.Factory.StartNew(
                    () => InvokeWithActivityAsync(subscribedMethod, target, arguments).AsTask(),
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach,
                    TaskScheduler.Default)
                .Unwrap()
            : Task.Run(() => InvokeWithActivityAsync(subscribedMethod, target, arguments).AsTask());

    private static ValueTask<object?> InvokeWithActivityAsync(
        SubscribedMethod subscribedMethod,
        object target,
        object?[] arguments,
        ExecutionFlow executionFlow) =>
        executionFlow == ExecutionFlow.Async
            ? InvokeWithActivityAsync(subscribedMethod, target, arguments)
            : ValueTask.FromResult(InvokeWithActivitySync(subscribedMethod, target, arguments));

    private static async ValueTask<object?> InvokeWithActivityAsync(SubscribedMethod subscribedMethod, object target, object?[] arguments) =>
        await subscribedMethod.ReturnType.AwaitAndUnwrapResultAsync(InvokeWithActivity(subscribedMethod.MethodInfo, target, arguments)).ConfigureAwait(false);

    private static object? InvokeWithActivitySync(SubscribedMethod subscribedMethod, object target, object?[] arguments) =>
        subscribedMethod.ReturnType.AwaitAndUnwrapResult(InvokeWithActivity(subscribedMethod.MethodInfo, target, arguments));

    private static object? InvokeWithActivity(MethodInfo methodInfo, object? target, object?[] arguments)
    {
        using Activity? activity = ActivitySources.StartInvokeSubscriberActivity(methodInfo);
        return methodInfo.Invoke(target, BindingFlags.DoNotWrapExceptions, null, arguments, null);
    }
}
