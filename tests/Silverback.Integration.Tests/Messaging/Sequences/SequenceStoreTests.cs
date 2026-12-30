// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Sequences;
using Silverback.Messaging.Sequences.Chunking;
using Silverback.Tests.Integration.TestTypes;
using Silverback.Tests.Types;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Sequences;

public class SequenceStoreTests
{
    [Fact]
    public async Task GetAsync_ShouldReturnExistingSequence()
    {
        SequenceStore store = new(new SilverbackLoggerSubstitute<SequenceStore>());
        ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(sequenceStore: store);

        await store.AddAsync(new ChunkSequence("aaa", 10, context));
        await store.AddAsync(new ChunkSequence("bbb", 10, context));
        await store.AddAsync(new ChunkSequence("ccc", 10, context));

        ChunkSequence? result = await store.GetAsync<ChunkSequence>("bbb");

        result.ShouldNotBeNull();
        result.SequenceId.ShouldBe("bbb");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetAsync_ShouldReturnPartialMatch_WhenMatchPrefixIsTrue(bool matchPrefix)
    {
        SequenceStore store = new(new SilverbackLoggerSubstitute<SequenceStore>());
        ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(sequenceStore: store);

        await store.AddAsync(new ChunkSequence("aaa-123", 10, context));

        ChunkSequence? result = await store.GetAsync<ChunkSequence>("aaa", matchPrefix);

        if (matchPrefix)
        {
            result.ShouldNotBeNull();
            result.SequenceId.ShouldBe("aaa-123");
        }
        else
        {
            result.ShouldBeNull();
        }
    }

    [Fact]
    public async Task GetAsync_ShouldReturnNull_WhenSequenceNotExist()
    {
        SequenceStore store = new(new SilverbackLoggerSubstitute<SequenceStore>());
        ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(sequenceStore: store);

        await store.AddAsync(new ChunkSequence("aaa", 10, context));
        await store.AddAsync(new ChunkSequence("bbb", 10, context));
        await store.AddAsync(new ChunkSequence("ccc", 10, context));

        ChunkSequence? result = await store.GetAsync<ChunkSequence>("123");

        result.ShouldBeNull();
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    public async Task GetAsync_ShouldReturnCompleteSequence_UnlessCompletedByTimeoutAndNotMatchingPrefix(
        bool isCompletedByTimeout,
        bool matchPrefix,
        bool isReturned)
    {
        SequenceStore store = new(new SilverbackLoggerSubstitute<SequenceStore>());
        SubstitutableSequence sequence = Substitute.For<SubstitutableSequence>();
        sequence.SequenceId.Returns("abc");
        sequence.IsComplete.Returns(true);
        sequence.IsCompletedByTimeout.Returns(isCompletedByTimeout);
        await store.AddAsync<ISequence>(sequence);

        ISequence? result = await store.GetAsync<ISequence>("abc", matchPrefix);

        result.ShouldBe(isReturned ? sequence : null);

        // Still awaited before the next sequence starts
        store.ShouldBe([sequence]);
    }

    [Fact]
    public async Task GetAsync_ShouldReturnCompleteSequence_WhenItDoesNotTellHowItWasCompleted()
    {
        SequenceStore store = new(new SilverbackLoggerSubstitute<SequenceStore>());
        ISequence sequence = Substitute.For<ISequence>();
        sequence.SequenceId.Returns("abc");
        sequence.IsComplete.Returns(true);
        await store.AddAsync(sequence);

        (await store.GetAsync<ISequence>("abc")).ShouldBeSameAs(sequence);
    }

    [Fact]
    public async Task AddAsync_ShouldAddAndReturnSequence_WhenNewSequence()
    {
        SequenceStore store = new(new SilverbackLoggerSubstitute<SequenceStore>());
        ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(sequenceStore: store);

        ChunkSequence newSequence = new("abc", 10, context);
        ChunkSequence result = await store.AddAsync(newSequence);

        result.ShouldBeSameAs(newSequence);
        (await store.GetAsync<ChunkSequence>("abc")).ShouldBeSameAs(newSequence);
    }

    [Fact]
    public async Task AddAsync_ShouldAbortAndReplaceSequence_WhenOtherSequenceExists()
    {
        SequenceStore store = new(new SilverbackLoggerSubstitute<SequenceStore>());
        ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(sequenceStore: store);

        ChunkSequence originalSequence = new("abc", 10, context);
        await store.AddAsync(originalSequence);

        ChunkSequence newSequence = new("abc", 10, context);
        await store.AddAsync(newSequence);

        originalSequence.IsAborted.ShouldBeTrue();

        (await store.GetAsync<ChunkSequence>("abc")).ShouldBeSameAs(newSequence);
    }

    // Its subscriber can still be processing the messages
    [Fact]
    public async Task AddAsync_ShouldReplaceSequenceWithoutWaitingNorAbortingIt_WhenComplete()
    {
        SequenceStore store = new(new SilverbackLoggerSubstitute<SequenceStore>());
        FakeSequence completeSequence = await store.AddAsync(new FakeSequence("aaa", true, false, store));
        FakeSequence newSequence = new("aaa", false, false, store);

        await store.AddAsync(newSequence).AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        completeSequence.ProcessingCompletedTask.IsCompleted.ShouldBeFalse();
        completeSequence.IsAborted.ShouldBeFalse();
        (await store.GetAsync<FakeSequence>("aaa")).ShouldBeSameAs(newSequence);
    }

    [Fact]
    public async Task AddAsyncAndGetAsync_ShouldHandleIsNewFlag()
    {
        SequenceStore store = new(new SilverbackLoggerSubstitute<SequenceStore>());
        ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(sequenceStore: store);

        ChunkSequence sequence = await store.AddAsync(new ChunkSequence("abc", 10, context));

        sequence.IsNew.ShouldBeTrue();

        sequence = (await store.GetAsync<ChunkSequence>("abc"))!;

        sequence.IsNew.ShouldBeFalse();
    }

    [Fact]
    public async Task Remove_ShouldRemoveExistingSequence()
    {
        SequenceStore store = new(new SilverbackLoggerSubstitute<SequenceStore>());
        ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(sequenceStore: store);

        await store.AddAsync(new ChunkSequence("aaa", 10, context));
        ChunkSequence sequence = await store.AddAsync(new ChunkSequence("bbb", 10, context));
        await store.AddAsync(new ChunkSequence("ccc", 10, context));

        await store.RemoveAsync(sequence);

        (await store.GetAsync<ChunkSequence>("bbb")).ShouldBeNull();
        (await store.GetAsync<ChunkSequence>("aaa")).ShouldNotBeNull();
        (await store.GetAsync<ChunkSequence>("ccc")).ShouldNotBeNull();
    }

    [Fact]
    public async Task Remove_ShouldNotThrow_WhenSequenceNotExist()
    {
        SequenceStore store = new(new SilverbackLoggerSubstitute<SequenceStore>());
        ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(sequenceStore: store);

        await store.AddAsync(new ChunkSequence("aaa", 10, context));
        await store.AddAsync(new ChunkSequence("bbb", 10, context));
        await store.AddAsync(new ChunkSequence("ccc", 10, context));

        await store.RemoveAsync(new ChunkSequence("123", 10, context));

        (await store.GetAsync<ChunkSequence>("aaa")).ShouldNotBeNull();
        (await store.GetAsync<ChunkSequence>("bbb")).ShouldNotBeNull();
        (await store.GetAsync<ChunkSequence>("ccc")).ShouldNotBeNull();
    }

    [Fact]
    public async Task Remove_ShouldRemoveSpecifiedSequence()
    {
        SequenceStore store = new(new SilverbackLoggerSubstitute<SequenceStore>());
        FakeSequence sequence = await store.AddAsync(new FakeSequence("aaa", false, false, store));
        FakeSequence otherSequence = await store.AddAsync(new FakeSequence("bbb", false, false, store));

        await store.RemoveAsync(sequence);

        store.ShouldBe([otherSequence]);
    }

    [Fact]
    public async Task Remove_ShouldNotRemoveOtherSequenceWithSameId_WhenSequenceWasReplaced()
    {
        SequenceStore store = new(new SilverbackLoggerSubstitute<SequenceStore>());
        FakeSequence replacedSequence = await store.AddAsync(new FakeSequence("aaa", true, false, store));
        FakeSequence newSequence = await store.AddAsync(new FakeSequence("aaa", false, false, store))
            .AsTask()
            .WaitAsync(TimeSpan.FromSeconds(10));

        await store.RemoveAsync(replacedSequence);

        store.ShouldBe([newSequence]);
    }

    [Fact]
    public async Task Remove_ShouldNotThrow_WhenSpecifiedSequenceWasAlreadyRemoved()
    {
        SequenceStore store = new(new SilverbackLoggerSubstitute<SequenceStore>());
        FakeSequence sequence = await store.AddAsync(new FakeSequence("aaa", false, false, store));

        await store.RemoveAsync(sequence);
        await store.RemoveAsync(sequence);

        store.ShouldBeEmpty();
    }

    [Fact]
    public void GetPendingSequences_ShouldReturnEmptyCollection_WhenStoreIsEmpty()
    {
        SequenceStore store = new(new SilverbackLoggerSubstitute<SequenceStore>());

        IReadOnlyCollection<ISequence> result = store.GetPendingSequences();

        result.ShouldBeEmpty();
    }

    [Fact]
    public async Task GetPendingSequences_ShouldReturnPendingSequence()
    {
        SequenceStore store = new(new SilverbackLoggerSubstitute<SequenceStore>());

        await store.AddAsync(new FakeSequence("aaa", true, false, store));
        await store.AddAsync(new FakeSequence("bbb", false, true, store));
        await store.AddAsync(new FakeSequence("ccc", false, false, store));
        await store.AddAsync(new FakeSequence("ddd", false, false, store));

        IReadOnlyCollection<ISequence> result = store.GetPendingSequences();

        result.Count.ShouldBe(2);
        result.Select(sequence => sequence.SequenceId).ShouldBe(["ccc", "ddd"]);
    }

    [Fact]
    public async Task GetPendingSequences_ShouldReturnEmptyCollection_WhenAllSequencesCompleteOrAborted()
    {
        SequenceStore store = new(new SilverbackLoggerSubstitute<SequenceStore>());

        await store.AddAsync(new FakeSequence("aaa", true, false, store));
        await store.AddAsync(new FakeSequence("bbb", false, true, store));

        IReadOnlyCollection<ISequence> result = store.GetPendingSequences();

        result.ShouldBeEmpty();
    }

    [Fact]
    public async Task GetEnumerator_ShouldEnumerateSnapshot_WhenSequenceIsAddedWhileEnumerating()
    {
        SequenceStore store = new(new SilverbackLoggerSubstitute<SequenceStore>());
        await store.AddAsync(new FakeSequence("aaa", false, false, store));
        await store.AddAsync(new FakeSequence("bbb", false, false, store));
        List<string> enumeratedSequenceIds = [];

        foreach (ISequence sequence in store)
        {
            enumeratedSequenceIds.Add(sequence.SequenceId);
            await store.AddAsync(new FakeSequence(sequence.SequenceId + "-next", false, false, store));
        }

        enumeratedSequenceIds.ShouldBe(["aaa", "bbb"]);
        store.Count.ShouldBe(4);
    }

    [Fact]
    public async Task GetEnumerator_ShouldEnumerateSequences_WhenEnumeratedAsNonGenericEnumerable()
    {
        SequenceStore store = new(new SilverbackLoggerSubstitute<SequenceStore>());
        await store.AddAsync(new FakeSequence("aaa", false, false, store));
        await store.AddAsync(new FakeSequence("bbb", false, false, store));
        List<string> enumeratedSequenceIds = [];

        foreach (object sequence in (IEnumerable)store)
        {
            enumeratedSequenceIds.Add(((ISequence)sequence).SequenceId);
        }

        enumeratedSequenceIds.ShouldBe(["aaa", "bbb"], true);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void IsReadingCanceled_ShouldReturnCallbackResult(bool isReadingCanceled)
    {
        SequenceStore store = new(new SilverbackLoggerSubstitute<SequenceStore>(), () => isReadingCanceled);

        store.IsReadingCanceled.ShouldBe(isReadingCanceled);
    }

    [Fact]
    public void IsReadingCanceled_ShouldReturnFalse_WhenNoCallbackIsSpecified()
    {
        SequenceStore store = new(new SilverbackLoggerSubstitute<SequenceStore>());

        store.IsReadingCanceled.ShouldBeFalse();
    }

    [Fact]
    public async Task DisposeAsync_ShouldAbortPendingSequences()
    {
        SequenceStore store = new(new SilverbackLoggerSubstitute<SequenceStore>());
        FakeSequence pendingSequence = await store.AddAsync(new FakeSequence("aaa", false, false, store));
        FakeSequence completeSequence = await store.AddAsync(new FakeSequence("bbb", true, false, store));
        ((ISequenceImplementation)completeSequence).NotifyProcessingCompleted(); // The disposal awaits the processing

        await store.DisposeAsync();

        store.IsDisposed.ShouldBeTrue();
        pendingSequence.IsAborted.ShouldBeTrue();
        pendingSequence.AbortReason.ShouldBe(SequenceAbortReason.Disposing);
        completeSequence.IsComplete.ShouldBeTrue();
    }

    [Fact]
    public async Task DisposeAsync_ShouldAbortPendingSequencesOnlyOnce_WhenDisposedTwice()
    {
        SequenceStore store = new(new SilverbackLoggerSubstitute<SequenceStore>());
        ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(sequenceStore: store);
        ISequence sequence = Substitute.For<ISequence>();
        sequence.SequenceId.Returns("aaa");
        sequence.IsPending.Returns(true);
        sequence.Context.Returns(context);
        await store.AddAsync(sequence);

        await store.DisposeAsync();
        await store.DisposeAsync();

        store.IsDisposed.ShouldBeTrue();
        await sequence.Received(1).AbortAsync(SequenceAbortReason.Disposing);
    }
}
