// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using NSubstitute;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Messages;

namespace Silverback.Tests.Types;

/// <summary>
///     Base of the consumer substitutes that receive the stop and reconnect requests, like the actual consumers. The internal interface
///     can't be substituted directly.
/// </summary>
[SuppressMessage("Security", "CA2119:Seal methods that satisfy private interfaces", Justification = "Substituted in the tests")]
public abstract class RequestHandlingConsumer : IConsumer, IConsumerRequestHandler, IConsumerShutdownHandler
{
    public abstract string Name { get; }

    public abstract string DisplayName { get; }

    public abstract IBrokerClient Client { get; }

    public abstract IReadOnlyCollection<ConsumerEndpointConfiguration> EndpointsConfiguration { get; }

    public abstract IConsumerStatusInfo StatusInfo { get; }

    public abstract CancellationToken ProcessingToken { get; }

    public static RequestHandlingConsumer CreateSubstitute() => CreateSubstitute<RequestHandlingConsumer>();

    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "Holds no resources")]
    public static TConsumer CreateSubstitute<TConsumer>()
        where TConsumer : RequestHandlingConsumer
    {
        // Like the actual consumers, the accepted requests cancel the processing
        CancellationTokenSource processingTokenSource = new();
        TConsumer consumer = Substitute.For<TConsumer>();
        consumer.ProcessingToken.Returns(processingTokenSource.Token);
        consumer.When(substitute => substitute.RequestStop(Arg.Any<IBrokerMessageIdentifier?>(), Arg.Any<CancellationToken>()))
            .Do(_ => processingTokenSource.Cancel());
        consumer.When(substitute => substitute.RequestReconnect(Arg.Any<CancellationToken>()))
            .Do(_ => processingTokenSource.Cancel());

        return consumer;
    }

    public abstract ValueTask TriggerReconnectAsync();

    public abstract ValueTask StartAsync();

    public abstract ValueTask StopAsync(bool waitUntilStopped = true);

    public abstract ValueTask StopForShutdownAsync();

    public abstract ValueTask CommitAsync(IBrokerMessageIdentifier brokerMessageIdentifier);

    public abstract ValueTask CommitAsync(IReadOnlyCollection<IBrokerMessageIdentifier> brokerMessageIdentifiers);

    public abstract ValueTask RollbackAsync(IBrokerMessageIdentifier brokerMessageIdentifier);

    public abstract ValueTask RollbackAsync(IReadOnlyCollection<IBrokerMessageIdentifier> brokerMessageIdentifiers);

    public abstract int IncrementFailedAttempts(IInboundEnvelope envelope);

    public abstract void RequestStop(IBrokerMessageIdentifier? brokerMessageIdentifier, CancellationToken processingToken);

    public abstract void RequestReconnect(CancellationToken processingToken);

    public abstract void CancelProcessing(CancellationToken processingToken);

    public abstract void ResetFailedAttempts(IBrokerMessageIdentifier brokerMessageIdentifier);

    public abstract ValueTask CommitSkippedAsync(IReadOnlyCollection<IBrokerMessageIdentifier> brokerMessageIdentifiers);
}
