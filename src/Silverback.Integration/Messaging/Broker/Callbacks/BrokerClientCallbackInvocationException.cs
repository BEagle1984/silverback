// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Diagnostics.CodeAnalysis;

namespace Silverback.Messaging.Broker.Callbacks;

/// <summary>
///     The exception that wraps the exception thrown by a broker callback, when creating its handlers, or when disposing the services of a
///     synchronous one.
/// </summary>
[ExcludeFromCodeCoverage(Justification = "Exception type: its throw sites are measured in the code that throws it")]
public class BrokerClientCallbackInvocationException : SilverbackException
{
    /// <summary>
    ///     Initializes a new instance of the <see cref="BrokerClientCallbackInvocationException" /> class.
    /// </summary>
    public BrokerClientCallbackInvocationException()
    {
    }

    /// <summary>
    ///     Initializes a new instance of the <see cref="BrokerClientCallbackInvocationException" /> class with the
    ///     specified message.
    /// </summary>
    /// <param name="message">
    ///     The exception message.
    /// </param>
    public BrokerClientCallbackInvocationException(string message)
        : base(message)
    {
    }

    /// <summary>
    ///     Initializes a new instance of the <see cref="BrokerClientCallbackInvocationException" /> class with the
    ///     specified message and inner exception.
    /// </summary>
    /// <param name="message">
    ///     The exception message.
    /// </param>
    /// <param name="innerException">
    ///     The inner exception.
    /// </param>
    public BrokerClientCallbackInvocationException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
