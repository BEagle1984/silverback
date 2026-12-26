// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Transactions;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Publishing;
using Silverback.Messaging.Subscribers;
using Silverback.Tests.Logging;
using Silverback.Util;
using Xunit;

namespace Silverback.Tests.Core.Messaging.Subscribers;

[SuppressMessage("Style", "IDE0060:Remove unused parameter", Justification = "Test code")]
public class ReturnedMessagesRepublisherTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static readonly AsyncLocal<string?> AmbientValue = new();

    public static TheoryData<bool, bool, bool> AsyncEnumerableAndSyncAndWithResult { get; } =
        new MatrixTheoryData<bool, bool, bool>([false, true], [false, true], [false, true]);

    [Theory]
    [InlineData(typeof(TestMessage))]
    [InlineData(typeof(IMessage))]
    [InlineData(typeof(StructMessage))]
    [InlineData(typeof(StructMessage?))]
    [InlineData(typeof(CollectionMessage))]
    [InlineData(typeof(IEnumerable<TestMessage>))]
    [InlineData(typeof(IReadOnlyCollection<IMessage>))]
    [InlineData(typeof(TestMessage[]))]
    [InlineData(typeof(List<StructMessage>))]
    [InlineData(typeof(ImmutableArray<TestMessage>?))]
    [InlineData(typeof(IAsyncEnumerable<TestMessage>))]
    [InlineData(typeof(IAsyncEnumerable<StructMessage>))]
    public void IsReturnedMessage_ShouldReturnTrue_WhenTypeIsMessageOrCollectionOfMessages(Type type)
    {
        IServiceProvider serviceProvider = GetServiceProvider(_ => { });
        ReturnedMessagesRepublisher republisher = serviceProvider.GetRequiredService<ReturnedMessagesRepublisher>();

        republisher.IsReturnedMessage(type).ShouldBeTrue();
    }

    [Theory]
    [InlineData(typeof(object))]
    [InlineData(typeof(string))]
    [InlineData(typeof(int?))]
    [InlineData(typeof(UnregisteredMessage))]
    [InlineData(typeof(IEnumerable<object>))]
    [InlineData(typeof(IEnumerable<UnregisteredMessage>))]
    [InlineData(typeof(IAsyncEnumerable<UnregisteredMessage>))]
    [InlineData(typeof(List<StructMessage?>))]
    [InlineData(typeof(Task<TestMessage>))]
    public void IsReturnedMessage_ShouldReturnFalse_WhenTypeIsNotMessage(Type type)
    {
        IServiceProvider serviceProvider = GetServiceProvider(_ => { });
        ReturnedMessagesRepublisher republisher = serviceProvider.GetRequiredService<ReturnedMessagesRepublisher>();

        republisher.IsReturnedMessage(type).ShouldBeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RepublishAsync_ShouldReturnNull_WhenValueIsResult(bool sync)
    {
        TestingCollection<object> published = [];
        IServiceProvider serviceProvider = GetServiceProvider(builder => builder.AddDelegateSubscriber<object>(published.Add));

        IReadOnlyCollection<object?>? results = await RepublishAsync(serviceProvider, "result", typeof(string), sync);

        results.ShouldBeNull();
        published.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RepublishAsync_ShouldPublishMessageAndReturnResults(bool sync)
    {
        IServiceProvider serviceProvider = GetServiceProvider(builder => builder
            .AddDelegateSubscriber<TestMessage, string>(Handle));

        static string Handle(TestMessage message) => $"result {message.Number}";

        IReadOnlyCollection<object?>? results = await RepublishAsync(serviceProvider, new TestMessage(1), typeof(string), sync);

        results.ShouldBe(["result 1"]);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RepublishAsync_ShouldPublishMessagesAndReturnResultsInOrder_WhenValueIsCollection(bool asyncEnumerable, bool sync)
    {
        IServiceProvider serviceProvider = GetServiceProvider(builder => builder
            .AddDelegateSubscriber<TestMessage, string>(HandleAsync));

        static async Task<string> HandleAsync(TestMessage message)
        {
            // The first ones take longer
            await Task.Delay(20 / message.Number);
            return $"result {message.Number}";
        }

        TestMessage[] messages = [new(1), new(2), new(3)];
        object returnValue = asyncEnumerable ? messages.ToAsyncEnumerable() : messages;

        IReadOnlyCollection<object?>? results = await RepublishAsync(serviceProvider, returnValue, typeof(string), sync);

        results.ShouldBe(["result 1", "result 2", "result 3"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RepublishAsync_ShouldReturnEmptyCollection_WhenNoResultIsExpected(bool sync)
    {
        TestingCollection<TestMessage> published = [];
        IServiceProvider serviceProvider = GetServiceProvider(builder => builder.AddDelegateSubscriber<TestMessage, string>(Handle));

        string Handle(TestMessage message)
        {
            published.Add(message);
            return "result";
        }

        IReadOnlyCollection<object?>? messageResults = await RepublishAsync(serviceProvider, new TestMessage(1), null, sync);
        IReadOnlyCollection<object?>? collectionResults =
            await RepublishAsync(serviceProvider, new[] { new TestMessage(2) }, null, sync);

        messageResults.ShouldNotBeNull();
        messageResults.ShouldBeEmpty();
        collectionResults.ShouldNotBeNull();
        collectionResults.ShouldBeEmpty();
        published.Count.ShouldBe(2);
    }

    [Theory]
    [MemberData(nameof(AsyncEnumerableAndSyncAndWithResult))]
    public async Task RepublishAsync_ShouldSkipNullMessages(bool asyncEnumerable, bool sync, bool withResult)
    {
        TestingCollection<TestMessage> published = [];
        IServiceProvider serviceProvider = GetServiceProvider(builder => builder.AddDelegateSubscriber<TestMessage, string>(Handle));

        string Handle(TestMessage message)
        {
            published.Add(message);
            return $"result {message.Number}";
        }

        TestMessage?[] messages = [new(1), null, new(2)];
        object returnValue = asyncEnumerable ? messages.ToAsyncEnumerable() : messages;

        IReadOnlyCollection<object?>? results =
            await RepublishAsync(serviceProvider, returnValue, withResult ? typeof(string) : null, sync);

        published.Select(message => message.Number).ShouldBe([1, 2]);
        results.ShouldBe(withResult ? ["result 1", "result 2"] : []);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RepublishAsync_ShouldPublishStructMessages_WhenValueIsEnumerable(bool sync, bool withResult)
    {
        TestingCollection<StructMessage> published = [];
        Type? resultType = withResult ? typeof(string) : null;
        IServiceProvider serviceProvider = GetServiceProvider(builder => builder.AddDelegateSubscriber<StructMessage, string>(Handle));

        string Handle(StructMessage message)
        {
            published.Add(message);
            return $"result {message.Number}";
        }

        IReadOnlyCollection<object?>? listResults =
            await RepublishAsync(serviceProvider, new List<StructMessage> { new(1), new(2) }, resultType, sync);
        IReadOnlyCollection<object?>? collectionResults =
            await RepublishAsync(serviceProvider, new StructMessagesCollection(3), resultType, sync);

        published.Select(message => message.Number).ShouldBe([1, 2, 3]);
        listResults.ShouldBe(withResult ? ["result 1", "result 2"] : []);
        collectionResults.ShouldBe(withResult ? ["result 3"] : []);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RepublishAsync_ShouldThrow_WhenValueIsAsyncEnumerableOfStructMessages(bool sync, bool withResult)
    {
        IServiceProvider serviceProvider = GetServiceProvider(_ => { });
        IAsyncEnumerable<StructMessage> returnValue = new[] { new StructMessage(1) }.ToAsyncEnumerable();

        NotSupportedException exception = await Should.ThrowAsync<NotSupportedException>(() =>
            RepublishAsync(serviceProvider, returnValue, withResult ? typeof(string) : null, sync).AsTask());

        exception.Message.ShouldContain("struct is not supported");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RepublishAsync_ShouldPublishWholeMessage_WhenMessageIsAlsoCollection(bool sync, bool withResult)
    {
        TestingCollection<object> published = [];
        IServiceProvider serviceProvider = GetServiceProvider(builder => builder
            .AddDelegateSubscriber<object>(published.Add)
            .AddDelegateSubscriber<CollectionMessage, string>(Handle));
        CollectionMessage message = [new TestMessage(1), new TestMessage(2)];

        static string Handle(CollectionMessage message) => "result";

        IReadOnlyCollection<object?>? results = await RepublishAsync(serviceProvider, message, withResult ? typeof(string) : null, sync);

        published.ShouldBe([message]);
        results.ShouldBe(withResult ? ["result"] : []);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RepublishAsync_ShouldPublishWholeValueExceptPlainCollections_WhenObjectIsRegistered(bool sync)
    {
        TestingCollection<object> published = [];
        IServiceProvider serviceProvider = GetServiceProvider(builder => builder
            .HandleMessagesOfType<object>()
            .AddDelegateSubscriber<object>(published.Add));
        byte[] bytes = [1, 2, 3];
        Dictionary<string, int> dictionary = new() { ["one"] = 1 };
        UnregisteredMessage message1 = new();
        UnregisteredMessage message2 = new();

        await RepublishAsync(serviceProvider, "text", null, sync);
        await RepublishAsync(serviceProvider, bytes, null, sync);
        await RepublishAsync(serviceProvider, dictionary, null, sync);
        await RepublishAsync(serviceProvider, new List<UnregisteredMessage> { message1 }, null, sync);
        await RepublishAsync(serviceProvider, new[] { message2 }.ToAsyncEnumerable(), null, sync);

        published.Count.ShouldBe(5);
        published[0].ShouldBe("text");
        published[1].ShouldBeSameAs(bytes);
        published[2].ShouldBeSameAs(dictionary);
        published[3].ShouldBeSameAs(message1);
        published[4].ShouldBeSameAs(message2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RepublishAsync_ShouldStopAndDisposeEnumerator_WhenSubscriberThrows(bool sync)
    {
        TestingCollection<TestMessage> published = [];
        IServiceProvider serviceProvider = GetServiceProvider(builder => builder.AddDelegateSubscriber<TestMessage>(Handle));
        TestAsyncEnumerable returnValue = new(5);

        void Handle(TestMessage message)
        {
            published.Add(message);

            if (message.Number == 2)
                throw new InvalidOperationException("Test");
        }

        await Should.ThrowAsync<InvalidOperationException>(() => RepublishAsync(serviceProvider, returnValue, null, sync).AsTask());

        published.Select(message => message.Number).ShouldBe([1, 2]);
        returnValue.IsDisposed.ShouldBeTrue();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RepublishAsync_ShouldNotLeakExecutionContextChanges(bool asyncEnumerable, bool sync)
    {
        TestingCollection<string?> enumeratorValues = [];
        TestingCollection<string?> behaviorValues = [];
        IServiceProvider serviceProvider = GetServiceProvider(builder => builder
            .AddSingletonBehavior(new AmbientValueBehavior(behaviorValues)));

        IEnumerable<TestMessage> GetMessages()
        {
            for (int i = 1; i <= 3; i++)
            {
                enumeratorValues.Add(AmbientValue.Value);
                yield return new TestMessage(i);
            }
        }

        object returnValue = asyncEnumerable ? GetMessages().ToAsyncEnumerable() : GetMessages();

        await RepublishAsync(serviceProvider, returnValue, null, sync);

        enumeratorValues.ShouldBe([null, null, null]);
        behaviorValues.ShouldBe([null, null, null]);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void RepublishAsync_ShouldRepublishOnCallingThread_WhenSync(bool asyncEnumerable, bool withResult)
    {
        int callerThreadId = Environment.CurrentManagedThreadId;
        List<int> threadIds = [];
        List<Transaction?> transactions = [];
        IServiceProvider serviceProvider = GetServiceProvider(builder => builder
            .AddSingletonBehavior(new YieldAfterNextBehavior())
            .AddDelegateSubscriber<TestMessage, string>(Handle));

        string Handle(TestMessage message)
        {
            threadIds.Add(Environment.CurrentManagedThreadId);
            transactions.Add(Transaction.Current);
            return "result";
        }

        // The async enumerable also continues on another thread
        object returnValue = asyncEnumerable
            ? new TestAsyncEnumerable(3)
            : new[] { new TestMessage(1), new TestMessage(2), new TestMessage(3) };

        // Without TransactionScopeAsyncFlowOption.Enabled, the transaction is bound to the thread
        using TransactionScope scope = new();
        Transaction? expectedTransaction = Transaction.Current;

        ValueTask<IReadOnlyCollection<object?>?> republishTask =
            RepublishAsync(serviceProvider, returnValue, withResult ? typeof(string) : null, true);

        republishTask.IsCompletedSuccessfully.ShouldBeTrue();
        Environment.CurrentManagedThreadId.ShouldBe(callerThreadId);
        threadIds.ShouldBe([callerThreadId, callerThreadId, callerThreadId]);
        transactions.ShouldBe([expectedTransaction, expectedTransaction, expectedTransaction]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RepublishAsync_ShouldNotDeadlock_WhenSyncAndThreadHasSynchronizationContext(bool withTaskScheduler)
    {
        TestingCollection<TestMessage> published = [];
        IServiceProvider serviceProvider = GetServiceProvider(builder => builder.AddDelegateSubscriber<TestMessage>(HandleAsync));

        async Task HandleAsync(TestMessage message)
        {
            await Task.Delay(5);
            published.Add(message);
        }

        static async IAsyncEnumerable<TestMessage> GetMessagesAsync()
        {
            try
            {
                yield return new TestMessage(1);
                await Task.Delay(5);
                yield return new TestMessage(2);
            }
            finally
            {
                await Task.Delay(5);
            }
        }

        SynchronizationContext? contextAfterRepublishing = null;

        void Republish()
        {
            RepublishAsync(serviceProvider, GetMessagesAsync(), null, true).SafeWait();
            contextAfterRepublishing = SynchronizationContext.Current;
        }

        await Task.Factory.StartNew(
                () =>
                {
                    SynchronizationContext.SetSynchronizationContext(new BlockedSynchronizationContext());

                    if (withTaskScheduler)
                        new Task(Republish).RunSynchronously(new BlockedTaskScheduler());
                    else
                        Republish();
                },
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default)
            .WaitAsync(Timeout);

        published.Select(message => message.Number).ShouldBe([1, 2]);
        contextAfterRepublishing.ShouldBeOfType<BlockedSynchronizationContext>();
    }

    private static IServiceProvider GetServiceProvider(Action<SilverbackBuilder> configurationAction) =>
        ServiceProviderHelper.GetServiceProvider(services => configurationAction(services.AddFakeLogger().AddSilverback()));

    private static ValueTask<IReadOnlyCollection<object?>?> RepublishAsync(
        IServiceProvider serviceProvider,
        object returnValue,
        Type? resultType,
        bool sync) =>
        serviceProvider.GetRequiredService<ReturnedMessagesRepublisher>().RepublishAsync(
            (Publisher)serviceProvider.GetRequiredService<IPublisher>(),
            returnValue,
            resultType,
            sync ? ExecutionFlow.Sync : ExecutionFlow.Async);

    private readonly record struct StructMessage(int Number) : IMessage;

    private record TestMessage(int Number) : IMessage;

    private class UnregisteredMessage;

    private class CollectionMessage : List<IMessage>, IMessage;

    // Implements both interfaces, like the queries of Entity Framework Core
    private sealed class StructMessagesCollection : IEnumerable<StructMessage>, IAsyncEnumerable<StructMessage>
    {
        private readonly StructMessage[] _messages;

        public StructMessagesCollection(int number)
        {
            _messages = [new StructMessage(number)];
        }

        public IEnumerator<StructMessage> GetEnumerator() => _messages.AsEnumerable().GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        public IAsyncEnumerator<StructMessage> GetAsyncEnumerator(CancellationToken cancellationToken = default) =>
            _messages.ToAsyncEnumerable().GetAsyncEnumerator(cancellationToken);
    }

    // Returns each message from another thread
    private sealed class TestAsyncEnumerable : IAsyncEnumerable<TestMessage>
    {
        private readonly int _count;

        public TestAsyncEnumerable(int count)
        {
            _count = count;
        }

        public bool IsDisposed { get; private set; }

        public async IAsyncEnumerator<TestMessage> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        {
            try
            {
                for (int i = 1; i <= _count; i++)
                {
                    await Task.Delay(5, CancellationToken.None).ConfigureAwait(false);
                    yield return new TestMessage(i);
                }
            }
            finally
            {
                IsDisposed = true;
            }
        }
    }

    // Not async, so its change to the AsyncLocal reaches the caller
    private sealed class AmbientValueBehavior : IBehavior
    {
        private readonly TestingCollection<string?> _previousValues;

        public AmbientValueBehavior(TestingCollection<string?> previousValues)
        {
            _previousValues = previousValues;
        }

        public ValueTask<IReadOnlyCollection<object?>> HandleAsync(
            IPublisher publisher,
            object message,
            MessageHandler next,
            CancellationToken cancellationToken)
        {
            _previousValues.Add(AmbientValue.Value);
            AmbientValue.Value = message.ToString();
            return next(message);
        }
    }

    // Completes the publishing on another thread, after the subscribers were invoked on the calling thread
    private sealed class YieldAfterNextBehavior : IBehavior
    {
        public async ValueTask<IReadOnlyCollection<object?>> HandleAsync(
            IPublisher publisher,
            object message,
            MessageHandler next,
            CancellationToken cancellationToken)
        {
            IReadOnlyCollection<object?> results = await next(message);
            await Task.Delay(5, cancellationToken).ConfigureAwait(false);
            return results;
        }
    }

    // Emulates a UI thread that is blocked by the synchronous call and therefore never runs the posted callbacks
    private sealed class BlockedSynchronizationContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
            // Never run
        }
    }

    // Like the scheduler of a UI thread, it runs the queued tasks on the blocked thread only
    private sealed class BlockedTaskScheduler : TaskScheduler
    {
        protected override IEnumerable<Task> GetScheduledTasks() => [];

        protected override void QueueTask(Task task)
        {
            // Never run
        }

        protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) =>
            !taskWasPreviouslyQueued && SynchronizationContext.Current is BlockedSynchronizationContext && TryExecuteTask(task);
    }
}
