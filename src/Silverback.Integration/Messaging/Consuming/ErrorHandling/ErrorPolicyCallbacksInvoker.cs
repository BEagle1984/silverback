// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Silverback.Diagnostics;
using Silverback.Util;

namespace Silverback.Messaging.Consuming.ErrorHandling;

internal sealed class ErrorPolicyCallbacksInvoker : CallbacksInvoker<ErrorPolicyCallbackInvocationException>
{
    private readonly ConcurrentDictionary<Type, bool> _hasCallbacks = new();

    private List<Type>? _callbackTypes;

    // The application lifetime isn't needed, since the error policy callbacks are always invoked, even during the shutdown
    public ErrorPolicyCallbacksInvoker(
        IServiceScopeFactory serviceScopeFactory,
        ISilverbackLogger<ErrorPolicyCallbacksInvoker> logger)
        : base(serviceScopeFactory, null, logger)
    {
    }

    protected override ErrorPolicyCallbackInvocationException CreateInvocationException(string message, Exception innerException) =>
        new(message, innerException);

    protected override bool HasAny<TCallback>()
    {
        // If the types haven't been initialized yet (very first call), just return true to go through the procedure
        // once and load them.
        if (_callbackTypes == null)
            return true;

        return _hasCallbacks.GetOrAdd(
            typeof(TCallback),
            static (_, types) => types.Exists(type => typeof(TCallback).IsAssignableFrom(type)),
            _callbackTypes);
    }

    protected override IEnumerable<TCallback> GetCallbacks<TCallback>(IServiceProvider scopedServiceProvider)
    {
        List<IErrorPolicyCallback> callbacks = [.. scopedServiceProvider.GetServices<IErrorPolicyCallback>()];

        _callbackTypes ??= [.. callbacks.Select(callback => callback.GetType())];

        return callbacks.OfType<TCallback>().SortBySortIndex();
    }
}
