// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using Silverback.Diagnostics;
using Silverback.Messaging.Subscribers;
using Silverback.Util;

namespace Silverback.Messaging.Publishing;

/// <summary>
///     Collects the results of the subscribers, discarding the ones that aren't compatible with the type expected by the publisher.
/// </summary>
internal sealed class SubscriberResultsCollector
{
    private readonly ISilverbackLogger _logger;

    public SubscriberResultsCollector(ISilverbackLogger<Publisher> logger)
    {
        _logger = Check.NotNull(logger);
    }

    /// <summary>
    ///     Merges the results of the exclusive and the non-exclusive subscribers, in this order. Only the incompatible <c>null</c> results
    ///     are discarded, the other ones are discarded by <see cref="Cast{TResult}" />.
    /// </summary>
    /// <param name="exclusiveResults">
    ///     The results of the exclusive subscribers.
    /// </param>
    /// <param name="nonExclusiveResults">
    ///     The results of the non-exclusive subscribers.
    /// </param>
    /// <param name="resultType">
    ///     The result type expected by the publisher, or <c>null</c> if no result is expected.
    /// </param>
    /// <returns>
    ///     The (uncast) results.
    /// </returns>
    public IReadOnlyCollection<object?> Collect(
        SubscriberInvocationResults exclusiveResults,
        SubscriberInvocationResults nonExclusiveResults,
        Type? resultType)
    {
        // The list is created only when there are results to return
        List<object?>? results = AddResults(exclusiveResults, resultType, null);
        results = AddResults(nonExclusiveResults, resultType, results);

        return results ?? (IReadOnlyCollection<object?>)[];
    }

    /// <summary>
    ///     Casts the results to the type expected by the publisher, discarding the ones of another type.
    /// </summary>
    /// <param name="results">
    ///     The (uncast) results.
    /// </param>
    /// <typeparam name="TResult">
    ///     The result type expected by the publisher.
    /// </typeparam>
    /// <returns>
    ///     The results of the expected type.
    /// </returns>
    public ReadOnlyCollection<TResult> Cast<TResult>(IReadOnlyCollection<object?> results)
    {
        if (results.Count == 0)
            return [];

        List<TResult> castResults = new(results.Count);

        foreach (object? result in results)
        {
            if (result is TResult castResult)
                castResults.Add(castResult);
            else if (result == null && default(TResult) is null) // TResult is a reference type or a Nullable<T>
                castResults.Add(default!);
            else
                _logger.LogSubscriberResultDiscarded(result?.GetType().FullName, typeof(TResult).FullName!);
        }

        return castResults.AsReadOnly();
    }

    // A null carries no runtime type, so it's matched using the result type declared by the subscriber, which isn't available anymore in
    // Cast
    private static bool IsIncompatibleNullResult(
        MethodInvocationResult invocationResult,
        [NotNullWhen(true)] Type? resultType) =>
        invocationResult is { ReturnValue: null, DeclaredResultType: not null } &&
        resultType != null &&
        !MayBeOfType(invocationResult.DeclaredResultType, resultType);

    // Whether a value of the declared type may be of the expected type: the same, a derived or a base type, or an interface that a
    // derived type may implement
    private static bool MayBeOfType(Type declaredType, Type expectedType)
    {
        // A boxed Nullable<T> is a boxed T (or null)
        declaredType = Nullable.GetUnderlyingType(declaredType) ?? declaredType;
        expectedType = Nullable.GetUnderlyingType(expectedType) ?? expectedType;

        return expectedType.IsAssignableFrom(declaredType) ||
               declaredType.IsAssignableFrom(expectedType) ||
               declaredType.IsInterface && !expectedType.IsSealed ||
               expectedType.IsInterface && !declaredType.IsSealed;
    }

    private List<object?>? AddResults(SubscriberInvocationResults invocationResults, Type? resultType, List<object?>? results)
    {
        if (invocationResults.Single != null)
            return AddResult(invocationResults.Single, resultType, results);

        if (invocationResults.Multiple == null)
            return results;

        foreach (MethodInvocationResult invocationResult in invocationResults.Multiple)
        {
            results = AddResult(invocationResult, resultType, results);
        }

        return results;
    }

    private List<object?>? AddResult(MethodInvocationResult invocationResult, Type? resultType, List<object?>? results)
    {
        // The null results of the subscribers of the republished messages were already matched when they were collected
        if (!invocationResult.HasReturnValue)
        {
            if (invocationResult.ForwardedResults.Count == 0)
                return results;

            results ??= [];
            results.AddRange(invocationResult.ForwardedResults);
            return results;
        }

        if (IsIncompatibleNullResult(invocationResult, resultType))
        {
            _logger.LogSubscriberResultDiscarded(invocationResult.DeclaredResultType!.FullName, resultType.FullName!);
            return results;
        }

        results ??= [];
        results.Add(invocationResult.ReturnValue);
        return results;
    }
}
