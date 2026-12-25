// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Silverback.Messaging.Broker;
using Silverback.Util;

namespace Silverback.Testing;

/// <inheritdoc cref="ITestingHelper" />
public abstract partial class TestingHelper : ITestingHelper
{
    private readonly ILogger _logger;

    private readonly OutboxTestingHelper _outboxHelper;

    private readonly IConsumerCollection? _consumers;

    private readonly IProducerCollection? _producers;

    /// <summary>
    ///     Initializes a new instance of the <see cref="TestingHelper" /> class.
    /// </summary>
    /// <param name="serviceProvider">
    ///     The <see cref="IServiceProvider" />.
    /// </param>
    /// <param name="logger">
    ///     The <see cref="ILogger{TCategoryName}" />.
    /// </param>
    protected TestingHelper(
        IServiceProvider serviceProvider,
        ILogger<TestingHelper> logger)
    {
        Check.NotNull(serviceProvider);
        _logger = logger;

        Spy = serviceProvider.GetService<IIntegrationSpy>();
        _outboxHelper = new OutboxTestingHelper(serviceProvider, logger);
        _consumers = serviceProvider.GetService<IConsumerCollection>();
        _producers = serviceProvider.GetService<IProducerCollection>();
    }

    /// <inheritdoc cref="ITestingHelper.Spy" />
    public IIntegrationSpy Spy => field ?? throw new InvalidOperationException(
        "The IIntegrationSpy couldn't be resolved. " +
        "Register it calling AddIntegrationSpy or AddIntegrationSpyAndSubscriber.");

    /// <inheritdoc cref="ITestingHelper.Outbox" />
    public IOutboxTestingHelper Outbox => _outboxHelper;

    /// <summary>
    ///     Resolves the raw name (topic/queue name) of the specified endpoint. If the endpoint is not found in the producers or consumers
    ///     configurations an <see cref="InvalidOperationException" /> is thrown.
    /// </summary>
    /// <param name="endpointName">
    ///     The endpoint name. It could be either the friendly name or the raw name, which isn't the topic name if the endpoint has a static
    ///     partition or, for a consumer endpoint, subscribes multiple topics or a shared subscription.
    /// </param>
    /// <returns>
    ///     The raw name (topic/queue).
    /// </returns>
    /// <exception cref="InvalidOperationException">
    ///     No producer or consumer endpoint matches the specified <paramref name="endpointName" />.
    /// </exception>
    protected string GetEndpointRawName(string endpointName) =>
        GetProducerEndpointConfiguration(endpointName)?.RawName ??
        GetConsumerEndpointConfiguration(endpointName)?.RawName ??
        throw new InvalidOperationException($"Endpoint '{endpointName}' not found.");
}
