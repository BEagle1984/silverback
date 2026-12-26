// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using Silverback.Messaging.Consuming.ErrorHandling;
using Silverback.Messaging.Serialization;

namespace Silverback.Messaging.Configuration;

/// <summary>
///     Builds the <see cref="IErrorPolicy" />.
/// </summary>
public interface IErrorPolicyBuilder
{
    /// <summary>
    ///     Adds a <see cref="StopConsumerErrorPolicy" /> that stops the consumer when an exception is thrown during the message processing.
    /// </summary>
    /// <param name="policyBuilderAction">
    ///     An <see cref="Action{T}" /> that takes the <see cref="StopConsumerErrorPolicyBuilder" /> and configures it.
    /// </param>
    /// <returns>
    ///     The <see cref="IErrorPolicyBuilder" /> so that additional calls can be chained.
    /// </returns>
    IErrorPolicyChainBuilder Stop(Action<StopConsumerErrorPolicyBuilder>? policyBuilderAction = null);

    /// <summary>
    ///     Adds a <see cref="SkipMessageErrorPolicy" /> that skips the messages that fail to be processed.
    /// </summary>
    /// <param name="policyBuilderAction">
    ///     An <see cref="Action{T}" /> that takes the <see cref="SkipMessageErrorPolicyBuilder" /> and configures it.
    /// </param>
    /// <returns>
    ///     The <see cref="IErrorPolicyBuilder" /> so that additional calls can be chained.
    /// </returns>
    IErrorPolicyChainBuilder Skip(Action<SkipMessageErrorPolicyBuilder>? policyBuilderAction = null);

    /// <summary>
    ///     Adds a <see cref="RetryErrorPolicy" /> that retries to process the messages that previously failed to be to processed.
    /// </summary>
    /// <param name="policyBuilderAction">
    ///     An <see cref="Action{T}" /> that takes the <see cref="RetryErrorPolicyBuilder" /> and configures it.
    /// </param>
    /// <returns>
    ///     The <see cref="IErrorPolicyBuilder" /> so that additional calls can be chained.
    /// </returns>
    IErrorPolicyChainBuilder Retry(Action<RetryErrorPolicyBuilder>? policyBuilderAction = null);

    /// <summary>
    ///     Adds a <see cref="RetryErrorPolicy" /> that retries to process the messages that previously failed to be to processed.
    /// </summary>
    /// <param name="retriesCount">
    ///     The maximum number of retries to be performed. Must be greater than or equal to 1.
    /// </param>
    /// <param name="policyBuilderAction">
    ///     An <see cref="Action{T}" /> that takes the <see cref="RetryErrorPolicyBuilder" /> and configures it.
    /// </param>
    /// <returns>
    ///     The <see cref="IErrorPolicyBuilder" /> so that additional calls can be chained.
    /// </returns>
    IErrorPolicyChainBuilder Retry(int retriesCount, Action<RetryErrorPolicyBuilder>? policyBuilderAction = null);

    /// <summary>
    ///     Adds a <see cref="MoveMessageErrorPolicy" /> that moves the messages that fail to be processed to the configured endpoint.
    /// </summary>
    /// <param name="endpointName">
    ///     The endpoint name. It could be either the topic/queue name or the friendly name of an endpoint that is already configured with
    ///     a producer.
    /// </param>
    /// <param name="policyBuilderAction">
    ///     An <see cref="Action{T}" /> that takes the <see cref="MoveMessageErrorPolicyBuilder" /> and configures it.
    /// </param>
    /// <returns>
    ///     The <see cref="IErrorPolicyBuilder" /> so that additional calls can be chained.
    /// </returns>
    IErrorPolicyChainBuilder MoveTo(string endpointName, Action<MoveMessageErrorPolicyBuilder>? policyBuilderAction = null);

    /// <summary>
    ///     Builds the <see cref="IErrorPolicy" /> instance. The policy is validated when the consumer endpoint using it is built.
    /// </summary>
    /// <returns>
    ///     The <see cref="IMessageSerializer" />.
    /// </returns>
    /// <exception cref="SilverbackConfigurationException">
    ///     No error policy has been added.
    /// </exception>
    IErrorPolicy Build();
}
