// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Silverback.Messaging.Subscribers;
using Silverback.Util;

namespace Silverback.Messaging.Publishing;

/// <inheritdoc cref="IPublisher" />
internal class Publisher : IPublisher
{
    private readonly IServiceProvider _serviceProvider;

    private readonly IBehaviorsProvider _behaviorsProvider;

    private readonly BehaviorsProvider? _builtInBehaviorsProvider;

    private readonly SubscribedMethodsCache _subscribedMethodsCache;

    private readonly SubscriberResultsCollector _resultsCollector;

    private readonly bool _isInServiceScope;

    /// <summary>
    ///     Initializes a new instance of the <see cref="Publisher" /> class.
    /// </summary>
    /// <param name="behaviorsProvider">
    ///     The <see cref="IBehaviorsProvider" />.
    /// </param>
    /// <param name="serviceProvider">
    ///     The <see cref="IServiceProvider" /> instance to be used to resolve the subscribers.
    /// </param>
    /// <param name="rootServiceProvider">
    ///     The root <see cref="IServiceProvider" /> instance to be used to compare with the <paramref name="serviceProvider" /> and determine
    ///     if the publisher is used in a service scope.
    /// </param>
    public Publisher(
        IBehaviorsProvider behaviorsProvider,
        IServiceProvider serviceProvider,
        RootServiceProvider rootServiceProvider)
    {
        _behaviorsProvider = Check.NotNull(behaviorsProvider);
        _serviceProvider = Check.NotNull(serviceProvider);

        // The behaviors of the built-in provider are walked by index, while the stack of a custom provider (or of a type deriving from
        // the built-in provider, which may reimplement the interface) is created for each message
        _builtInBehaviorsProvider = behaviorsProvider.GetType() == typeof(BehaviorsProvider) ? (BehaviorsProvider)behaviorsProvider : null;

        _isInServiceScope = serviceProvider != rootServiceProvider.ServiceProvider;

        _subscribedMethodsCache = serviceProvider.GetRequiredService<SubscribedMethodsCache>();
        _resultsCollector = serviceProvider.GetRequiredService<SubscriberResultsCollector>();
    }

    /// <inheritdoc cref="IPublisher.Context" />
    public ISilverbackContext Context => field ??= _isInServiceScope
        ? _serviceProvider.GetRequiredService<ISilverbackContext>() // use the scoped context only if the publisher is used in a service scope
        : new SilverbackContext(_serviceProvider); // otherwise create a transient one, but some stuff might not work as expected

    /// <inheritdoc cref="IPublisher.Publish(object, bool)" />
    public void Publish(object message, bool throwIfUnhandled = false) =>
        PublishAsync(message, throwIfUnhandled, null, ExecutionFlow.Sync, CancellationToken.None).SafeWait();

    /// <inheritdoc cref="IPublisher.Publish{TResult}(object, bool)" />
    public IReadOnlyCollection<TResult> Publish<TResult>(object message, bool throwIfUnhandled = false) =>
        _resultsCollector.Cast<TResult>(
            PublishAsync(message, throwIfUnhandled, typeof(TResult), ExecutionFlow.Sync, CancellationToken.None).SafeWait());

    /// <inheritdoc cref="IPublisher.PublishAsync(object, CancellationToken)" />
    public Task PublishAsync(object message, CancellationToken cancellationToken = default) =>
        PublishAsync(message, false, cancellationToken);

    /// <inheritdoc cref="IPublisher.PublishAsync(object, bool, CancellationToken)" />
    public async Task PublishAsync(object message, bool throwIfUnhandled, CancellationToken cancellationToken = default) =>
        await PublishAsync(message, throwIfUnhandled, null, ExecutionFlow.Async, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc cref="IPublisher.PublishAsync{TResult}(object, CancellationToken)" />
    public Task<IReadOnlyCollection<TResult>> PublishAsync<TResult>(object message, CancellationToken cancellationToken = default) =>
        PublishAsync<TResult>(message, false, cancellationToken);

    /// <inheritdoc cref="IPublisher.PublishAsync{TResult}(object, bool, CancellationToken)" />
    public async Task<IReadOnlyCollection<TResult>> PublishAsync<TResult>(
        object message,
        bool throwIfUnhandled,
        CancellationToken cancellationToken = default) =>
        _resultsCollector.Cast<TResult>(
            await PublishAsync(message, throwIfUnhandled, typeof(TResult), ExecutionFlow.Async, cancellationToken).ConfigureAwait(false));

    // Publishes the message returning the uncast results
    internal ValueTask<IReadOnlyCollection<object?>> PublishAsync(
        object message,
        bool throwIfUnhandled,
        Type? resultType,
        ExecutionFlow executionFlow,
        CancellationToken cancellationToken)
    {
        Check.NotNull(message);

        if (_builtInBehaviorsProvider == null)
        {
            return new BehaviorsPipeline(
                    this,
                    _behaviorsProvider.CreateStack(),
                    throwIfUnhandled,
                    resultType,
                    executionFlow,
                    cancellationToken)
                .ExecuteNextAsync(message);
        }

        IBehavior[] behaviors = _builtInBehaviorsProvider.GetBehaviors();

        if (behaviors.Length == 0)
            return PublishCoreAsync(message, throwIfUnhandled, resultType, executionFlow, cancellationToken);

        return new BehaviorsPipeline(this, behaviors, throwIfUnhandled, resultType, executionFlow, cancellationToken)
            .ExecuteNextAsync(message);
    }

    private async ValueTask<IReadOnlyCollection<object?>> PublishCoreAsync(
        object message,
        bool throwIfUnhandled,
        Type? resultType,
        ExecutionFlow executionFlow,
        CancellationToken cancellationToken)
    {
        SubscriberInvocationResults exclusiveResults = await InvokeSubscribedMethodsAsync(
                _subscribedMethodsCache.GetExclusiveMethods(message, _serviceProvider),
                parallel: false,
                message,
                resultType,
                executionFlow,
                cancellationToken)
            .ConfigureAwait(false);
        SubscriberInvocationResults nonExclusiveResults = await InvokeSubscribedMethodsAsync(
                _subscribedMethodsCache.GetNonExclusiveMethods(message, _serviceProvider),
                parallel: true,
                message,
                resultType,
                executionFlow,
                cancellationToken)
            .ConfigureAwait(false);

        if (throwIfUnhandled && !exclusiveResults.AnyInvoked() && !nonExclusiveResults.AnyInvoked())
            throw new UnhandledMessageException(message);

        return _resultsCollector.Collect(exclusiveResults, nonExclusiveResults, resultType);
    }

    // The exclusive subscribers are invoked sequentially, the non-exclusive ones in parallel
    private async ValueTask<SubscriberInvocationResults> InvokeSubscribedMethodsAsync(
        IReadOnlyList<SubscribedMethod> methods,
        bool parallel,
        object message,
        Type? resultType,
        ExecutionFlow executionFlow,
        CancellationToken cancellationToken)
    {
        if (methods.Count == 0)
            return default;

        if (methods.Count == 1)
            return new SubscriberInvocationResults(await InvokeAsync(methods[0]).ConfigureAwait(false), null);

        if (parallel)
            return new SubscriberInvocationResults(null, await methods.ParallelSelectAsync(InvokeAsync).ConfigureAwait(false));

        return new SubscriberInvocationResults(null, [.. await methods.SelectAsync(InvokeAsync).ConfigureAwait(false)]);

        ValueTask<MethodInvocationResult> InvokeAsync(SubscribedMethod method) =>
            SubscribedMethodInvoker.InvokeAsync(this, method, message, resultType, _serviceProvider, executionFlow, cancellationToken);
    }

    // Holds the state of a single publish call, since the behaviors may publish other messages through the same publisher, also
    // concurrently. The position is shared by all the levels of the pipeline, as when popping the behaviors from a stack: a behavior
    // calling next more than once continues from where the previous call got to, i.e. it skips the remaining behaviors and invokes the
    // subscribers directly once the previous call reached them.
    private sealed class BehaviorsPipeline
    {
        private readonly Publisher _publisher;

        private readonly IBehavior[]? _behaviors;

        private readonly Stack<IBehavior>? _behaviorsStack;

        private readonly bool _throwIfUnhandled;

        private readonly Type? _resultType;

        private readonly ExecutionFlow _executionFlow;

        private readonly CancellationToken _cancellationToken;

        private readonly MessageHandler _next;

        private int _currentIndex;

        public BehaviorsPipeline(
            Publisher publisher,
            IBehavior[] behaviors,
            bool throwIfUnhandled,
            Type? resultType,
            ExecutionFlow executionFlow,
            CancellationToken cancellationToken)
            : this(publisher, throwIfUnhandled, resultType, executionFlow, cancellationToken)
        {
            _behaviors = behaviors;
        }

        public BehaviorsPipeline(
            Publisher publisher,
            Stack<IBehavior> behaviorsStack,
            bool throwIfUnhandled,
            Type? resultType,
            ExecutionFlow executionFlow,
            CancellationToken cancellationToken)
            : this(publisher, throwIfUnhandled, resultType, executionFlow, cancellationToken)
        {
            _behaviorsStack = behaviorsStack;
        }

        private BehaviorsPipeline(
            Publisher publisher,
            bool throwIfUnhandled,
            Type? resultType,
            ExecutionFlow executionFlow,
            CancellationToken cancellationToken)
        {
            _publisher = publisher;
            _throwIfUnhandled = throwIfUnhandled;
            _resultType = resultType;
            _executionFlow = executionFlow;
            _cancellationToken = cancellationToken;
            _next = ExecuteNextAsync;
        }

        public ValueTask<IReadOnlyCollection<object?>> ExecuteNextAsync(object message)
        {
            if (!TryGetNextBehavior(out IBehavior? behavior))
                return _publisher.PublishCoreAsync(message, _throwIfUnhandled, _resultType, _executionFlow, _cancellationToken);

            return behavior.HandleAsync(_publisher, message, _next, _cancellationToken);
        }

        private bool TryGetNextBehavior([NotNullWhen(true)] out IBehavior? behavior)
        {
            if (_behaviorsStack != null)
                return _behaviorsStack.TryPop(out behavior);

            if (_currentIndex < _behaviors!.Length)
            {
                behavior = _behaviors[_currentIndex++];
                return true;
            }

            behavior = null;
            return false;
        }
    }
}
