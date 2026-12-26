// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Collections.Generic;
using Silverback.Messaging.Subscribers;

namespace Silverback.Messaging.Publishing;

/// <summary>
///     The outcome of the subscribers invoked for a message: either the result of the single invoked subscriber, to avoid allocating a
///     collection in the most common case, or the results of all of them.
/// </summary>
internal readonly record struct SubscriberInvocationResults(
    MethodInvocationResult? Single,
    IReadOnlyCollection<MethodInvocationResult>? Multiple)
{
    public bool AnyInvoked()
    {
        if (Single != null)
            return Single.WasInvoked;

        if (Multiple == null)
            return false;

        foreach (MethodInvocationResult invocationResult in Multiple)
        {
            if (invocationResult.WasInvoked)
                return true;
        }

        return false;
    }
}
