// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Diagnostics.CodeAnalysis;

namespace Silverback.Messaging.Broker.Callbacks;

/// <summary>
///     The marker interface implemented by the interfaces declaring the callbacks for the Kafka clients, both consumers and producers.
/// </summary>
[SuppressMessage("Design", "CA1040:Avoid empty interfaces", Justification = "Marker interface")]
public interface IKafkaClientCallback;
