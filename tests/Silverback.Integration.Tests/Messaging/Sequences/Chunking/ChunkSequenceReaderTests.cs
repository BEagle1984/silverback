// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.IO;
using System.Threading.Tasks;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Sequences;
using Silverback.Messaging.Sequences.Chunking;
using Silverback.Messaging.Sequences.Unbounded;
using Silverback.Tests.Types;
using Silverback.Util;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Sequences.Chunking;

public sealed class ChunkSequenceReaderTests : IDisposable
{
    private readonly ISequenceStore _sequenceStore =
        new SequenceStore(new SilverbackLoggerSubstitute<SequenceStore>());

    [Fact]
    public async Task CanHandle_ShouldReturnTrue_WhenAllHeadersWithCountAreSet()
    {
        InboundEnvelope envelope = new(
            new MemoryStream(BytesUtil.GetRandomBytes(10)),
            new MessageHeaderCollection
            {
                { DefaultMessageHeaders.ChunkIndex, "0" },
                { DefaultMessageHeaders.ChunksCount, "4" }
            },
            new TestConsumerEndpointConfiguration("test").GetDefaultEndpoint(),
            Substitute.For<IConsumer>(),
            new TestOffset());

        ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(
            envelope,
            sequenceStore: _sequenceStore);

        bool result = await new ChunkSequenceReader().CanHandleAsync(context);

        result.ShouldBeTrue();
    }

    [Fact]
    public async Task CanHandle_ShouldReturnTrue_WhenAllHeadersWithIsLastChunkAreSet()
    {
        InboundEnvelope envelope = new(
            new MemoryStream(BytesUtil.GetRandomBytes(10)),
            new MessageHeaderCollection
            {
                { DefaultMessageHeaders.ChunkIndex, "0" },
                { DefaultMessageHeaders.IsLastChunk, "0" }
            },
            new TestConsumerEndpointConfiguration("test").GetDefaultEndpoint(),
            Substitute.For<IConsumer>(),
            new TestOffset());

        ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(
            envelope,
            sequenceStore: _sequenceStore);

        bool result = await new ChunkSequenceReader().CanHandleAsync(context);

        result.ShouldBeTrue();
    }

    [Fact]
    public async Task CanHandle_ShouldReturnFalse_WhenChunkIndexMissing()
    {
        InboundEnvelope envelope = new(
            new MemoryStream(BytesUtil.GetRandomBytes(10)),
            new MessageHeaderCollection
            {
                { DefaultMessageHeaders.ChunksCount, "4" }
            },
            new TestConsumerEndpointConfiguration("test").GetDefaultEndpoint(),
            Substitute.For<IConsumer>(),
            new TestOffset());

        ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(
            envelope,
            sequenceStore: _sequenceStore);

        bool result = await new ChunkSequenceReader().CanHandleAsync(context);

        result.ShouldBeFalse();
    }

    [Fact]
    public async Task CanHandle_ShouldReturnFalse_WhenChunkCountIsOne()
    {
        InboundEnvelope envelope = new(
            new MemoryStream(BytesUtil.GetRandomBytes(10)),
            new MessageHeaderCollection
            {
                { DefaultMessageHeaders.ChunkIndex, "0" },
                { DefaultMessageHeaders.ChunksCount, "1" }
            },
            new TestConsumerEndpointConfiguration("test").GetDefaultEndpoint(),
            Substitute.For<IConsumer>(),
            new TestOffset());

        ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(
            envelope,
            sequenceStore: _sequenceStore);

        bool result = await new ChunkSequenceReader().CanHandleAsync(context);

        result.ShouldBeFalse();
    }

    [Theory]
    [InlineData("0", null, "true", false)]
    [InlineData("0", null, "false", true)]
    [InlineData("2", null, "true", true)]
    [InlineData("0", "0", null, false)]
    [InlineData("0", "2", "true", false)]
    [InlineData("1", "2", "true", true)]
    public async Task CanHandle_ShouldReturnTrueOnlyForMultipleChunks(
        string chunkIndex,
        string? chunksCount,
        string? isLastChunk,
        bool expectedResult)
    {
        MessageHeaderCollection headers = new()
        {
            { DefaultMessageHeaders.ChunkIndex, chunkIndex }
        };

        if (chunksCount != null)
            headers.Add(DefaultMessageHeaders.ChunksCount, chunksCount);

        if (isLastChunk != null)
            headers.Add(DefaultMessageHeaders.IsLastChunk, isLastChunk);

        InboundEnvelope envelope = new(
            new MemoryStream(BytesUtil.GetRandomBytes(10)),
            headers,
            new TestConsumerEndpointConfiguration("test").GetDefaultEndpoint(),
            Substitute.For<IConsumer>(),
            new TestOffset());

        ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(
            envelope,
            sequenceStore: _sequenceStore);

        bool result = await new ChunkSequenceReader().CanHandleAsync(context);

        result.ShouldBe(expectedResult);
    }

    [Fact]
    public async Task GetSequence_ShouldThrow_WhenChunkIndexMissing()
    {
        InboundEnvelope envelope = new(
            new MemoryStream(BytesUtil.GetRandomBytes(10)),
            new MessageHeaderCollection
            {
                { DefaultMessageHeaders.MessageKey, "123" },
                { DefaultMessageHeaders.ChunksCount, "4" }
            },
            new TestConsumerEndpointConfiguration("test").GetDefaultEndpoint(),
            Substitute.For<IConsumer>(),
            new TestOffset());

        ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(
            envelope,
            sequenceStore: _sequenceStore);

        Func<Task> act = () => new ChunkSequenceReader().GetSequenceAsync(context).AsTask();

        Exception exception = await act.ShouldThrowAsync<InvalidOperationException>();
        exception.Message.ShouldBe("Chunk index header not found.");
        _sequenceStore.ShouldBeEmpty();
    }

    [Fact]
    public async Task GetSequence_ShouldReturnNewSequence_WhenFirstChunk()
    {
        InboundEnvelope envelope = new(
            new MemoryStream(BytesUtil.GetRandomBytes(10)),
            new MessageHeaderCollection
            {
                { DefaultMessageHeaders.MessageKey, "123" },
                { DefaultMessageHeaders.ChunkIndex, "0" },
                { DefaultMessageHeaders.ChunksCount, "4" }
            },
            new TestConsumerEndpointConfiguration("test").GetDefaultEndpoint(),
            Substitute.For<IConsumer>(),
            new TestOffset());

        ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(
            envelope,
            sequenceStore: _sequenceStore);

        ISequence sequence = await new ChunkSequenceReader().GetSequenceAsync(context);

        sequence.ShouldNotBeNull();
        sequence.SequenceId.ShouldBe("chunk-123");
        sequence.TotalLength.ShouldBe(4);
        sequence.IsNew.ShouldBeTrue();
    }

    [Fact]
    public async Task GetSequence_ShouldReturnNewSequenceWithDefaultKey_WhenFirstChunkWithoutKey()
    {
        InboundEnvelope envelope = new(
            new MemoryStream(BytesUtil.GetRandomBytes(10)),
            new MessageHeaderCollection
            {
                { DefaultMessageHeaders.ChunkIndex, "0" },
                { DefaultMessageHeaders.ChunksCount, "4" }
            },
            new TestConsumerEndpointConfiguration("test").GetDefaultEndpoint(),
            Substitute.For<IConsumer>(),
            new TestOffset());

        ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(
            envelope,
            sequenceStore: _sequenceStore);

        ISequence sequence = await new ChunkSequenceReader().GetSequenceAsync(context);

        sequence.ShouldNotBeNull();
        sequence.SequenceId.ShouldBe("chunk-[no-key]");
        sequence.TotalLength.ShouldBe(4);
        sequence.IsNew.ShouldBeTrue();
    }

    [Fact]
    public async Task GetSequence_ShouldReturnExistingSequence_WhenKeyIsNotSet()
    {
        InboundEnvelope envelope1 = new(
            new MemoryStream(BytesUtil.GetRandomBytes(10)),
            new MessageHeaderCollection
            {
                { DefaultMessageHeaders.ChunkIndex, "0" },
                { DefaultMessageHeaders.ChunksCount, "4" }
            },
            new TestConsumerEndpointConfiguration("test").GetDefaultEndpoint(),
            Substitute.For<IConsumer>(),
            new TestOffset());
        InboundEnvelope envelope2 = new(
            new MemoryStream(BytesUtil.GetRandomBytes(10)),
            new MessageHeaderCollection
            {
                { DefaultMessageHeaders.ChunkIndex, "1" },
                { DefaultMessageHeaders.ChunksCount, "4" }
            },
            new TestConsumerEndpointConfiguration("test").GetDefaultEndpoint(),
            Substitute.For<IConsumer>(),
            new TestOffset());

        ChunkSequenceReader reader = new();

        ConsumerPipelineContext context1 = ConsumerPipelineContextHelper.CreateSubstitute(
            envelope1,
            sequenceStore: _sequenceStore);

        ISequence sequence1 = await reader.GetSequenceAsync(context1);

        sequence1.ShouldNotBeNull();
        sequence1.ShouldBeOfType<ChunkSequence>();
        sequence1.TotalLength.ShouldBe(4);
        sequence1.IsNew.ShouldBeTrue();

        ConsumerPipelineContext context2 = ConsumerPipelineContextHelper.CreateSubstitute(
            envelope2,
            sequenceStore: _sequenceStore);

        ISequence sequence2 = await reader.GetSequenceAsync(context2);

        sequence2.ShouldNotBeNull();
        sequence2.ShouldBeSameAs(sequence1);
        sequence2.IsNew.ShouldBeFalse();
    }

    [Fact]
    public async Task GetSequence_ShouldReturnExistingSequence_WhenKeyIsSet()
    {
        InboundEnvelope envelope1 = new(
            new MemoryStream(BytesUtil.GetRandomBytes(10)),
            new MessageHeaderCollection
            {
                { DefaultMessageHeaders.MessageKey, "123" },
                { DefaultMessageHeaders.ChunkIndex, "0" },
                { DefaultMessageHeaders.ChunksCount, "4" }
            },
            new TestConsumerEndpointConfiguration("test").GetDefaultEndpoint(),
            Substitute.For<IConsumer>(),
            new TestOffset());
        InboundEnvelope envelope2 = new(
            new MemoryStream(BytesUtil.GetRandomBytes(10)),
            new MessageHeaderCollection
            {
                { DefaultMessageHeaders.MessageKey, "123" },
                { DefaultMessageHeaders.ChunkIndex, "1" },
                { DefaultMessageHeaders.ChunksCount, "4" }
            },
            new TestConsumerEndpointConfiguration("test").GetDefaultEndpoint(),
            Substitute.For<IConsumer>(),
            new TestOffset());

        ChunkSequenceReader reader = new();

        ConsumerPipelineContext context1 = ConsumerPipelineContextHelper.CreateSubstitute(
            envelope1,
            sequenceStore: _sequenceStore);

        ISequence sequence1 = await reader.GetSequenceAsync(context1);

        sequence1.ShouldNotBeNull();
        sequence1.ShouldBeOfType<ChunkSequence>();
        sequence1.TotalLength.ShouldBe(4);
        sequence1.IsNew.ShouldBeTrue();

        ConsumerPipelineContext context2 = ConsumerPipelineContextHelper.CreateSubstitute(
            envelope2,
            sequenceStore: _sequenceStore);

        ISequence sequence2 = await reader.GetSequenceAsync(context2);

        sequence2.ShouldNotBeNull();
        sequence2.ShouldBeSameAs(sequence1);
        sequence2.IsNew.ShouldBeFalse();
    }

    [Fact]
    public async Task GetSequence_ShouldReturnIncompleteSequence_WhenFirstChunkMissing()
    {
        InboundEnvelope envelope = new(
            new MemoryStream(BytesUtil.GetRandomBytes(10)),
            new MessageHeaderCollection
            {
                { DefaultMessageHeaders.ChunkIndex, "1" },
                { DefaultMessageHeaders.ChunksCount, "4" }
            },
            new TestConsumerEndpointConfiguration("test").GetDefaultEndpoint(),
            Substitute.For<IConsumer>(),
            new TestOffset());

        ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(
            envelope,
            sequenceStore: _sequenceStore);

        ISequence sequence = await new ChunkSequenceReader().GetSequenceAsync(context);

        sequence.ShouldBeOfType<IncompleteSequence>();
    }

    [Fact]
    public async Task GetSequence_ShouldReturnIncompleteSequence_WhenKeyMismatch()
    {
        InboundEnvelope envelope1 = new(
            new MemoryStream(BytesUtil.GetRandomBytes(10)),
            new MessageHeaderCollection
            {
                { DefaultMessageHeaders.MessageKey, "123" },
                { DefaultMessageHeaders.ChunkIndex, "0" },
                { DefaultMessageHeaders.ChunksCount, "4" }
            },
            new TestConsumerEndpointConfiguration("test").GetDefaultEndpoint(),
            Substitute.For<IConsumer>(),
            new TestOffset());
        InboundEnvelope envelope2 = new(
            new MemoryStream(BytesUtil.GetRandomBytes(10)),
            new MessageHeaderCollection
            {
                { DefaultMessageHeaders.MessageKey, "456" },
                { DefaultMessageHeaders.ChunkIndex, "1" },
                { DefaultMessageHeaders.ChunksCount, "4" }
            },
            new TestConsumerEndpointConfiguration("test").GetDefaultEndpoint(),
            Substitute.For<IConsumer>(),
            new TestOffset());

        ChunkSequenceReader reader = new();

        ConsumerPipelineContext context1 = ConsumerPipelineContextHelper.CreateSubstitute(
            envelope1,
            sequenceStore: _sequenceStore);

        ISequence sequence1 = await new ChunkSequenceReader().GetSequenceAsync(context1);
        sequence1.ShouldBeOfType<ChunkSequence>();

        ConsumerPipelineContext context2 = ConsumerPipelineContextHelper.CreateSubstitute(
            envelope2,
            sequenceStore: _sequenceStore);

        ISequence sequence2 = await reader.GetSequenceAsync(context2);
        sequence2.ShouldBeOfType<IncompleteSequence>();
        sequence2.ShouldNotBe(sequence1);
    }

    [Fact]
    public async Task GetSequence_ShouldKeepUnboundedSequenceAbortedByErrorInStore_WhenFirstChunk()
    {
        UnboundedSequence unboundedSequence = new(
            "unbounded|test",
            ConsumerPipelineContextHelper.CreateSubstitute(sequenceStore: _sequenceStore));
        await _sequenceStore.AddAsync(unboundedSequence);
        await unboundedSequence.AbortAsync(SequenceAbortReason.Error, new InvalidOperationException("Test"));
        InboundEnvelope envelope = new(
            new MemoryStream(BytesUtil.GetRandomBytes(10)),
            new MessageHeaderCollection
            {
                { DefaultMessageHeaders.MessageKey, "123" },
                { DefaultMessageHeaders.ChunkIndex, "0" },
                { DefaultMessageHeaders.ChunksCount, "4" }
            },
            new TestConsumerEndpointConfiguration("test").GetDefaultEndpoint(),
            Substitute.For<IConsumer>(),
            new TestOffset());
        ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(
            envelope,
            sequenceStore: _sequenceStore);

        ISequence sequence = await new ChunkSequenceReader().GetSequenceAsync(context);

        sequence.IsNew.ShouldBeTrue();
        UnboundedSequence? storedSequence = await _sequenceStore.GetAsync<UnboundedSequence>("unbounded|", true);
        storedSequence.ShouldBeSameAs(unboundedSequence);
    }

    public void Dispose() => _sequenceStore.DisposeAsync().SafeWait();
}
