// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Net;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Protocol;
using Silverback.Collections;
using Silverback.Util;

namespace Silverback.Messaging.Configuration.Mqtt;

/// <summary>
///     Builds the <see cref="MqttClientConfiguration" />.
/// </summary>
public partial class MqttClientConfigurationBuilder
{
    private readonly List<MqttUserProperty> _userProperties = [];

    private readonly Dictionary<string, MqttProducerEndpointConfiguration> _producerEndpoints = [];

    private readonly Dictionary<string, MqttConsumerEndpointConfiguration> _consumerEndpoints = [];

    private MqttClientConfiguration _configuration = new();

    private MqttClientTlsConfiguration _tlsConfiguration = new();

    private int? _maxDegreeOfParallelism;

    private int? _backpressureLimit;

    private TimeSpan? _acknowledgmentTimeout;

    private uint? _sessionExpiryInterval;

    /// <summary>
    ///     Initializes a new instance of the <see cref="MqttClientConfigurationBuilder" /> class.
    /// </summary>
    /// <param name="serviceProvider">
    ///     The <see cref="IServiceProvider" /> to be used to resolve the required services.
    /// </param>
    public MqttClientConfigurationBuilder(IServiceProvider serviceProvider)
    {
        ServiceProvider = Check.NotNull(serviceProvider);
    }

    /// <summary>
    ///     Gets the <see cref="IServiceProvider" /> instance to be used to resolve the required services.
    /// </summary>
    public IServiceProvider ServiceProvider { get; }

    internal IEnumerable<EndpointConfiguration> Endpoints =>
        _producerEndpoints.Values.Concat<EndpointConfiguration>(_consumerEndpoints.Values);

    /// <summary>
    ///     Adds a producer endpoint, which is a topic and its related configuration (serializer, etc.).
    /// </summary>
    /// <param name="configurationBuilderAction">
    ///     An <see cref="Action" /> that takes the <see cref="MqttClientConfigurationBuilder" /> and configures it.
    /// </param>
    /// <returns>
    ///     The <see cref="MqttClientConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientConfigurationBuilder Produce(Action<MqttProducerEndpointConfigurationBuilder<object>> configurationBuilderAction) =>
        Produce<object>(configurationBuilderAction);

    /// <summary>
    ///     Adds a producer endpoint, which is a topic and its related configuration (serializer, etc.).
    /// </summary>
    /// <param name="name">
    ///     The name is used to guarantee that a duplicated configuration is discarded and is also displayed in the logs.
    ///     By default, the name will be generated concatenating the topic name and the message type. If specified, it must not be empty.
    /// </param>
    /// <param name="configurationBuilderAction">
    ///     An <see cref="Action" /> that takes the <see cref="MqttClientConfigurationBuilder" /> and configures it.
    /// </param>
    /// <returns>
    ///     The <see cref="MqttClientConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientConfigurationBuilder Produce(string? name, Action<MqttProducerEndpointConfigurationBuilder<object>> configurationBuilderAction) =>
        Produce<object>(name, configurationBuilderAction);

    /// <summary>
    ///     Adds a producer endpoint, which is a topic and its related configuration (serializer, etc.).
    /// </summary>
    /// <typeparam name="TMessage">
    ///     The type (or base type) of the messages being produced. This is used to setup the serializer and will determine the type of the
    ///     message parameter in the nested configuration functions.
    /// </typeparam>
    /// <param name="configurationBuilderAction">
    ///     An <see cref="Action" /> that takes the <see cref="MqttClientConfigurationBuilder" /> and configures it.
    /// </param>
    /// <returns>
    ///     The <see cref="MqttClientConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientConfigurationBuilder Produce<TMessage>(Action<MqttProducerEndpointConfigurationBuilder<TMessage>> configurationBuilderAction)
        where TMessage : class =>
        Produce(null, configurationBuilderAction);

    /// <summary>
    ///     Adds a producer endpoint, which is a topic and its related configuration (serializer, etc.).
    /// </summary>
    /// <typeparam name="TMessage">
    ///     The type (or base type) of the messages being produced. This is used to setup the serializer and will determine the type of the
    ///     message parameter in the nested configuration functions.
    /// </typeparam>
    /// <param name="name">
    ///     The name is used to guarantee that a duplicated configuration is discarded and is also displayed in the logs.
    ///     By default the name will be generated concatenating the topic name and the message type. If specified, it must not be empty.
    /// </param>
    /// <param name="configurationBuilderAction">
    ///     An <see cref="Action" /> that takes the <see cref="MqttClientConfigurationBuilder" /> and configures it.
    /// </param>
    /// <returns>
    ///     The <see cref="MqttClientConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientConfigurationBuilder Produce<TMessage>(
        string? name,
        Action<MqttProducerEndpointConfigurationBuilder<TMessage>> configurationBuilderAction)
        where TMessage : class
    {
        Check.NullButNotEmpty(name);
        Check.NotNull(configurationBuilderAction);

        MqttProducerEndpointConfigurationBuilder<TMessage> builder = new(ServiceProvider, name);
        configurationBuilderAction.Invoke(builder);
        MqttProducerEndpointConfiguration endpointConfiguration = builder.Build();

        _producerEndpoints.TryAdd(name ?? $"{endpointConfiguration.RawName}|{typeof(TMessage).FullName}", endpointConfiguration);

        return this;
    }

    /// <summary>
    ///     Adds a consumer endpoint, which is a topic or a group of topics that share the same configuration (deserializer, error policies, etc.).
    /// </summary>
    /// <param name="configurationBuilderAction">
    ///     An <see cref="Action" /> that takes the <see cref="MqttClientConfigurationBuilder" /> and configures it.
    /// </param>
    /// <returns>
    ///     The <see cref="MqttClientConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientConfigurationBuilder Consume(Action<MqttConsumerEndpointConfigurationBuilder<object>> configurationBuilderAction) =>
        Consume<object>(configurationBuilderAction);

    /// <summary>
    ///     Adds a consumer endpoint, which is a topic or a group of topics that share the same configuration (deserializer, error policies, etc.).
    /// </summary>
    /// <typeparam name="TMessage">
    ///     The type (or base type) of the messages being consumed. This is used to setup the deserializer and will determine the type of the
    ///     message parameter in the nested configuration functions.
    /// </typeparam>
    /// <param name="configurationBuilderAction">
    ///     An <see cref="Action" /> that takes the <see cref="MqttClientConfigurationBuilder" /> and configures it.
    /// </param>
    /// <returns>
    ///     The <see cref="MqttClientConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientConfigurationBuilder Consume<TMessage>(Action<MqttConsumerEndpointConfigurationBuilder<TMessage>> configurationBuilderAction) =>
        Consume(null, configurationBuilderAction);

    /// <summary>
    ///     Adds a consumer endpoint, which is a topic or a group of topics that share the same configuration (deserializer, error policies, etc.).
    /// </summary>
    /// <param name="name">
    ///     The name is used to guarantee that a duplicated configuration is discarded and is also displayed in the logs.
    ///     By default, the name will be generated concatenating the topic name(s). If specified, it must not be empty.
    /// </param>
    /// <param name="configurationBuilderAction">
    ///     An <see cref="Action" /> that takes the <see cref="MqttClientConfigurationBuilder" /> and configures it.
    /// </param>
    /// <returns>
    ///     The <see cref="MqttClientConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientConfigurationBuilder Consume(
        string? name,
        Action<MqttConsumerEndpointConfigurationBuilder<object>> configurationBuilderAction) =>
        Consume<object>(name, configurationBuilderAction);

    /// <summary>
    ///     Adds a consumer endpoint, which is a topic or a group of topics that share the same configuration (deserializer, error policies, etc.).
    /// </summary>
    /// <typeparam name="TMessage">
    ///     The type (or base type) of the messages being consumed. This is used to setup the deserializer and will determine the type of the
    ///     message parameter in the nested configuration functions.
    /// </typeparam>
    /// <param name="name">
    ///     The name is used to guarantee that a duplicated configuration is discarded and is also displayed in the logs.
    ///     By default, the name will be generated concatenating the topic name(s). If specified, it must not be empty.
    /// </param>
    /// <param name="configurationBuilderAction">
    ///     An <see cref="Action" /> that takes the <see cref="MqttClientConfigurationBuilder" /> and configures it.
    /// </param>
    /// <returns>
    ///     The <see cref="MqttClientConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientConfigurationBuilder Consume<TMessage>(
        string? name,
        Action<MqttConsumerEndpointConfigurationBuilder<TMessage>> configurationBuilderAction)
    {
        Check.NullButNotEmpty(name);
        Check.NotNull(configurationBuilderAction);

        MqttConsumerEndpointConfigurationBuilder<TMessage> builder = new(ServiceProvider, name);
        configurationBuilderAction.Invoke(builder);
        MqttConsumerEndpointConfiguration endpointConfiguration = builder.Build();

        _consumerEndpoints.TryAdd(name ?? endpointConfiguration.RawName, endpointConfiguration);

        return this;
    }

    /// <summary>
    ///     Specifies the MQTT protocol version. The default is <see cref="MqttProtocolVersion.V500" />.
    /// </summary>
    /// <param name="value">
    ///     The <see cref="MqttProtocolVersion" />.
    /// </param>
    /// <returns>
    ///     The <see cref="MqttClientConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientConfigurationBuilder UseProtocolVersion(MqttProtocolVersion value)
    {
        _configuration = _configuration with { ProtocolVersion = value };
        return this;
    }

    /// <summary>
    ///     Sets the timeout which will be applied at socket level and internal operations.
    ///     The default value is the same as for sockets in .NET in general.
    /// </summary>
    /// <param name="value">
    ///     The <see cref="TimeSpan" /> representing the timeout. Must be greater than <see cref="TimeSpan.Zero" />.
    /// </param>
    /// <returns>
    ///     The <see cref="MqttClientConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public partial MqttClientConfigurationBuilder WithTimeout(TimeSpan value)
    {
        _configuration = _configuration with { Timeout = value };
        return this;
    }

    /// <summary>
    ///     Specifies that the bridge must attempt to indicate to the remote broker that it is a bridge and not an ordinary client. If successful,
    ///     this means that the loop detection will be more effective and that the retained messages will be propagated correctly. Not all brokers
    ///     support this feature, so it may be necessary to disable it if your bridge does not connect properly. This is only supported by
    ///     MQTT 3.1 and 3.1.1 and cannot be used with MQTT 5.0.
    /// </summary>
    /// <returns>
    ///     The <see cref="MqttClientConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientConfigurationBuilder EnableTryPrivate()
    {
        _configuration = _configuration with { TryPrivate = true };
        return this;
    }

    /// <summary>
    ///     Disables the <see cref="MqttClientConfiguration.TryPrivate" />.
    /// </summary>
    /// <returns>
    ///     The <see cref="MqttClientConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientConfigurationBuilder DisableTryPrivate()
    {
        _configuration = _configuration with { TryPrivate = false };
        return this;
    }

    /// <summary>
    ///     Specifies that a clean non-persistent session has to be created for this client. This is the default,
    ///     use <see cref="RequestPersistentSession" /> to switch to a persistent session.
    /// </summary>
    /// <remarks>
    ///     Discards any existing session and clears the session expiry interval. In MQTT 5.0, this sets clean start and an expiry of 0.
    /// </remarks>
    /// <returns>
    ///     The <see cref="MqttClientConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientConfigurationBuilder RequestCleanSession()
    {
        _configuration = _configuration with { CleanSession = true };
        _sessionExpiryInterval = null;
        return this;
    }

    /// <summary>
    ///     Specifies that a new session has to be created, discarding any existing session for this client.
    /// </summary>
    /// <remarks>
    ///     In MQTT 5.0, the configured session expiry interval is preserved, allowing the new session to persist after disconnect.
    ///     In earlier protocol versions, this requests a clean non-persistent session.
    /// </remarks>
    /// <returns>
    ///     The <see cref="MqttClientConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientConfigurationBuilder RequestCleanStart()
    {
        _configuration = _configuration with { CleanSession = true };
        return this;
    }

    /// <summary>
    ///     Requests a persistent session that can be resumed after reconnecting with the same client identifier.
    /// </summary>
    /// <remarks>
    ///     In MQTT 5.0, the session does not expire unless an expiry interval is explicitly configured. Any previously configured
    ///     expiry is preserved, including 0, which ends the session on disconnect. The broker can override the requested expiry.
    ///     Earlier protocol versions use a persistent session without a client-configured expiry interval.
    /// </remarks>
    /// <param name="sessionExpiryInterval">
    ///     The MQTT 5.0 session expiry interval. When omitted or 0, preserves an existing expiry or requests no expiry if none was set.
    ///     <see cref="TimeSpan.MaxValue" /> explicitly requests no expiry. Use <see cref="WithSessionExpiration" /> to explicitly set 0.
    ///     Must be nonnegative and at most 4,294,967,294 seconds, or <see cref="TimeSpan.MaxValue" />.
    /// </param>
    /// <returns>
    ///     The <see cref="MqttClientConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientConfigurationBuilder RequestPersistentSession(TimeSpan sessionExpiryInterval = default)
    {
        _configuration = _configuration with { CleanSession = false };

        if (sessionExpiryInterval != TimeSpan.Zero)
            WithSessionExpiration(sessionExpiryInterval);
        else
            _sessionExpiryInterval ??= uint.MaxValue;

        return this;
    }

    /// <summary>
    ///     Disables the keep alive mechanism. No ping packet will be sent.
    /// </summary>
    /// <returns>
    ///     The <see cref="MqttClientConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientConfigurationBuilder DisableKeepAlive()
    {
        _configuration = _configuration with { KeepAlivePeriod = TimeSpan.Zero };
        return this;
    }

    /// <summary>
    ///     Sets the maximum period that can elapse without a packet being sent to the message broker.
    ///     When this period is elapsed a ping packet will be sent to keep the connection alive. The default is 15 seconds.
    /// </summary>
    /// <param name="interval">
    ///     The maximum period that can elapse without a packet being sent. Must be greater than or equal to <see cref="TimeSpan.Zero" />.
    /// </param>
    /// <returns>
    ///     The <see cref="MqttClientConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientConfigurationBuilder SendKeepAlive(TimeSpan interval)
    {
        _configuration = _configuration with { KeepAlivePeriod = interval };
        return this;
    }

    /// <summary>
    ///     Sets the client identifier. It must be unique across all clients connected to the broker, otherwise the clients will disconnect each
    ///     other. The default is a new <see cref="Guid" /> (<c>Guid.NewGuid().ToString("N")</c>).
    /// </summary>
    /// <param name="value">
    ///     The client identifier. Must not be empty.
    /// </param>
    /// <returns>
    ///     The <see cref="MqttClientConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientConfigurationBuilder WithClientId(string value)
    {
        Check.NotNullOrEmpty(value);

        _configuration = _configuration with { ClientId = value };
        return this;
    }

    /// <summary>
    ///     Specifies the last will and testament (LWT) message to be sent when the client disconnects ungracefully.
    /// </summary>
    /// <typeparam name="TLwtMessage">
    ///     The LWT message type.
    /// </typeparam>
    /// <param name="lastWillBuilderAction">
    ///     An <see cref="Action{T}" /> that takes the <see cref="MqttLastWillMessageConfigurationBuilder{TMessage}" /> and configures it.
    /// </param>
    /// <returns>
    ///     The <see cref="MqttClientConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientConfigurationBuilder SendLastWillMessage<TLwtMessage>(Action<MqttLastWillMessageConfigurationBuilder<TLwtMessage>> lastWillBuilderAction)
    {
        Check.NotNull(lastWillBuilderAction);

        MqttLastWillMessageConfigurationBuilder<TLwtMessage> lastWillMessageConfigurationBuilder = new();
        lastWillBuilderAction.Invoke(lastWillMessageConfigurationBuilder);
        _configuration = _configuration with
        {
            WillMessage = lastWillMessageConfigurationBuilder.Build()
        };
        return this;
    }

    /// <summary>
    ///     Specifies the authentication method to be used and the associated data. This is an MQTT 5.0 feature and cannot be used with earlier
    ///     protocol versions.
    /// </summary>
    /// <param name="method">
    ///     The authentication method.
    /// </param>
    /// <param name="data">
    ///     The authentication data.
    /// </param>
    /// <returns>
    ///     The <see cref="MqttClientConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public partial MqttClientConfigurationBuilder WithEnhancedAuthentication(string? method, byte[]? data)
    {
        _configuration = _configuration with
        {
            AuthenticationMethod = method,
            AuthenticationData = data
        };
        return this;
    }

    /// <summary>
    ///     Sets the maximum number of topic aliases the server can send in the <i>PUBLISH</i> packet. The
    ///     default is 0, meaning that no alias can be sent. This is an MQTT 5.0 feature and is ignored with earlier protocol versions.
    /// </summary>
    /// <param name="topicAliasMaximum">
    ///     The maximum number of topic aliases. Must be between 0 and 65535.
    /// </param>
    /// <returns>
    ///     The <see cref="MqttClientConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientConfigurationBuilder LimitTopicAlias(int topicAliasMaximum)
    {
        Check.Range(topicAliasMaximum, 0, ushort.MaxValue);

        _configuration = _configuration with { TopicAliasMaximum = (ushort)topicAliasMaximum };
        return this;
    }

    /// <summary>
    ///     Sets the maximum packet size in byte the client will process. The default is no limit. This is an MQTT 5.0 feature and cannot be used
    ///     with earlier protocol versions.
    /// </summary>
    /// <param name="maximumPacketSize">
    ///     The maximum packet size. Must be between 1 and 4294967295.
    /// </param>
    /// <returns>
    ///     The <see cref="MqttClientConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientConfigurationBuilder LimitPacketSize(long maximumPacketSize)
    {
        Check.Range(maximumPacketSize, 1, uint.MaxValue);

        _configuration = _configuration with { MaximumPacketSize = (uint)maximumPacketSize };
        return this;
    }

    /// <summary>
    ///     Sets the maximum number of QoS 1 and QoS 2 publications that can be received and processed
    ///     concurrently. The default is the protocol default of <c>65'535</c>. This is an MQTT 5.0 feature and cannot be used with earlier
    ///     protocol versions.
    /// </summary>
    /// <param name="receiveMaximum">
    ///     The maximum number of concurrent publications. Must be between 1 and 65535.
    /// </param>
    /// <remarks>
    ///     There is no mechanism to limit the QoS 0 publications that the Server might try to send.
    /// </remarks>
    /// <returns>
    ///     The <see cref="MqttClientConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientConfigurationBuilder LimitUnacknowledgedPublications(int receiveMaximum)
    {
        Check.Range(receiveMaximum, 1, ushort.MaxValue);

        _configuration = _configuration with { ReceiveMaximum = (ushort)receiveMaximum };
        return this;
    }

    /// <summary>
    ///     Specifies that the reason string or user properties can be sent with any packet. This is usually the default. This is an MQTT 5.0 feature and is ignored with earlier protocol versions.
    /// </summary>
    /// <returns>
    ///     The <see cref="MqttClientConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientConfigurationBuilder RequestProblemInformation()
    {
        _configuration = _configuration with { RequestProblemInformation = true };
        return this;
    }

    /// <summary>
    ///     Specifies that the reason string or user properties can be sent with <i>CONNACK</i> or <i>DISCONNECT</i> packets only. This is an MQTT 5.0 feature and is ignored with earlier protocol versions.
    /// </summary>
    /// <returns>
    ///     The <see cref="MqttClientConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientConfigurationBuilder DisableProblemInformation()
    {
        _configuration = _configuration with { RequestProblemInformation = false };
        return this;
    }

    /// <summary>
    ///     Specifies that the server should return the response information in the <i>CONNACK</i> packet. This is an MQTT 5.0 feature and cannot be
    ///     used with earlier protocol versions.
    /// </summary>
    /// <returns>
    ///     The <see cref="MqttClientConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientConfigurationBuilder RequestResponseInformation()
    {
        _configuration = _configuration with { RequestResponseInformation = true };
        return this;
    }

    /// <summary>
    ///     Specifies that the server should <b>not</b> return the response information in the <i>CONNACK</i>  packet. This is usually
    ///     the default.
    /// </summary>
    /// <returns>
    ///     The <see cref="MqttClientConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientConfigurationBuilder DisableResponseInformation()
    {
        _configuration = _configuration with { RequestResponseInformation = false };
        return this;
    }

    /// <summary>
    ///     Sets how long the MQTT 5.0 session is retained after disconnect. Zero ends the session on disconnect;
    ///     <see cref="TimeSpan.MaxValue" /> requests no expiry. This setting has no effect with earlier protocol versions.
    /// </summary>
    /// <remarks>
    ///     The default is 0, unless <see cref="RequestPersistentSession" /> is used, which requests no expiry by default.
    ///     Fractional seconds are rounded up. The broker can override the requested expiry.
    /// </remarks>
    /// <param name="sessionExpiryInterval">
    ///     A nonnegative duration of at most 4,294,967,294 seconds, or <see cref="TimeSpan.MaxValue" /> for no expiry.
    /// </param>
    /// <returns>
    ///     The <see cref="MqttClientConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientConfigurationBuilder WithSessionExpiration(TimeSpan sessionExpiryInterval)
    {
        if (sessionExpiryInterval == TimeSpan.MaxValue)
        {
            _sessionExpiryInterval = uint.MaxValue;
            return this;
        }

        Check.Range(sessionExpiryInterval, TimeSpan.Zero, TimeSpan.FromSeconds(uint.MaxValue - 1));

        _sessionExpiryInterval = (uint)Math.Ceiling(sessionExpiryInterval.TotalSeconds);
        return this;
    }

    /// <summary>
    ///     Adds a user property to be sent with the <i>CONNECT</i> packet. It can be used to send connection
    ///     related properties from the client to the server. This is an MQTT 5.0 feature and cannot be used with earlier protocol versions.
    /// </summary>
    /// <param name="name">
    ///     The property name.
    /// </param>
    /// <param name="value">
    ///     The property value.
    /// </param>
    /// <returns>
    ///     The <see cref="MqttClientConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientConfigurationBuilder AddUserProperty(string name, string? value)
    {
        Check.NotNull(name);

        _userProperties.Add(new MqttUserProperty(name, value));
        return this;
    }

    /// <summary>
    ///     Sets the credential to be used to authenticate with the message broker.
    /// </summary>
    /// <param name="username">
    ///     The username.
    /// </param>
    /// <param name="password">
    ///     The user password.
    /// </param>
    /// <returns>
    ///     The <see cref="MqttClientConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientConfigurationBuilder WithCredentials(string username, string? password = null)
    {
        Check.NotNull(username);

        _configuration = _configuration with
        {
            Credentials = new MqttClientCredentials(username, password != null ? Encoding.UTF8.GetBytes(password) : null)
        };
        return this;
    }

    /// <summary>
    ///     Sets the credential to be used to authenticate with the message broker.
    /// </summary>
    /// <param name="username">
    ///     The username.
    /// </param>
    /// <param name="password">
    ///     The user password.
    /// </param>
    /// <returns>
    ///     The <see cref="MqttClientConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientConfigurationBuilder WithCredentials(string username, byte[]? password = null)
    {
        Check.NotNull(username);

        _configuration = _configuration with { Credentials = new MqttClientCredentials(username, password) };
        return this;
    }

    /// <summary>
    ///     Sets the credential to be used to authenticate with the message broker.
    /// </summary>
    /// <param name="credentialsProvider">
    ///     The <see cref="IMqttClientCredentialsProvider" />.
    /// </param>
    /// <returns>
    ///     The <see cref="MqttClientConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientConfigurationBuilder WithCredentials(IMqttClientCredentialsProvider credentialsProvider)
    {
        Check.NotNull(credentialsProvider);

        _configuration = _configuration with { Credentials = credentialsProvider };
        return this;
    }

    /// <summary>
    ///     Sets the handler to be used to handle the authentication. This is an MQTT 5.0 feature and cannot be used with earlier protocol
    ///     versions.
    /// </summary>
    /// <param name="handler">
    ///     The <see cref="IMqttEnhancedAuthenticationHandler" /> instance to be used.
    /// </param>
    /// <returns>
    ///     The <see cref="MqttClientConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientConfigurationBuilder UseEnhancedAuthenticationHandler(IMqttEnhancedAuthenticationHandler handler)
    {
        Check.NotNull(handler);

        _configuration = _configuration with { EnhancedAuthenticationHandler = handler };
        return this;
    }

    /// <summary>
    ///     Sets the handler to be used to handle the authentication. This is an MQTT 5.0 feature and cannot be used with earlier protocol
    ///     versions.
    /// </summary>
    /// <typeparam name="THandler">
    ///     The type of the <see cref="IMqttEnhancedAuthenticationHandler" /> to be used. The instance will be resolved via the
    ///     <see cref="IServiceProvider" />.
    /// </typeparam>
    /// <returns>
    ///     The <see cref="MqttClientConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientConfigurationBuilder UseEnhancedAuthenticationHandler<THandler>()
        where THandler : IMqttEnhancedAuthenticationHandler =>
        UseEnhancedAuthenticationHandler(typeof(THandler));

    /// <summary>
    ///     Sets the handler to be used to handle the authentication. This is an MQTT 5.0 feature and cannot be used with earlier protocol
    ///     versions.
    /// </summary>
    /// <param name="handlerType">
    ///     The type of the <see cref="IMqttEnhancedAuthenticationHandler" /> to be used. The instance will be resolved via the
    ///     <see cref="IServiceProvider" />.
    /// </param>
    /// <returns>
    ///     The <see cref="MqttClientConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientConfigurationBuilder UseEnhancedAuthenticationHandler(Type handlerType)
    {
        UseEnhancedAuthenticationHandler((IMqttEnhancedAuthenticationHandler)ServiceProvider.GetRequiredService(handlerType));
        return this;
    }

    /// <summary>
    ///     Specifies the URI of the MQTT server.
    /// </summary>
    /// <param name="serverUri">
    ///     The URI of the MQTT server. Must be absolute and must use one of the <c>tcp</c>, <c>mqtt</c>, <c>mqtts</c>, <c>ws</c> or
    ///     <c>wss</c> schemes.
    /// </param>
    /// <returns>
    ///     The <see cref="MqttClientConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientConfigurationBuilder ConnectTo(string serverUri)
    {
        Check.NotNullOrEmpty(serverUri);
        return ConnectTo(new Uri(serverUri, UriKind.Absolute));
    }

    /// <summary>
    ///     Specifies the URI of the MQTT server.
    /// </summary>
    /// <param name="serverUri">
    ///     The URI of the MQTT server. Must be absolute and must use one of the <c>tcp</c>, <c>mqtt</c>, <c>mqtts</c>, <c>ws</c> or
    ///     <c>wss</c> schemes.
    /// </param>
    /// <returns>
    ///     The <see cref="MqttClientConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientConfigurationBuilder ConnectTo(Uri serverUri)
    {
        Check.NotNull(serverUri);

        if (!serverUri.IsAbsoluteUri)
            throw new ArgumentException("The URI must be absolute.", nameof(serverUri));

        int port = serverUri.IsDefaultPort ? 0 : serverUri.Port;
        switch (serverUri.Scheme.ToUpperInvariant())
        {
            case "TCP":
            case "MQTT":
                ConnectViaTcp(serverUri.Host, port);
                break;
            case "MQTTS":
                // Keep the TLS settings configured before (e.g. via EnableTls)
                ConnectViaTcp(serverUri.Host, port);
                _tlsConfiguration = _tlsConfiguration with { UseTls = true };
                break;
            case "WS":
            case "WSS":
                // The credentials are set from the user info (see below): keep them out of the URI, which is logged
                ConnectViaWebSocket(
                    new UriBuilder(serverUri)
                    {
                        UserName = "",
                        Password = ""
                    }.Uri.ToString());
                break;
            default:
                throw new ArgumentException("Unexpected scheme in uri.");
        }

        if (!string.IsNullOrEmpty(serverUri.UserInfo))
        {
            // The password may contain a colon, and both parts are percent-encoded
            string[] userInfo = serverUri.UserInfo.Split(':', 2);
            string username = Uri.UnescapeDataString(userInfo[0]);
            string password = userInfo.Length > 1 ? Uri.UnescapeDataString(userInfo[1]) : "";
            WithCredentials(username, password);
        }

        return this;
    }

    /// <summary>
    ///     Specifies the TCP connection settings using the host name and an optional builder to configure additional TCP options.
    /// </summary>
    /// <param name="host">
    ///     The server host name or IP address. Must not be empty.
    /// </param>
    /// <param name="tcpConfigurationBuilderAction">
    ///     An optional action that configures the <see cref="MqttClientTcpConfigurationBuilder" />.
    /// </param>
    /// <returns>
    ///     The <see cref="MqttClientConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientConfigurationBuilder ConnectViaTcp(
        string host,
        Action<MqttClientTcpConfigurationBuilder>? tcpConfigurationBuilderAction = null) =>
        ConnectViaTcp(host, 0, tcpConfigurationBuilderAction);

    /// <summary>
    ///     Specifies the TCP connection settings using the host name, port and an optional builder to configure additional TCP options.
    /// </summary>
    /// <param name="host">
    ///     The server host name or IP address. Must not be empty.
    /// </param>
    /// <param name="port">
    ///     The server port.
    /// </param>
    /// <param name="tcpConfigurationBuilderAction">
    ///     An optional action that configures the <see cref="MqttClientTcpConfigurationBuilder" />.
    /// </param>
    /// <returns>
    ///     The <see cref="MqttClientConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientConfigurationBuilder ConnectViaTcp(
        string host,
        int port,
        Action<MqttClientTcpConfigurationBuilder>? tcpConfigurationBuilderAction = null)
    {
        Check.NotNullOrEmpty(host);

        return ConnectViaTcp(builder =>
        {
            builder.WithRemoteEndpoint(new DnsEndPoint(host, port));
            tcpConfigurationBuilderAction?.Invoke(builder);
        });
    }

    /// <summary>
    ///     Specifies the TCP connection settings using an <see cref="EndPoint" /> and an optional builder to configure additional TCP options.
    /// </summary>
    /// <param name="endpoint">
    ///     The remote endpoint.
    /// </param>
    /// <param name="tcpConfigurationBuilderAction">
    ///     An optional action that configures the <see cref="MqttClientTcpConfigurationBuilder" />.
    /// </param>
    /// <returns>
    ///     The <see cref="MqttClientConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientConfigurationBuilder ConnectViaTcp(
        EndPoint endpoint,
        Action<MqttClientTcpConfigurationBuilder>? tcpConfigurationBuilderAction = null)
    {
        Check.NotNull(endpoint);

        return ConnectViaTcp(builder =>
        {
            builder.WithRemoteEndpoint(endpoint);
            tcpConfigurationBuilderAction?.Invoke(builder);
        });
    }

    /// <summary>
    ///     Specifies the TCP connection settings using only a builder action to configure all TCP options.
    /// </summary>
    /// <param name="tcpConfigurationBuilderAction">
    ///     The action that configures the <see cref="MqttClientTcpConfigurationBuilder" />.
    /// </param>
    /// <returns>
    ///     The <see cref="MqttClientConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientConfigurationBuilder ConnectViaTcp(Action<MqttClientTcpConfigurationBuilder> tcpConfigurationBuilderAction)
    {
        Check.NotNull(tcpConfigurationBuilderAction);

        MqttClientTcpConfigurationBuilder builder = new();
        tcpConfigurationBuilderAction.Invoke(builder);

        _configuration = _configuration with { Channel = builder.Build() };
        return this;
    }

    /// <summary>
    ///     Specifies the WebSocket connection settings.
    /// </summary>
    /// <param name="uri">
    ///     The server URI. Must not be empty.
    /// </param>
    /// <param name="webSocketConfigurationBuilderAction">
    ///     The action that configures the <see cref="MqttClientWebSocketConfigurationBuilder" />.
    /// </param>
    /// <returns>
    ///     The <see cref="MqttClientConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    [SuppressMessage("Design", "CA1054:URI-like parameters should not be strings", Justification = "Declared as string in the underlying library")]
    public MqttClientConfigurationBuilder ConnectViaWebSocket(
        string uri,
        Action<MqttClientWebSocketConfigurationBuilder>? webSocketConfigurationBuilderAction = null)
    {
        Check.NotNullOrEmpty(uri);

        return ConnectViaWebSocket(builder =>
        {
            builder.WithUri(uri);
            webSocketConfigurationBuilderAction?.Invoke(builder);
        });
    }

    /// <summary>
    ///     Specifies the WebSocket connection settings.
    /// </summary>
    /// <param name="webSocketConfigurationBuilderAction">
    ///     The action that configures the <see cref="MqttClientWebSocketConfigurationBuilder" />.
    /// </param>
    /// <returns>
    ///     The <see cref="MqttClientConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientConfigurationBuilder ConnectViaWebSocket(Action<MqttClientWebSocketConfigurationBuilder> webSocketConfigurationBuilderAction)
    {
        Check.NotNull(webSocketConfigurationBuilderAction);

        MqttClientWebSocketConfigurationBuilder builder = new();
        webSocketConfigurationBuilderAction.Invoke(builder);

        _configuration = _configuration with { Channel = builder.Build() };
        return this;
    }

    /// <summary>
    ///     Specifies that TLS has to be used to encrypt the network traffic.
    /// </summary>
    /// <param name="tlsConfigurationBuilderAction">
    ///     The action that configures the <see cref="MqttClientTlsConfigurationBuilder" />.
    /// </param>
    /// <returns>
    ///     The <see cref="MqttClientConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientConfigurationBuilder EnableTls(Action<MqttClientTlsConfigurationBuilder>? tlsConfigurationBuilderAction = null)
    {
        MqttClientTlsConfigurationBuilder builder = new();
        builder.EnableTls();
        tlsConfigurationBuilderAction?.Invoke(builder);
        _tlsConfiguration = builder.Build();
        return this;
    }

    /// <summary>
    ///     Disables TLS. The network traffic will not be encrypted.
    /// </summary>
    /// <returns>
    ///     The <see cref="MqttClientConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientConfigurationBuilder DisableTls()
    {
        _tlsConfiguration = new MqttClientTlsConfiguration { UseTls = false };
        return this;
    }

    /// <summary>
    ///     Allow packet fragmentation. This is the default, use <see cref="DisablePacketFragmentation" /> to turn it off.
    /// </summary>
    /// <returns>
    ///     The <see cref="MqttClientConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientConfigurationBuilder AllowPacketFragmentation()
    {
        _configuration = _configuration with { AllowPacketFragmentation = true };
        return this;
    }

    /// <summary>
    ///     Disables packet fragmentation. This is necessary when the broker does not support it.
    /// </summary>
    /// <returns>
    ///     The <see cref="MqttClientConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientConfigurationBuilder DisablePacketFragmentation()
    {
        _configuration = _configuration with { AllowPacketFragmentation = false };
        return this;
    }

    /// <summary>
    ///     Enables parallel processing and sets the maximum number of incoming messages that can be processed concurrently.
    /// </summary>
    /// <param name="maxDegreeOfParallelism">
    ///     The maximum number of incoming messages that can be processed concurrently.
    /// </param>
    /// <returns>
    ///     The <see cref="MqttClientConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientConfigurationBuilder EnableParallelProcessing(int maxDegreeOfParallelism)
    {
        _maxDegreeOfParallelism = maxDegreeOfParallelism;
        return this;
    }

    /// <summary>
    ///     Disables parallel messages processing, setting the max degree of parallelism to 1 (default).
    /// </summary>
    /// <returns>
    ///     The <see cref="MqttClientConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientConfigurationBuilder DisableParallelProcessing()
    {
        _maxDegreeOfParallelism = 1;
        return this;
    }

    /// <summary>
    ///     Sets the maximum number of messages buffered per parallel execution, as controlled by
    ///     <see cref="MqttClientConfiguration.MaxDegreeOfParallelism" />.
    ///     Messages being processed are not included. The default limit is 2.
    /// </summary>
    /// <remarks>
    ///     The total buffer capacity per client is <paramref name="backpressureLimit" /> multiplied by
    ///     <see cref="MqttClientConfiguration.MaxDegreeOfParallelism" />.
    /// </remarks>
    /// <param name="backpressureLimit">
    ///     The maximum number of messages to buffer per parallel execution.
    /// </param>
    /// <returns>
    ///     The <see cref="MqttClientConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientConfigurationBuilder LimitBackpressure(int backpressureLimit)
    {
        _backpressureLimit = backpressureLimit;
        return this;
    }

    /// <summary>
    ///     Sets the maximum time to wait for the acknowledgment operation to complete, after which the client reconnects. The default is 30
    ///     seconds.
    /// </summary>
    /// <param name="timeout">
    ///     The maximum time to wait for the acknowledgment operation to complete. Must be greater than <see cref="TimeSpan.Zero" /> and can't
    ///     exceed 49 days.
    /// </param>
    /// <returns>
    ///     The <see cref="MqttClientConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientConfigurationBuilder WithAcknowledgmentTimeout(TimeSpan timeout)
    {
        _acknowledgmentTimeout = timeout;
        return this;
    }

    /// <summary>
    ///     Builds the <see cref="MqttClientConfiguration" /> instance.
    /// </summary>
    /// <returns>
    ///     The <see cref="MqttClientConfiguration" />.
    /// </returns>
    /// <exception cref="BrokerConfigurationException">
    ///     The configuration is not valid.
    /// </exception>
    public MqttClientConfiguration Build()
    {
        _configuration = _configuration with
        {
            UserProperties = _userProperties.AsValueReadOnlyCollection(),
            ProducerEndpoints = _producerEndpoints.Values.AsValueReadOnlyCollection(),
            ConsumerEndpoints = _consumerEndpoints.Values.AsValueReadOnlyCollection(),
            Callbacks = _callbacks.GetRegistrations().AsValueReadOnlyCollection()
        };

        switch (_configuration.Channel)
        {
            case MqttClientTcpConfiguration tcpChannel:
                _configuration = _configuration with
                {
                    Channel = EnsureTcpPort(
                        tcpChannel with
                        {
                            Tls = _tlsConfiguration
                        })
                };
                break;
            case MqttClientWebSocketConfiguration webSocketChannel:
                _configuration = _configuration with
                {
                    Channel = webSocketChannel with
                    {
                        Tls = _tlsConfiguration
                    }
                };
                break;
        }

        _configuration = _configuration with
        {
            MaxDegreeOfParallelism = _maxDegreeOfParallelism ?? _configuration.MaxDegreeOfParallelism,
            BackpressureLimit = _backpressureLimit ?? _configuration.BackpressureLimit,
            AcknowledgmentTimeout = _acknowledgmentTimeout ?? _configuration.AcknowledgmentTimeout,
            SessionExpiryInterval = _configuration.ProtocolVersion >= MqttProtocolVersion.V500 ? _sessionExpiryInterval ?? 0 : 0
        };

        _configuration.Validate();

        return _configuration;
    }

    private static MqttClientTcpConfiguration EnsureTcpPort(MqttClientTcpConfiguration tcpChannel) =>
        tcpChannel.RemoteEndpoint switch
        {
            DnsEndPoint { Port: 0 } dnsEndPoint => tcpChannel with
            {
                RemoteEndpoint = new DnsEndPoint(dnsEndPoint.Host, tcpChannel.Tls.UseTls ? MqttPorts.Secure : MqttPorts.Default)
            },
            IPEndPoint { Port: 0 } ipEndPoint => tcpChannel with
            {
                RemoteEndpoint = new IPEndPoint(ipEndPoint.Address, tcpChannel.Tls.UseTls ? MqttPorts.Secure : MqttPorts.Default)
            },
            _ => tcpChannel
        };
}
