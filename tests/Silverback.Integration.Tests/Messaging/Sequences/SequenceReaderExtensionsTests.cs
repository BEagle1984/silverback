// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Threading.Tasks;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Sequences;
using Silverback.Messaging.Sequences.Batch;
using Silverback.Messaging.Sequences.Chunking;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Sequences;

public class SequenceReaderExtensionsTests
{
    [Fact]
    public void IsCustom_ShouldReturnFalse_WhenReaderIsBuiltIn()
    {
        new ChunkSequenceReader().IsCustom().ShouldBeFalse();
        new BatchSequenceReader().IsCustom().ShouldBeFalse();
    }

    [Fact]
    public void IsCustom_ShouldReturnTrue_WhenReaderIsNotBuiltIn()
    {
        Substitute.For<ISequenceReader>().IsCustom().ShouldBeTrue();
        new DerivedChunkSequenceReader().IsCustom().ShouldBeTrue();
    }

    private sealed class DerivedChunkSequenceReader : ChunkSequenceReader
    {
        public override ValueTask<bool> CanHandleAsync(ConsumerPipelineContext context) => ValueTask.FromResult(false);
    }
}
