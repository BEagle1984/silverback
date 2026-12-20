// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using Silverback.Messaging.Configuration;
using Silverback.Messaging.Messages;
using Silverback.Util;

namespace Silverback.Messaging.Producing.EndpointResolvers;

/// <summary>
///     Statically resolves to the same destination endpoint (e.g. the target topic and partition) for every message being produced.
/// </summary>
/// <typeparam name="TEndpoint">
///     The type of the endpoint being resolved.
/// </typeparam>
/// <typeparam name="TConfiguration">
///     The type of the endpoint configuration.
/// </typeparam>
public abstract class StaticProducerEndpointResolver<TEndpoint, TConfiguration> : IStaticProducerEndpointResolver<TEndpoint>
    where TEndpoint : ProducerEndpoint
    where TConfiguration : ProducerEndpointConfiguration
{
    private TEndpoint? _endpoint;

    /// <summary>
    ///     Initializes a new instance of the <see cref="StaticProducerEndpointResolver{TEndpoint, TConfiguration}" /> class.
    /// </summary>
    /// <param name="rawName">
    ///     The raw endpoint name that can be used as <see cref="EndpointConfiguration.RawName" />. Must not be empty.
    /// </param>
    protected StaticProducerEndpointResolver(string rawName)
    {
        RawName = Check.NotNullOrEmpty(rawName);
    }

    /// <inheritdoc cref="IProducerEndpointResolver.RawName" />
    public string RawName { get; }

    /// <inheritdoc cref="IStaticProducerEndpointResolver.GetEndpoint(ProducerEndpointConfiguration)" />
    public ProducerEndpoint GetEndpoint(ProducerEndpointConfiguration configuration) =>
        GetEndpoint((TConfiguration)configuration);

    /// <inheritdoc cref="IProducerEndpointResolver.GetEndpoint" />
    public ProducerEndpoint GetEndpoint(IOutboundEnvelope envelope) =>
        GetEndpoint((TConfiguration)Check.NotNull(envelope).EndpointConfiguration);

    /// <inheritdoc cref="IStaticProducerEndpointResolver.GetEndpoint(ProducerEndpointConfiguration)" />
    public TEndpoint GetEndpoint(TConfiguration configuration) =>
        _endpoint ??= GetEndpointCore(configuration);

    /// <inheritdoc cref="IStaticProducerEndpointResolver.GetEndpoint(ProducerEndpointConfiguration)" />
    /// <remarks>
    ///     This method will be called once and the result will be cached.
    /// </remarks>
    protected abstract TEndpoint GetEndpointCore(TConfiguration configuration);
}
