// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using NSubstitute;
using Silverback.Messaging.Headers;

namespace Silverback.Tests.Integration.Mqtt.TestTypes;

public static class MqttServiceProviderHelper
{
    /// <summary>
    ///     Creates a substitute providing the services needed to create an <c>MqttConsumer</c>.
    /// </summary>
    /// <param name="customHeadersMappings">
    ///     The custom header names. By default, no header is renamed.
    /// </param>
    /// <returns>
    ///     The <see cref="IServiceProvider" />.
    /// </returns>
    public static IServiceProvider GetSubstitute(ICustomHeadersMappings? customHeadersMappings = null)
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetSubstitute();
        serviceProvider.GetService(typeof(ICustomHeadersMappings))
            .Returns(customHeadersMappings ?? Substitute.For<ICustomHeadersMappings>());

        return serviceProvider;
    }
}
