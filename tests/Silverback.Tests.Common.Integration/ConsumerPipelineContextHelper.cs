// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Silverback.Configuration;
using Silverback.Messaging;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Consuming.Transaction;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Sequences;
using Silverback.Tests.Logging;
using Silverback.Tests.Types;

namespace Silverback.Tests;

public static class ConsumerPipelineContextHelper
{
    public static ConsumerPipelineContext CreateSubstitute(
        IInboundEnvelope? envelope = null,
        IServiceProvider? serviceProvider = null,
        IConsumerTransactionManager? transactionManager = null,
        IConsumer? consumer = null,
        ISequenceStore? sequenceStore = null,
        ConsumerEndpoint? endpoint = null,
        IBrokerMessageIdentifier? identifier = null,
        ISequence? sequence = null,
        IReadOnlyList<IConsumerBehavior>? pipeline = null,
        CancellationToken stoppingToken = default)
    {
        consumer ??= RequestHandlingConsumer.CreateSubstitute();

        ConsumerPipelineContext context = new(
            envelope ?? new InboundEnvelope(
                Stream.Null,
                [],
                endpoint ?? TestConsumerEndpoint.GetDefault(),
                consumer,
                identifier ?? new TestOffset()),
            consumer,
            sequenceStore ?? Substitute.For<ISequenceStore>(),
            pipeline ?? [],
            serviceProvider ?? GetServiceProvider())
        {
            TransactionManager = transactionManager ?? Substitute.For<IConsumerTransactionManager>(),
            StoppingToken = stoppingToken
        };

        if (sequence != null)
            context.SetSequence(sequence, true);

        return context;
    }

    private static IServiceProvider GetServiceProvider() =>
        ServiceProviderHelper.GetScopedServiceProvider(services =>
            services
                .AddSingleton(Substitute.For<IHostApplicationLifetime>())
                .AddFakeLogger()
                .AddSilverback()
                .WithConnectionToMessageBroker());
}
