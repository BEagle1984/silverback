// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using Shouldly;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Sequences.Chunking;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Sequences.Chunking;

public class ChunkHeadersTests
{
    [Fact]
    public void Read_ShouldReadHeaders()
    {
        MessageHeaderCollection headers = new()
        {
            { "x-chunk-index", "2" },
            { "x-chunk-count", "3" },
            { "x-chunk-last", "true" }
        };

        ChunkHeaders.Read(headers).ShouldBe(new ChunkHeaders(2, 3, true));
    }

    [Fact]
    public void Read_ShouldReturnNullIndexAndCount_WhenHeadersAreMissing() =>
        ChunkHeaders.Read([]).ShouldBe(new ChunkHeaders(null, null, false));

    [Theory]
    [InlineData(null, 3, false, false)]
    [InlineData(0, 3, false, true)]
    [InlineData(2, 3, true, true)]
    [InlineData(0, null, false, true)]
    [InlineData(1, null, true, true)]
    [InlineData(0, null, true, false)]
    [InlineData(0, 1, false, false)]
    [InlineData(0, 1, true, false)]
    [InlineData(0, 0, false, false)]
    [InlineData(0, 2, true, false)]
    public void IsPartOfMessage_ShouldReturnFalse_WhenMessageIsNotChunkedOrHasSingleChunk(
        int? index,
        int? count,
        bool isLast,
        bool expectedResult) =>
        new ChunkHeaders(index, count, isLast).IsPartOfMessage.ShouldBe(expectedResult);
}
