// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using Silverback.Configuration;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Messages;

namespace Silverback.Messaging.Consuming.ErrorHandling;

/// <summary>
///     Builds the error policy.
/// </summary>
public abstract record ErrorPolicyBase : IErrorPolicy, IValidatableSettings
{
    /// <summary>
    ///     Gets the collection of exception types this policy doesn't have to be applied to.
    /// </summary>
    public IReadOnlyCollection<Type> ExcludedExceptions { get; init; } = [];

    /// <summary>
    ///     Gets the collection of exception types this policy have to be applied to.
    /// </summary>
    public IReadOnlyCollection<Type> IncludedExceptions { get; init; } = [];

    /// <summary>
    ///     Gets the number of times this policy should be applied to the same message in case of multiple failed attempts.
    /// </summary>
    public int? MaxFailedAttempts { get; internal set; }

    /// <summary>
    ///     Gets the custom apply rule function.
    /// </summary>
    public Func<IInboundEnvelope, Exception, bool>? ApplyRule { get; init; }

    /// <summary>
    ///     Gets the factory that builds the message to be published after the policy is applied.
    /// </summary>
    public Func<IInboundEnvelope, Exception, object?>? MessageToPublishFactory { get; init; }

    /// <inheritdoc cref="IErrorPolicy.Build" />
    public IErrorPolicyImplementation Build(IServiceProvider serviceProvider) => BuildCore(serviceProvider);

    /// <inheritdoc cref="IValidatableSettings.Validate" />
    public virtual void Validate()
    {
        if (MaxFailedAttempts < 1)
            throw new BrokerConfigurationException($"{GetType().Name}.{nameof(MaxFailedAttempts)} must be greater than or equal to 1.");
    }

    /// <inheritdoc cref="IErrorPolicy.Build" />
    protected abstract ErrorPolicyImplementation BuildCore(IServiceProvider serviceProvider);
}
