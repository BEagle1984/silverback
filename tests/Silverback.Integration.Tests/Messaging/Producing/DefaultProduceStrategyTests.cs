// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Producing;
using Silverback.Messaging.Producing.TransactionalOutbox;
using Silverback.Tests.Types;
using Silverback.Tests.Types.Domain;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Producing;

public class DefaultProduceStrategyTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan BlockingWaitTimeout = TimeSpan.FromSeconds(3);

    private static readonly TestProducerEndpointConfiguration EndpointConfiguration = new("test");

    [Fact]
    public void Equals_ShouldReturnTrue_WhenSameType()
    {
        DefaultProduceStrategy strategy = new();
        DefaultProduceStrategy otherStrategy = new();

        strategy.Equals(otherStrategy).ShouldBeTrue();
    }

    [Fact]
    public void Equals_ShouldReturnFalse_WhenDifferentType()
    {
        DefaultProduceStrategy strategy = new();
        OutboxProduceStrategy otherStrategy = new(new InMemoryOutboxSettings());

        strategy.Equals(otherStrategy).ShouldBeFalse();
    }

    [Fact]
    [SuppressMessage("Maintainability", "CA1508:Avoid dead conditional code", Justification = "Test code")]
    public void Equals_ShouldReturnFalse_WhenNull()
    {
        DefaultProduceStrategy strategy = new();

        strategy.Equals(null).ShouldBeFalse();
    }

    [Fact]
    public void EqualsObject_ShouldReturnTrue_WhenSameType()
    {
        DefaultProduceStrategy strategy = new();
        object otherStrategy = new DefaultProduceStrategy();

        strategy.Equals(otherStrategy).ShouldBeTrue();
    }

    [Fact]
    public void EqualsObject_ShouldReturnFalse_WhenDifferentType()
    {
        DefaultProduceStrategy strategy = new();
        object otherStrategy = new OutboxProduceStrategy(new InMemoryOutboxSettings());

        strategy.Equals(otherStrategy).ShouldBeFalse();
    }

    [Fact]
    public void EqualityOperators_ShouldReturnEqual_WhenBothAreDefaultStrategies()
    {
        DefaultProduceStrategy strategy = new();
        DefaultProduceStrategy otherStrategy = new();

        (strategy == otherStrategy).ShouldBeTrue();
        (strategy != otherStrategy).ShouldBeFalse();
    }

    [Fact]
    [SuppressMessage("Maintainability", "CA1508:Avoid dead conditional code", Justification = "Test code")]
    public void EqualityOperators_ShouldReturnNotEqual_WhenOtherIsNull()
    {
        DefaultProduceStrategy strategy = new();
        DefaultProduceStrategy? nullStrategy = null;

        (strategy == nullStrategy).ShouldBeFalse();
        (strategy != nullStrategy).ShouldBeTrue();
    }

    [Fact]
    public void GetHashCode_ShouldReturnSameValue_WhenStrategiesAreEqual()
    {
        DefaultProduceStrategy strategy = new();
        DefaultProduceStrategy otherStrategy = new();

        strategy.GetHashCode().ShouldBe(otherStrategy.GetHashCode());
    }

    [Fact]
    public async Task ProduceAsync_ShouldProduceSingleEnvelope()
    {
        IProducer producer = Substitute.For<IProducer>();
        IProduceStrategyImplementation strategy = new DefaultProduceStrategy().Build(
            Substitute.For<ISilverbackContext>(),
            EndpointConfiguration);
        OutboundEnvelope<TestEventOne> envelope = CreateEnvelope(producer);
        using CancellationTokenSource cancellationTokenSource = new();

        await strategy.ProduceAsync(envelope, cancellationTokenSource.Token).WaitAsync(Timeout);

        await producer.Received(1).ProduceAsync(envelope, cancellationTokenSource.Token);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProduceAsync_ShouldRethrowProduceError_WhenProducingBatchFails(bool asyncEnumerable)
    {
        InvalidOperationException produceException = new("test");
        int producedCount = 0;
        IProducer producer = Substitute.For<IProducer>();
        producer
            .When(mock => mock.Produce(
                Arg.Any<IOutboundEnvelope>(),
                Arg.Any<Action<IBrokerMessageIdentifier?>>(),
                Arg.Any<Action<Exception>>()))
            .Do(call =>
            {
                if (Interlocked.Increment(ref producedCount) == 2)
                    call.ArgAt<Action<Exception>>(2).Invoke(produceException);
                else
                    call.ArgAt<Action<IBrokerMessageIdentifier?>>(1).Invoke(null);
            });
        IProduceStrategyImplementation strategy = new DefaultProduceStrategy().Build(
            Substitute.For<ISilverbackContext>(),
            EndpointConfiguration);
        OutboundEnvelope<TestEventOne>[] envelopes = [CreateEnvelope(producer), CreateEnvelope(producer), CreateEnvelope(producer)];

        Task produceTask = asyncEnumerable
            ? strategy.ProduceAsync(envelopes.ToAsyncEnumerable(), CancellationToken.None)
            : strategy.ProduceAsync(envelopes, CancellationToken.None);

        InvalidOperationException exception = await Should.ThrowAsync<InvalidOperationException>(produceTask.WaitAsync(Timeout));
        exception.ShouldBeSameAs(produceException);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callbacks run before the test completes")]
    public async Task ProduceAsync_ShouldRethrowProduceError_WhenLastAcknowledgedProduceFails(bool asyncEnumerable)
    {
        InvalidOperationException produceException = new("test");
        int producedCount = 0;
        TaskCompletionSource allProduced = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using CallbackThread callbackThread = new();
        IProducer producer = Substitute.For<IProducer>();
        producer
            .When(mock => mock.Produce(
                Arg.Any<IOutboundEnvelope>(),
                Arg.Any<Action<IBrokerMessageIdentifier?>>(),
                Arg.Any<Action<Exception>>()))
            .Do(call =>
            {
                if (Interlocked.Increment(ref producedCount) == 2)
                {
                    callbackThread.Enqueue(() => call.ArgAt<Action<Exception>>(2).Invoke(produceException));
                    allProduced.TrySetResult();
                }
                else
                {
                    callbackThread.Enqueue(() => call.ArgAt<Action<IBrokerMessageIdentifier?>>(1).Invoke(null));
                }
            });
        IProduceStrategyImplementation strategy = new DefaultProduceStrategy().Build(
            Substitute.For<ISilverbackContext>(),
            EndpointConfiguration);
        OutboundEnvelope<TestEventOne>[] envelopes = [CreateEnvelope(producer), CreateEnvelope(producer)];

        Task produceTask = asyncEnumerable
            ? strategy.ProduceAsync(envelopes.ToAsyncEnumerable(), CancellationToken.None)
            : strategy.ProduceAsync(envelopes, CancellationToken.None);

        // Acknowledge only after the loop, so that the error callback is the one completing the batch
        await allProduced.Task.WaitAsync(Timeout);
        callbackThread.Resume();

        InvalidOperationException exception = await Should.ThrowAsync<InvalidOperationException>(produceTask.WaitAsync(Timeout));
        exception.ShouldBeSameAs(produceException);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProduceAsync_ShouldThrow_WhenCanceledWhileWaitingForAcknowledgments(bool asyncEnumerable)
    {
        IProducer producer = Substitute.For<IProducer>();
        IProduceStrategyImplementation strategy = new DefaultProduceStrategy().Build(
            Substitute.For<ISilverbackContext>(),
            EndpointConfiguration);
        OutboundEnvelope<TestEventOne>[] envelopes = [CreateEnvelope(producer), CreateEnvelope(producer)];
        using CancellationTokenSource cancellationTokenSource = new();

        Task produceTask = asyncEnumerable
            ? strategy.ProduceAsync(envelopes.ToAsyncEnumerable(), cancellationTokenSource.Token)
            : strategy.ProduceAsync(envelopes, cancellationTokenSource.Token);

        produceTask.IsCompleted.ShouldBeFalse();
        producer.ReceivedCalls().Count().ShouldBe(2);

        await cancellationTokenSource.CancelAsync();

        await Should.ThrowAsync<TaskCanceledException>(produceTask.WaitAsync(Timeout));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callbacks run before the test completes")]
    public async Task ProduceAsync_ShouldNotContinueOnBrokerClientThread_WhenProducingBatch(bool asyncEnumerable)
    {
        using CallbackThread callbackThread = new();
        IProducer producer = Substitute.For<IProducer>();
        producer
            .When(mock => mock.Produce(
                Arg.Any<IOutboundEnvelope>(),
                Arg.Any<Action<IBrokerMessageIdentifier?>>(),
                Arg.Any<Action<Exception>>()))
            .Do(call => callbackThread.Enqueue(() => call.ArgAt<Action<IBrokerMessageIdentifier?>>(1).Invoke(null)));
        IProduceStrategyImplementation strategy = new DefaultProduceStrategy().Build(
            Substitute.For<ISilverbackContext>(),
            EndpointConfiguration);
        OutboundEnvelope<TestEventOne>[] envelopes = [CreateEnvelope(producer), CreateEnvelope(producer)];

        Task produceTask = asyncEnumerable
            ? strategy.ProduceAsync(envelopes.ToAsyncEnumerable(), CancellationToken.None)
            : strategy.ProduceAsync(envelopes, CancellationToken.None);
        Task<bool> continuationTask = ContinueAfterProducingAsync();

        callbackThread.Resume();

        bool hasCompleted = await continuationTask.WaitAsync(Timeout);
        hasCompleted.ShouldBeTrue();

        // Await without synchronization context, like most applications do, and then block until the broker client's thread handles a
        // new message, like a synchronous produce does
        async Task<bool> ContinueAfterProducingAsync()
        {
            await produceTask.ConfigureAwait(false);
            return callbackThread.InvokeAndWait(BlockingWaitTimeout);
        }
    }

    private static OutboundEnvelope<TestEventOne> CreateEnvelope(IProducer producer) =>
        new(new TestEventOne(), null, EndpointConfiguration, producer);

    // Invokes the producer callbacks on a single dedicated thread, like the broker clients do, starting only when resumed
    private sealed class CallbackThread : IDisposable
    {
        private readonly BlockingCollection<Action> _actions = [];

        private readonly ManualResetEventSlim _resumedEvent = new();

        private readonly Thread _thread;

        public CallbackThread()
        {
            _thread = new Thread(Run)
            {
                IsBackground = true,
                Name = "Broker client callbacks"
            };
            _thread.Start();
        }

        public void Enqueue(Action action) => _actions.Add(action);

        public void Resume() => _resumedEvent.Set();

        public bool InvokeAndWait(TimeSpan timeout)
        {
            TaskCompletionSource taskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _actions.Add(() => taskCompletionSource.TrySetResult());
            return taskCompletionSource.Task.Wait(timeout);
        }

        public void Dispose()
        {
            _actions.CompleteAdding();
            _resumedEvent.Set();
            _thread.Join(Timeout);
            _actions.Dispose();
            _resumedEvent.Dispose();
        }

        private void Run()
        {
            _resumedEvent.Wait();

            foreach (Action action in _actions.GetConsumingEnumerable())
            {
                action.Invoke();
            }
        }
    }
}
