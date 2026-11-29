// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Producing;
using Silverback.Tests.Logging;
using Silverback.Tests.Types;
using Silverback.Tests.Types.Domain;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Producing;

public sealed class DelegatedProducerTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly ServiceProvider _serviceProvider;

    private readonly List<(IOutboundEnvelope Envelope, string State, CancellationToken CancellationToken)> _delegateInvocations = [];

    public DelegatedProducerTests()
    {
        ServiceCollection services = [];
        services
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker();
        _serviceProvider = services.BuildServiceProvider();
    }

    [Fact]
    public async Task ProduceAsync_ShouldInvokeDelegateWithStateAndReturnNullIdentifier()
    {
        using DelegatedProducer<string> producer = CreateProducer();
        using CancellationTokenSource cancellationTokenSource = new();
        TestEventOne message = new();

        IBrokerMessageIdentifier? identifier = await producer.ProduceAsync(message, cancellationToken: cancellationTokenSource.Token)
            .AsTask()
            .WaitAsync(Timeout);

        identifier.ShouldBeNull();
        (IOutboundEnvelope envelope, string state, CancellationToken cancellationToken) = _delegateInvocations.ShouldHaveSingleItem();
        envelope.Message.ShouldBeSameAs(message);
        state.ShouldBe("state");
        cancellationToken.ShouldBe(cancellationTokenSource.Token);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The action is invoked synchronously")]
    public void Produce_ShouldThrowNotSupportedException()
    {
        using DelegatedProducer<string> producer = CreateProducer();

        Action act = () => producer.Produce(new TestEventOne());

        act.ShouldThrow<NotSupportedException>().Message.ShouldBe("Only asynchronous operations are supported.");
        _delegateInvocations.ShouldBeEmpty();
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The action is invoked synchronously")]
    public void Produce_ShouldThrowNotSupportedExceptionWithoutInvokingCallbacks_WhenProducingWithCallbacks()
    {
        using DelegatedProducer<string> producer = CreateProducer();
        List<IBrokerMessageIdentifier?> successIdentifiers = [];
        List<Exception> errors = [];

        Action act = () => producer.Produce(new TestEventOne(), null, successIdentifiers.Add, errors.Add);

        act.ShouldThrow<NotSupportedException>().Message.ShouldBe("Only asynchronous operations are supported.");
        successIdentifiers.ShouldBeEmpty();
        errors.ShouldBeEmpty();
        _delegateInvocations.ShouldBeEmpty();
    }

    [Fact]
    public async Task Client_ShouldBeAlwaysInitializedClientWithoutConnection()
    {
        using DelegatedProducer<string> producer = CreateProducer();
        IBrokerClient client = producer.Client;

        client.Name.ShouldBeEmpty();
        client.DisplayName.ShouldBeEmpty();
        client.Status.ShouldBe(ClientStatus.Initialized);

        await client.ConnectAsync().AsTask().WaitAsync(Timeout);
        await client.DisconnectAsync().AsTask().WaitAsync(Timeout);
        await client.ReconnectAsync().AsTask().WaitAsync(Timeout);
        await client.DisposeAsync().AsTask().WaitAsync(Timeout);
        client.Dispose();

        client.Status.ShouldBe(ClientStatus.Initialized);
    }

    public void Dispose() => _serviceProvider.Dispose();

    private DelegatedProducer<string> CreateProducer() =>
        new(
            (envelope, state, cancellationToken) =>
            {
                _delegateInvocations.Add((envelope, state, cancellationToken));
                return Task.CompletedTask;
            },
            TestProducerEndpointConfiguration.GetDefault(),
            "state",
            _serviceProvider);
}
