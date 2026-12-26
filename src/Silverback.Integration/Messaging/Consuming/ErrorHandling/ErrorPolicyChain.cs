// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Silverback.Configuration;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Util;

namespace Silverback.Messaging.Consuming.ErrorHandling;

/// <summary>
///     A chain of error policies to be sequentially applied.
/// </summary>
public class ErrorPolicyChain : IErrorPolicy, IValidatableSettings
{
    private bool _failedAttemptsStacked;

    /// <summary>
    ///     Initializes a new instance of the <see cref="ErrorPolicyChain" /> class.
    /// </summary>
    /// <param name="policies">
    ///     The policies to be chained.
    /// </param>
    public ErrorPolicyChain(params ErrorPolicyBase[] policies)
        : this(policies.AsEnumerable())
    {
    }

    /// <summary>
    ///     Initializes a new instance of the <see cref="ErrorPolicyChain" /> class.
    /// </summary>
    /// <param name="policies">
    ///     The policies to be chained.
    /// </param>
    [SuppressMessage("Minor Code Smell", "S3236:Caller information arguments should not be provided explicitly", Justification = "The materialized copy is validated but reported as the policies parameter")]
    public ErrorPolicyChain(IEnumerable<ErrorPolicyBase> policies)
    {
        Policies = [.. Check.NotNull(policies)];
        Check.HasNoNulls(Policies, nameof(policies));
    }

    internal IReadOnlyList<ErrorPolicyBase> Policies { get; }

    /// <inheritdoc cref="IErrorPolicy.Build" />
    public IErrorPolicyImplementation Build(IServiceProvider serviceProvider) =>
        new ErrorPolicyChainImplementation(
            StackMaxFailedAttempts(Policies)
                .Select(policy => policy.Build(serviceProvider))
                .Cast<ErrorPolicyImplementation>(),
            serviceProvider.GetRequiredService<ISilverbackLogger<ErrorPolicyChain>>());

    /// <inheritdoc cref="IValidatableSettings.Validate" />
    public void Validate() => Policies.ForEach(policy => policy.Validate());

    private IReadOnlyCollection<ErrorPolicyBase> StackMaxFailedAttempts(IReadOnlyCollection<ErrorPolicyBase> policies)
    {
        if (_failedAttemptsStacked)
            return policies;

        int totalAttempts = 0;
        foreach (ErrorPolicyBase policy in policies)
        {
            // An invalid value is left as it is, for the validation to find it
            if (policy.MaxFailedAttempts is null or <= 0)
                continue;

            totalAttempts = (int)Math.Min((long)totalAttempts + policy.MaxFailedAttempts.Value, int.MaxValue);
            policy.MaxFailedAttempts = totalAttempts;
        }

        _failedAttemptsStacked = true;

        return policies;
    }

    private sealed class ErrorPolicyChainImplementation : IErrorPolicyImplementation
    {
        private readonly ISilverbackLogger<ErrorPolicyChain> _logger;

        private readonly IReadOnlyCollection<ErrorPolicyImplementation> _policies;

        [SuppressMessage("Minor Code Smell", "S3236:Caller information arguments should not be provided explicitly", Justification = "The materialized copy is validated but reported as the policies parameter")]
        public ErrorPolicyChainImplementation(IEnumerable<ErrorPolicyImplementation> policies, ISilverbackLogger<ErrorPolicyChain> logger)
        {
            _policies = [.. Check.NotNull(policies)];
            Check.HasNoNulls(_policies, nameof(policies));

            _logger = Check.NotNull(logger);
        }

        public bool CanHandle(ConsumerPipelineContext context, Exception exception) => true;

        public Task<bool> HandleErrorAsync(ConsumerPipelineContext context, Exception exception)
        {
            Check.NotNull(context);
            Check.NotNull(exception);

            ErrorPolicyImplementation? nextPolicy = _policies.FirstOrDefault(policy => policy.CanHandle(context, exception));

            if (nextPolicy != null)
                return nextPolicy.HandleErrorAsync(context, exception);

            _logger.LogAllErrorPoliciesApplied(context.Envelope);

            return Task.FromResult(false);
        }
    }
}
