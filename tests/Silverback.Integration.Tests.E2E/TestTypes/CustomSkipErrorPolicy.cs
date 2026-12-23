// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Threading.Tasks;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Consuming.ErrorHandling;

namespace Silverback.Tests.Integration.E2E.TestTypes;

// Skips the messages failing with an ArgumentException, using only what is available outside of Silverback
public sealed class CustomSkipErrorPolicy : IErrorPolicy
{
    private readonly Action<Exception> _onHandling;

    public CustomSkipErrorPolicy(Action<Exception> onHandling)
    {
        _onHandling = onHandling;
    }

    public IErrorPolicyImplementation Build(IServiceProvider serviceProvider) => new CustomSkipErrorPolicyImplementation(_onHandling);

    private sealed class CustomSkipErrorPolicyImplementation : IErrorPolicyImplementation
    {
        private readonly Action<Exception> _onHandling;

        public CustomSkipErrorPolicyImplementation(Action<Exception> onHandling)
        {
            _onHandling = onHandling;
        }

        public bool CanHandle(ConsumerPipelineContext context, Exception exception) => exception is ArgumentException;

        public async Task<bool> HandleErrorAsync(ConsumerPipelineContext context, Exception exception)
        {
            _onHandling.Invoke(exception);

            await context.TransactionManager.RollbackAsync(exception, commitConsumer: true);

            return true;
        }
    }
}
