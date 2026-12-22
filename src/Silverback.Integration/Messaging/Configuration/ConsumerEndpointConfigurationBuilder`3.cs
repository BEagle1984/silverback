// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using Silverback.Messaging.Consuming.ErrorHandling;
using Silverback.Messaging.Consuming.Filter;
using Silverback.Messaging.Encryption;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Sequences;
using Silverback.Messaging.Sequences.Batch;
using Silverback.Messaging.Sequences.Chunking;
using Silverback.Messaging.Serialization;
using Silverback.Util;

namespace Silverback.Messaging.Configuration;

/// <summary>
///     Builds the <see cref="ConsumerEndpointConfiguration" />.
/// </summary>
/// <typeparam name="TMessage">
///     The type of the messages being consumed.
/// </typeparam>
/// <typeparam name="TConfiguration">
///     The type of the configuration being built.
/// </typeparam>
/// <typeparam name="TBuilder">
///     The actual builder type.
/// </typeparam>
[SuppressMessage("Design", "CA1005:Avoid excessive parameters on generic types", Justification = "Not instantiated directly")]
public abstract partial class ConsumerEndpointConfigurationBuilder<TMessage, TConfiguration, TBuilder>
    : EndpointConfigurationBuilder<TMessage, TConfiguration, TBuilder>
    where TConfiguration : ConsumerEndpointConfiguration
    where TBuilder : ConsumerEndpointConfigurationBuilder<TMessage, TConfiguration, TBuilder>
{
    private IMessageDeserializer? _deserializer;

    private IErrorPolicy? _errorPolicy;

    private int? _batchSize;

    private TimeSpan? _batchMaxWaitTime;

    private TimeSpan? _chunkTimeout;

    private bool? _throwIfUnhandled;

    private IDecryptionSettings? _encryptionSettings;

    private bool? _allowUnboundedSequences;

    private IInboundMessageFilter? _filter;

    /// <summary>
    ///     Initializes a new instance of the <see cref="ConsumerEndpointConfigurationBuilder{TMessage,TConfiguration,TBuilder}" /> class.
    /// </summary>
    /// <param name="serviceProvider">
    ///     The <see cref="IServiceProvider" />.
    /// </param>
    /// <param name="friendlyName">
    ///     An optional friendly to be shown in the human-targeted output (e.g. logs, health checks result, etc.).
    /// </param>
    protected ConsumerEndpointConfigurationBuilder(IServiceProvider serviceProvider, string? friendlyName)
        : base(serviceProvider, friendlyName)
    {
        // Initialize default serializer according to TMessage type parameter
        if (typeof(IBinaryMessage).IsAssignableFrom(typeof(TMessage)))
            ConsumeBinaryMessages();
        else if (typeof(StringMessage).IsAssignableFrom(typeof(TMessage)))
            ConsumeStrings();
        else if (typeof(RawMessage).IsAssignableFrom(typeof(TMessage)))
            ConsumeRaw();
        else
            DeserializeJson();
    }

    /// <summary>
    ///     Specifies the error policy to be applied when an exception occurs during the processing of the consumed messages.
    /// </summary>
    /// <param name="errorPolicy">
    ///     The <see cref="IErrorPolicy" />.
    /// </param>
    /// <returns>
    ///     The endpoint builder so that additional calls can be chained.
    /// </returns>
    public TBuilder OnError(IErrorPolicy errorPolicy)
    {
        _errorPolicy = Check.NotNull(errorPolicy);
        return This;
    }

    /// <summary>
    ///     Specifies the error policy to be applied when an exception occurs during the processing of the consumed messages.
    /// </summary>
    /// <param name="errorPolicyBuilderAction">
    ///     An <see cref="Action{T}" /> that takes the <see cref="ErrorPolicyBuilder" /> and configures it.
    /// </param>
    /// <returns>
    ///     The endpoint builder so that additional calls can be chained.
    /// </returns>
    public TBuilder OnError(Action<IErrorPolicyBuilder> errorPolicyBuilderAction)
    {
        Check.NotNull(errorPolicyBuilderAction);

        ErrorPolicyBuilder errorPolicyBuilder = new();
        errorPolicyBuilderAction.Invoke(errorPolicyBuilder);

        return OnError(errorPolicyBuilder.Build());
    }

    /// <summary>
    ///     Enables batch processing.
    /// </summary>
    /// <param name="batchSize">
    ///     The number of messages to be processed in batch. Must be greater than or equal to 1.
    /// </param>
    /// <param name="maxWaitTime">
    ///     The maximum amount of time to wait for the batch to be filled, measured from its first message. After this time the batch
    ///     will be completed even if the specified <c>batchSize</c> is not reached.
    /// </param>
    /// <returns>
    ///     The endpoint builder so that additional calls can be chained.
    /// </returns>
    public TBuilder EnableBatchProcessing(int batchSize, TimeSpan? maxWaitTime = null)
    {
        if (batchSize < 1)
            throw new ArgumentOutOfRangeException(nameof(batchSize), batchSize, "batchSize must be greater than or equal to 1.");

        _batchSize = batchSize;
        _batchMaxWaitTime = maxWaitTime;

        return This;
    }

    /// <summary>
    ///     Sets the timeout after which an incomplete chunked message is discarded, measured from its latest new chunk. The default is
    ///     the one of the message broker (see <see cref="ConsumerChunkSettings.Timeout" />).
    /// </summary>
    /// <remarks>
    ///     This setting applies to the chunked messages only. Use the <c>maxWaitTime</c> parameter of the
    ///     <see cref="EnableBatchProcessing" /> method for the batches, while the custom sequences set their own timeout in their
    ///     constructor.
    /// </remarks>
    /// <param name="timeout">
    ///     The timeout. It must be greater than zero and less than or equal to <see cref="int.MaxValue" /> milliseconds.
    /// </param>
    /// <returns>
    ///     The endpoint builder so that additional calls can be chained.
    /// </returns>
    public TBuilder WithChunkTimeout(TimeSpan timeout)
    {
        _chunkTimeout = timeout;
        return This;
    }

    /// <summary>
    ///     Specifies that an exception must be thrown if no subscriber is handling the received message. This option is enabled by
    ///     default. Use the <see cref="IgnoreUnhandledMessages" /> method to disable it.
    /// </summary>
    /// <returns>
    ///     The endpoint builder so that additional calls can be chained.
    /// </returns>
    public TBuilder ThrowIfUnhandled()
    {
        _throwIfUnhandled = true;
        return This;
    }

    /// <summary>
    ///     Specifies that the message has to be silently ignored if no subscriber is handling it.
    /// </summary>
    /// <remarks>
    ///     An ignored message isn't added to the sequence it belongs to and doesn't count toward its length. A custom
    ///     <see cref="ISequenceReader" /> whose sequences are completed by their last message, or by a total length equal to the fixed number
    ///     of messages they are made of, doesn't complete a sequence whose last message (or any message, with a total length) is ignored,
    ///     which is eventually aborted as incomplete. The built-in batches, chunked messages and streams aren't affected.
    /// </remarks>
    /// <returns>
    ///     The endpoint builder so that additional calls can be chained.
    /// </returns>
    public TBuilder IgnoreUnhandledMessages()
    {
        _throwIfUnhandled = false;
        return This;
    }

    /// <summary>
    ///     Specifies that the subscribers can subscribe a stream (<see cref="IAsyncEnumerable{T}" />, <see cref="IEnumerable{T}" />,
    ///     etc.) pushed with all messages consumed from that endpoint (or partition). This setup can be used for basic stream processing,
    ///     but it's more fragile and should be used with care. Some features, like error policies, won't work as expected.
    ///     This is disabled by default.
    /// </summary>
    /// <returns>
    ///     The endpoint builder so that additional calls can be chained.
    /// </returns>
    public TBuilder AllowStreaming()
    {
        _allowUnboundedSequences = true;
        return This;
    }

    /// <inheritdoc cref="EndpointConfigurationBuilder{TMessage,TConfiguration,TBuilder}.Build" />
    public sealed override TConfiguration Build()
    {
        TConfiguration configuration = base.Build();

        configuration = configuration with
        {
            // The constructor always sets the deserializer, according to TMessage
            Deserializer = _deserializer!,
            ErrorPolicy = _errorPolicy ?? configuration.ErrorPolicy,
            Batch = _batchSize == null
                ? configuration.Batch
                : new BatchSettings
                {
                    Size = _batchSize.Value,
                    MaxWaitTime = _batchMaxWaitTime
                },
            Chunk = _chunkTimeout == null
                ? configuration.Chunk
                : new ConsumerChunkSettings
                {
                    Timeout = _chunkTimeout
                },
            ThrowIfUnhandled = _throwIfUnhandled ?? configuration.ThrowIfUnhandled,
            Encryption = _encryptionSettings ?? configuration.Encryption,
            AllowStreaming = _allowUnboundedSequences ?? configuration.AllowStreaming,
            Filter = _filter ?? configuration.Filter
        };

        configuration.Validate();

        return configuration;
    }
}
