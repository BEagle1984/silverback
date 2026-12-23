// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Sequences;

namespace Silverback.Tests.Integration.E2E.TestTypes;

public sealed class TripletSequence : Sequence
{
    public TripletSequence(string sequenceId, ConsumerPipelineContext context)
        : base(sequenceId, context)
    {
        TotalLength = 3;
    }
}
