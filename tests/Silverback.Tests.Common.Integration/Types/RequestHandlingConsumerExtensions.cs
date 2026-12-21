// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Threading;
using NSubstitute;
using Silverback.Messaging.Broker;

namespace Silverback.Tests.Types;

public static class RequestHandlingConsumerExtensions
{
    public static void ShouldHaveReceivedStopRequest(this IConsumer consumer, IBrokerMessageIdentifier? brokerMessageIdentifier)
    {
        RequestHandlingConsumer substitute = (RequestHandlingConsumer)consumer;
        CancellationToken processingToken = substitute.ProcessingToken;

        substitute.Received(1).RequestStop(Arg.Any<IBrokerMessageIdentifier?>(), Arg.Any<CancellationToken>());
        substitute.Received(1).RequestStop(brokerMessageIdentifier, processingToken);
    }

    public static void ShouldNotHaveReceivedStopRequest(this IConsumer consumer) =>
        ((RequestHandlingConsumer)consumer).DidNotReceive().RequestStop(Arg.Any<IBrokerMessageIdentifier?>(), Arg.Any<CancellationToken>());

    public static void ShouldHaveReceivedReconnectRequest(this IConsumer consumer)
    {
        RequestHandlingConsumer substitute = (RequestHandlingConsumer)consumer;
        CancellationToken processingToken = substitute.ProcessingToken;

        substitute.Received(1).RequestReconnect(Arg.Any<CancellationToken>());
        substitute.Received(1).RequestReconnect(processingToken);
    }

    public static void ShouldNotHaveReceivedReconnectRequest(this IConsumer consumer) =>
        ((RequestHandlingConsumer)consumer).DidNotReceive().RequestReconnect(Arg.Any<CancellationToken>());
}
