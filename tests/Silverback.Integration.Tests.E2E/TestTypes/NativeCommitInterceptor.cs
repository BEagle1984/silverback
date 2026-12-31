// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using Confluent.Kafka;
using Microsoft.Extensions.DependencyInjection;
using Silverback.Messaging.Broker.Kafka;

namespace Silverback.Tests.Integration.E2E.TestTypes;

/// <summary>
///     Intercepts the commits that the consumers send to the mocked broker, to delay them or make them fail.
/// </summary>
public class NativeCommitInterceptor
{
    /// <summary>
    ///     Gets or sets the action invoked before each commit.
    /// </summary>
    public Action? OnCommit { get; set; }

    public void Register(IServiceCollection services)
    {
        ServiceDescriptor builder = services.Last(descriptor => descriptor.ServiceType == typeof(IConfluentConsumerBuilder));

        services.AddTransient<IConfluentConsumerBuilder>(serviceProvider => Proxy<IConfluentConsumerBuilder>.Wrap(
            (IConfluentConsumerBuilder)ActivatorUtilities.CreateInstance(serviceProvider, builder.ImplementationType!),
            this));
    }

    private class Proxy<T> : DispatchProxy
        where T : class
    {
        private T? _target;

        private NativeCommitInterceptor? _interceptor;

        public static T Wrap(T target, NativeCommitInterceptor interceptor)
        {
            T proxy = Create<T, Proxy<T>>();
            Proxy<T> self = (Proxy<T>)(object)proxy;
            self._target = target;
            self._interceptor = interceptor;

            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == nameof(IConsumer<,>.Commit))
                _interceptor!.OnCommit?.Invoke();

            try
            {
                return targetMethod.Invoke(_target, args) switch
                {
                    IConsumer<byte[]?, byte[]?> consumer => Proxy<IConsumer<byte[]?, byte[]?>>.Wrap(consumer, _interceptor!),
                    IConfluentConsumerBuilder => this,
                    { } result => result,
                    null => null
                };
            }
            catch (TargetInvocationException ex)
            {
                ExceptionDispatchInfo.Throw(ex.InnerException!);
                throw;
            }
        }
    }
}
