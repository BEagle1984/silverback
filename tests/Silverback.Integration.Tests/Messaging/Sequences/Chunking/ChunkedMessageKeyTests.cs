// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using Shouldly;
using Silverback.Messaging.Sequences.Chunking;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Sequences.Chunking;

public class ChunkedMessageKeyTests
{
    [Theory]
    [InlineData("key", "chunk-key")]
    [InlineData("", "chunk-")]
    [InlineData(null, "chunk-[no-key]")]
    public void SequenceId_ShouldBeBasedOnKey(string? key, string expectedSequenceId) =>
        new ChunkedMessageKey("source", key).SequenceId.ShouldBe(expectedSequenceId);
}
