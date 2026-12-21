// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Diagnostics.CodeAnalysis;
using Silverback.Messaging.Broker;
using Silverback.Tests.Types;

namespace Silverback.Tests.Integration.TestTypes;

// A consumer whose commit implicitly commits the previous messages, like Kafka (public, to be substituted)
[SuppressMessage("ReSharper", "ClassNeverInstantiated.Global", Justification = "Substituted")]
public abstract class CumulativeCommitConsumer : RequestHandlingConsumer, ICumulativeCommitConsumer;
