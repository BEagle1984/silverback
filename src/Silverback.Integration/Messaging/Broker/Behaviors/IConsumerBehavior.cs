// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Threading;
using System.Threading.Tasks;
using Silverback.Messaging.Sequences;

namespace Silverback.Messaging.Broker.Behaviors;

/// <summary>
///     Can be used to build a custom pipeline, plugging some functionality into the
///     <see cref="IConsumer" />.
/// </summary>
public interface IConsumerBehavior : IBrokerBehavior, ISorted
{
    /// <summary>
    ///     Process, handles or transforms the message being consumed.
    /// </summary>
    /// <remarks>
    ///     The behaviors sorted before the <see cref="RawSequencerConsumerBehavior" /> must await the next behavior, call it at most once per
    ///     message and pass the same context they received, otherwise the chunked messages can be lost or processed incomplete.
    /// </remarks>
    /// <param name="context">
    ///     The context that is passed along the behaviors pipeline.
    /// </param>
    /// <param name="next">
    ///     The next behavior in the pipeline.
    /// </param>
    /// <param name="cancellationToken">
    ///     The cancellation token that can be used to cancel the operation.
    /// </param>
    /// <returns>
    ///     A <see cref="ValueTask" /> representing the asynchronous operation.
    /// </returns>
    ValueTask HandleAsync(ConsumerPipelineContext context, ConsumerBehaviorHandler next, CancellationToken cancellationToken);
}
