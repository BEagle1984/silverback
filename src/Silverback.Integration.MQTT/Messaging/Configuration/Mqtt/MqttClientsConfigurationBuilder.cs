// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using MQTTnet;
using MQTTnet.Formatter;
using Silverback.Util;

namespace Silverback.Messaging.Configuration.Mqtt;

/// <summary>
///     Configures the MQTT clients building the <see cref="MqttClientConfiguration" />.
/// </summary>
public sealed partial class MqttClientsConfigurationBuilder
{
    private readonly MergeableActionCollection<MqttClientConfigurationBuilder> _configurationActions = [];

    private readonly List<Action<MqttClientConfigurationBuilder>> _sharedConfigurationActions = [];

    /// <summary>
    ///     Adds an MQTT client.
    /// </summary>
    /// <param name="configurationBuilderAction">
    ///     An <see cref="Action" /> that takes the <see cref="MqttClientConfigurationBuilder" /> and configures it.
    /// </param>
    /// <returns>
    ///     The <see cref="MqttClientsConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientsConfigurationBuilder AddClient(Action<MqttClientConfigurationBuilder> configurationBuilderAction) =>
        AddClient(Guid.NewGuid().ToString(), configurationBuilderAction);

    /// <summary>
    ///     Adds an MQTT client or updates its configuration if a client with the same name already exists.
    /// </summary>
    /// <param name="name">
    ///     The producer name, used to merge the configuration with the existing one. Must not be empty.
    /// </param>
    /// <param name="configurationBuilderAction">
    ///     An <see cref="Action" /> that takes the <see cref="MqttClientConfigurationBuilder" /> and configures it.
    /// </param>
    /// <returns>
    ///     The <see cref="MqttClientsConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientsConfigurationBuilder AddClient(string name, Action<MqttClientConfigurationBuilder> configurationBuilderAction)
    {
        Check.NotNullOrEmpty(name);
        Check.NotNull(configurationBuilderAction);

        _configurationActions.AddOrAppend(name, configurationBuilderAction);

        return this;
    }

    /// <summary>
    ///     Specifies the MQTT protocol version. The default is <see cref="MqttProtocolVersion.V500" />.
    /// </summary>
    /// <param name="value">
    ///     The <see cref="MqttProtocolVersion" />.
    /// </param>
    /// <returns>
    ///     The <see cref="MqttClientsConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientsConfigurationBuilder UseProtocolVersion(MqttProtocolVersion value)
    {
        _sharedConfigurationActions.Add(builder => builder.UseProtocolVersion(value));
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
    ///     The <see cref="MqttClientsConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public partial MqttClientsConfigurationBuilder WithTimeout(TimeSpan value)
    {
        _sharedConfigurationActions.Add(builder => builder.WithTimeout(value));
        return this;
    }

    /// <summary>
    ///     Specifies that the bridge must attempt to indicate to the remote broker that it is a bridge and not an ordinary client. If successful,
    ///     this means that the loop detection will be more effective and that the retained messages will be propagated correctly. Not all brokers
    ///     support this feature, so it may be necessary to disable it if your bridge does not connect properly. This is only supported by
    ///     MQTT 3.1 and 3.1.1 and cannot be used with MQTT 5.0.
    /// </summary>
    /// <returns>
    ///     The <see cref="MqttClientsConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientsConfigurationBuilder EnableTryPrivate()
    {
        _sharedConfigurationActions.Add(builder => builder.EnableTryPrivate());
        return this;
    }

    /// <summary>
    ///     Disables the <see cref="MqttClientConfiguration.TryPrivate" />.
    /// </summary>
    /// <returns>
    ///     The <see cref="MqttClientsConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientsConfigurationBuilder DisableTryPrivate()
    {
        _sharedConfigurationActions.Add(builder => builder.DisableTryPrivate());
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
    ///     The <see cref="MqttClientsConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientsConfigurationBuilder RequestCleanSession()
    {
        _sharedConfigurationActions.Add(builder => builder.RequestCleanSession());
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
    ///     The <see cref="MqttClientsConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientsConfigurationBuilder RequestCleanStart()
    {
        _sharedConfigurationActions.Add(builder => builder.RequestCleanStart());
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
    /// <returns>
    ///     The <see cref="MqttClientsConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientsConfigurationBuilder RequestPersistentSession()
    {
        _sharedConfigurationActions.Add(builder => builder.RequestPersistentSession());
        return this;
    }

    /// <summary>
    ///     Disables the keep alive mechanism. No ping packet will be sent.
    /// </summary>
    /// <returns>
    ///     The <see cref="MqttClientsConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientsConfigurationBuilder DisableKeepAlive()
    {
        _sharedConfigurationActions.Add(builder => builder.DisableKeepAlive());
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
    ///     The <see cref="MqttClientsConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientsConfigurationBuilder SendKeepAlive(TimeSpan interval)
    {
        _sharedConfigurationActions.Add(builder => builder.SendKeepAlive(interval));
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
    ///     The <see cref="MqttClientsConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientsConfigurationBuilder SendLastWillMessage<TLwtMessage>(Action<MqttLastWillMessageConfigurationBuilder<TLwtMessage>> lastWillBuilderAction)
    {
        Check.NotNull(lastWillBuilderAction);

        _sharedConfigurationActions.Add(builder => builder.SendLastWillMessage(lastWillBuilderAction));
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
    ///     The <see cref="MqttClientsConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public partial MqttClientsConfigurationBuilder WithEnhancedAuthentication(string? method, byte[]? data)
    {
        _sharedConfigurationActions.Add(builder => builder.WithEnhancedAuthentication(method, data));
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
    ///     The <see cref="MqttClientsConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientsConfigurationBuilder LimitTopicAlias(int topicAliasMaximum)
    {
        _sharedConfigurationActions.Add(builder => builder.LimitTopicAlias(topicAliasMaximum));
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
    ///     The <see cref="MqttClientsConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientsConfigurationBuilder LimitPacketSize(long maximumPacketSize)
    {
        _sharedConfigurationActions.Add(builder => builder.LimitPacketSize(maximumPacketSize));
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
    ///     The <see cref="MqttClientsConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientsConfigurationBuilder LimitUnacknowledgedPublications(int receiveMaximum)
    {
        _sharedConfigurationActions.Add(builder => builder.LimitUnacknowledgedPublications(receiveMaximum));
        return this;
    }

    /// <summary>
    ///     Specifies that the reason string or user properties can be sent with any packet. This is usually the default. This is an MQTT 5.0 feature and is ignored with earlier protocol versions.
    /// </summary>
    /// <returns>
    ///     The <see cref="MqttClientsConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientsConfigurationBuilder RequestProblemInformation()
    {
        _sharedConfigurationActions.Add(builder => builder.RequestProblemInformation());
        return this;
    }

    /// <summary>
    ///     Specifies that the reason string or user properties can be sent with <i>CONNACK</i> or <i>DISCONNECT</i> packets only. This is an MQTT 5.0 feature and is ignored with earlier protocol versions.
    /// </summary>
    /// <returns>
    ///     The <see cref="MqttClientsConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientsConfigurationBuilder DisableProblemInformation()
    {
        _sharedConfigurationActions.Add(builder => builder.DisableProblemInformation());
        return this;
    }

    /// <summary>
    ///     Specifies that the server should return the response information in the <i>CONNACK</i> packet. This is an MQTT 5.0 feature and cannot be
    ///     used with earlier protocol versions.
    /// </summary>
    /// <returns>
    ///     The <see cref="MqttClientsConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientsConfigurationBuilder RequestResponseInformation()
    {
        _sharedConfigurationActions.Add(builder => builder.RequestResponseInformation());
        return this;
    }

    /// <summary>
    ///     Specifies that the server should <b>not</b> return the response information in the <i>CONNACK</i>  packet. This is usually
    ///     the default.
    /// </summary>
    /// <returns>
    ///     The <see cref="MqttClientsConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientsConfigurationBuilder DisableResponseInformation()
    {
        _sharedConfigurationActions.Add(builder => builder.DisableResponseInformation());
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
    ///     The <see cref="MqttClientsConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientsConfigurationBuilder WithSessionExpiration(TimeSpan sessionExpiryInterval)
    {
        _sharedConfigurationActions.Add(builder => builder.WithSessionExpiration(sessionExpiryInterval));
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
    ///     The <see cref="MqttClientsConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientsConfigurationBuilder AddUserProperty(string name, string? value)
    {
        Check.NotNull(name);

        _sharedConfigurationActions.Add(builder => builder.AddUserProperty(name, value));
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
    ///     The <see cref="MqttClientsConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientsConfigurationBuilder WithCredentials(string username, string? password = null)
    {
        Check.NotNull(username);

        _sharedConfigurationActions.Add(builder => builder.WithCredentials(username, password));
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
    ///     The <see cref="MqttClientsConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientsConfigurationBuilder WithCredentials(string username, byte[]? password = null)
    {
        Check.NotNull(username);

        _sharedConfigurationActions.Add(builder => builder.WithCredentials(username, password));
        return this;
    }

    /// <summary>
    ///     Sets the credential to be used to authenticate with the message broker.
    /// </summary>
    /// <param name="credentialsProvider">
    ///     The <see cref="IMqttClientCredentialsProvider" />.
    /// </param>
    /// <returns>
    ///     The <see cref="MqttClientsConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientsConfigurationBuilder WithCredentials(IMqttClientCredentialsProvider credentialsProvider)
    {
        Check.NotNull(credentialsProvider);

        _sharedConfigurationActions.Add(builder => builder.WithCredentials(credentialsProvider));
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
    ///     The <see cref="MqttClientsConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientsConfigurationBuilder UseEnhancedAuthenticationHandler(IMqttEnhancedAuthenticationHandler handler)
    {
        Check.NotNull(handler);

        _sharedConfigurationActions.Add(builder => builder.UseEnhancedAuthenticationHandler(handler));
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
    ///     The <see cref="MqttClientsConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientsConfigurationBuilder UseEnhancedAuthenticationHandler<THandler>()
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
    ///     The <see cref="MqttClientsConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientsConfigurationBuilder UseEnhancedAuthenticationHandler(Type handlerType)
    {
        _sharedConfigurationActions.Add(builder => builder.UseEnhancedAuthenticationHandler(handlerType));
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
    ///     The <see cref="MqttClientsConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientsConfigurationBuilder ConnectTo(string serverUri)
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
    ///     The <see cref="MqttClientsConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientsConfigurationBuilder ConnectTo(Uri serverUri)
    {
        Check.NotNull(serverUri);

        _sharedConfigurationActions.Add(builder => builder.ConnectTo(serverUri));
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
    ///     The <see cref="MqttClientsConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientsConfigurationBuilder ConnectViaTcp(
        string host,
        Action<MqttClientTcpConfigurationBuilder>? tcpConfigurationBuilderAction = null)
    {
        Check.NotNullOrEmpty(host);

        _sharedConfigurationActions.Add(builder => builder.ConnectViaTcp(host, tcpConfigurationBuilderAction));
        return this;
    }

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
    ///     The <see cref="MqttClientsConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientsConfigurationBuilder ConnectViaTcp(
        string host,
        int port,
        Action<MqttClientTcpConfigurationBuilder>? tcpConfigurationBuilderAction = null)
    {
        Check.NotNullOrEmpty(host);

        _sharedConfigurationActions.Add(builder => builder.ConnectViaTcp(host, port, tcpConfigurationBuilderAction));
        return this;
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
    ///     The <see cref="MqttClientsConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientsConfigurationBuilder ConnectViaTcp(EndPoint endpoint, Action<MqttClientTcpConfigurationBuilder>? tcpConfigurationBuilderAction = null)
    {
        Check.NotNull(endpoint);

        _sharedConfigurationActions.Add(builder => builder.ConnectViaTcp(endpoint, tcpConfigurationBuilderAction));
        return this;
    }

    /// <summary>
    ///     Specifies the TCP connection settings using only a builder action to configure all TCP options.
    /// </summary>
    /// <param name="tcpConfigurationBuilderAction">
    ///     The action that configures the <see cref="MqttClientTcpConfigurationBuilder" />.
    /// </param>
    /// <returns>
    ///     The <see cref="MqttClientsConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientsConfigurationBuilder ConnectViaTcp(Action<MqttClientTcpConfigurationBuilder> tcpConfigurationBuilderAction)
    {
        Check.NotNull(tcpConfigurationBuilderAction);

        _sharedConfigurationActions.Add(builder => builder.ConnectViaTcp(tcpConfigurationBuilderAction));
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
    ///     The <see cref="MqttClientsConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    [SuppressMessage("Design", "CA1054:URI-like parameters should not be strings", Justification = "Declared as string in the underlying library")]
    public MqttClientsConfigurationBuilder ConnectViaWebSocket(
        string uri,
        Action<MqttClientWebSocketConfigurationBuilder>? webSocketConfigurationBuilderAction = null)
    {
        Check.NotNull(uri);

        _sharedConfigurationActions.Add(builder => builder.ConnectViaWebSocket(uri, webSocketConfigurationBuilderAction));
        return this;
    }

    /// <summary>
    ///     Specifies the WebSocket connection settings.
    /// </summary>
    /// <param name="webSocketConfigurationBuilderAction">
    ///     The action that configures the <see cref="MqttClientWebSocketConfigurationBuilder" />.
    /// </param>
    /// <returns>
    ///     The <see cref="MqttClientsConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientsConfigurationBuilder ConnectViaWebSocket(Action<MqttClientWebSocketConfigurationBuilder> webSocketConfigurationBuilderAction)
    {
        Check.NotNull(webSocketConfigurationBuilderAction);

        _sharedConfigurationActions.Add(builder => builder.ConnectViaWebSocket(webSocketConfigurationBuilderAction));
        return this;
    }

    /// <summary>
    ///     Specifies that TLS has to be used to encrypt the network traffic.
    /// </summary>
    /// <param name="tlsConfigurationBuilderAction">
    ///     The action that configures the <see cref="MqttClientTlsConfigurationBuilder" />.
    /// </param>
    /// <returns>
    ///     The <see cref="MqttClientsConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientsConfigurationBuilder EnableTls(Action<MqttClientTlsConfigurationBuilder>? tlsConfigurationBuilderAction = null)
    {
        _sharedConfigurationActions.Add(builder => builder.EnableTls(tlsConfigurationBuilderAction));
        return this;
    }

    /// <summary>
    ///     Disables TLS. The network traffic will not be encrypted.
    /// </summary>
    /// <returns>
    ///     The <see cref="MqttClientsConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientsConfigurationBuilder DisableTls()
    {
        _sharedConfigurationActions.Add(builder => builder.DisableTls());
        return this;
    }

    /// <summary>
    ///     Allow packet fragmentation. This is the default, use <see cref="DisablePacketFragmentation" /> to turn it off.
    /// </summary>
    /// <returns>
    ///     The <see cref="MqttClientsConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientsConfigurationBuilder AllowPacketFragmentation()
    {
        _sharedConfigurationActions.Add(builder => builder.AllowPacketFragmentation());
        return this;
    }

    /// <summary>
    ///     Disables packet fragmentation. This is necessary when the broker does not support it.
    /// </summary>
    /// <returns>
    ///     The <see cref="MqttClientsConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientsConfigurationBuilder DisablePacketFragmentation()
    {
        _sharedConfigurationActions.Add(builder => builder.DisablePacketFragmentation());
        return this;
    }

    /// <summary>
    ///     Enables parallel processing and sets the maximum number of incoming message that can be processed concurrently.
    /// </summary>
    /// <param name="maxDegreeOfParallelism">
    ///     The maximum number of incoming message that can be processed concurrently.
    /// </param>
    /// <returns>
    ///     The <see cref="MqttClientsConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientsConfigurationBuilder EnableParallelProcessing(int maxDegreeOfParallelism)
    {
        _sharedConfigurationActions.Add(builder => builder.EnableParallelProcessing(maxDegreeOfParallelism));
        return this;
    }

    /// <summary>
    ///     Disables parallel messages processing, setting the max degree of parallelism to 1 (default).
    /// </summary>
    /// <returns>
    ///     The <see cref="MqttClientsConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientsConfigurationBuilder DisableParallelProcessing()
    {
        _sharedConfigurationActions.Add(builder => builder.DisableParallelProcessing());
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
    ///     The <see cref="MqttClientsConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientsConfigurationBuilder LimitBackpressure(int backpressureLimit)
    {
        _sharedConfigurationActions.Add(builder => builder.LimitBackpressure(backpressureLimit));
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
    ///     The <see cref="MqttClientsConfigurationBuilder" /> so that additional calls can be chained.
    /// </returns>
    public MqttClientsConfigurationBuilder WithAcknowledgmentTimeout(TimeSpan timeout)
    {
        _sharedConfigurationActions.Add(builder => builder.WithAcknowledgmentTimeout(timeout));
        return this;
    }

    internal MergeableActionCollection<MqttClientConfigurationBuilder> GetConfigurationActions()
    {
        // Prepending in reverse preserves the order in which shared settings were configured
        for (int index = _sharedConfigurationActions.Count - 1; index >= 0; index--)
        {
            Action<MqttClientConfigurationBuilder> sharedAction = _sharedConfigurationActions[index];
            _configurationActions.PrependToAll(builder => InvokeSharedAction(sharedAction, builder));
        }

        return _configurationActions;
    }

    // The shared actions are invoked after the user's configuration action returned, so the stack trace doesn't lead to the wrong value
    private static void InvokeSharedAction(Action<MqttClientConfigurationBuilder> sharedAction, MqttClientConfigurationBuilder builder)
    {
        try
        {
            sharedAction.Invoke(builder);
        }
        catch (ArgumentException ex)
        {
            throw new BrokerConfigurationException($"Invalid configuration shared by the MQTT clients. {ex.Message}", ex);
        }
    }
}
