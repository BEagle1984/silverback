// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Util;

namespace Silverback.Messaging.Configuration;

/// <inheritdoc cref="IBrokerClientsInitializer" />
public abstract class BrokerClientsInitializer : IBrokerClientsInitializer
{
    private readonly ISilverbackLogger<IBrokerClientsInitializer> _logger;

    private readonly ProducerCollection _producers;

    private readonly ConsumerCollection _consumers;

    private readonly BrokerClientCollection _clients;

    /// <summary>
    ///     Initializes a new instance of the <see cref="BrokerClientsInitializer" /> class.
    /// </summary>
    /// <param name="serviceProvider">
    ///     The <see cref="IServiceProvider" /> to be used to resolve the necessary services.
    /// </param>
    /// <param name="logger">
    ///     The <see cref="ISilverbackLogger{TCategoryName}" />.
    /// </param>
    protected BrokerClientsInitializer(IServiceProvider serviceProvider, ISilverbackLogger<IBrokerClientsInitializer> logger)
    {
        // Ensure that the root service provider is used to resolve the needed service, to avoid premature disposal
        ServiceProvider = Check.NotNull(serviceProvider).GetRequiredService<RootServiceProvider>().ServiceProvider;
        _logger = Check.NotNull(logger);

        _producers = serviceProvider.GetRequiredService<ProducerCollection>();
        _consumers = serviceProvider.GetRequiredService<ConsumerCollection>();
        _clients = serviceProvider.GetRequiredService<BrokerClientCollection>();
    }

    /// <summary>
    ///     Gets the root <see cref="IServiceProvider" />.
    /// </summary>
    protected IServiceProvider ServiceProvider { get; }

    /// <inheritdoc cref="IBrokerClientsInitializer.Initialize" />
    public void Initialize() => InitializeCore();

    // The configuration is built after the user's configuration action returned, so the stack trace doesn't tell which client is not valid
    internal static TConfiguration BuildConfiguration<TConfiguration>(
        string clientName,
        IEnumerable<EndpointConfiguration> endpoints,
        Func<TConfiguration> buildFunction)
    {
        try
        {
            return buildFunction.Invoke();
        }
        catch (BrokerConfigurationException ex)
        {
            string endpointNames = string.Join(", ", endpoints.Select(endpoint => endpoint.NameForErrors).Distinct());

            throw new BrokerConfigurationException(
                $"Invalid configuration for client '{clientName}'" +
                (endpointNames.Length > 0 ? $" (endpoints: {endpointNames})" : "") +
                $". {ex.Message}",
                ex);
        }
    }

    /// <inheritdoc cref="IBrokerClientsInitializer.Initialize" />
    protected abstract void InitializeCore();

    /// <summary>
    ///     Registers the <see cref="IBrokerClient" />.
    /// </summary>
    /// <param name="client">
    ///     The <see cref="IBrokerClient" /> to be added.
    /// </param>
    /// <exception cref="InvalidOperationException">
    ///     A client with the same name has already been added.
    /// </exception>
    protected void AddClient(IBrokerClient client)
    {
        Check.NotNull(client);

        _clients.Add(client);
        _logger.LogBrokerClientCreated(client);
    }

    /// <summary>
    ///     Registers the <see cref="IProducer" />.
    /// </summary>
    /// <param name="producer">
    ///     The <see cref="IProducer" /> to be added.
    /// </param>
    /// <param name="routing">
    ///     A value indicating whether the producer endpoints must implicitly be added to the mapped outbound routes (according to the
    ///     message type).
    /// </param>
    /// <exception cref="InvalidOperationException">
    ///     A producer endpoint with the same friendly name has already been added.
    /// </exception>
    protected void AddProducer(IProducer producer, bool routing = true)
    {
        Check.NotNull(producer);

        _producers.Add(
            Check.NotNull(producer),
            routing && producer.EndpointConfiguration.MessageType != typeof(object));

        _logger.LogProducerCreated(producer);
    }

    /// <summary>
    ///     Registers the <see cref="IConsumer" />.
    /// </summary>
    /// <param name="consumer">
    ///     The <see cref="IConsumer" /> to be added.
    /// </param>
    /// <exception cref="InvalidOperationException">
    ///     A consumer with the same name, or a consumer endpoint with the same friendly name, has already been added.
    /// </exception>
    protected void AddConsumer(IConsumer consumer)
    {
        Check.NotNull(consumer);

        _consumers.Add(consumer);

        _logger.LogConsumerCreated(consumer);
    }
}
