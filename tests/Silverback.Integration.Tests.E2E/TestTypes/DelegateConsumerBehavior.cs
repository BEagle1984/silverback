// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Threading;
using System.Threading.Tasks;
using Silverback.Messaging.Broker.Behaviors;

namespace Silverback.Tests.Integration.E2E.TestTypes;

public sealed class DelegateConsumerBehavior : IConsumerBehavior
{
    private readonly Func<ConsumerPipelineContext, ConsumerBehaviorHandler, CancellationToken, ValueTask> _handler;

    public DelegateConsumerBehavior(
        int sortIndex,
        Func<ConsumerPipelineContext, ConsumerBehaviorHandler, CancellationToken, ValueTask> handler)
    {
        SortIndex = sortIndex;
        _handler = handler;
    }

    public int SortIndex { get; }

    public ValueTask HandleAsync(ConsumerPipelineContext context, ConsumerBehaviorHandler next, CancellationToken cancellationToken) =>
        _handler.Invoke(context, next, cancellationToken);
}
