// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Producing.TransactionalOutbox;
using Silverback.Testing;
using Silverback.Tests.Logging;
using Xunit;

namespace Silverback.Tests.Integration.Testing.Testing;

public partial class TestingHelperTests
{
    private const string ConsumedTimeoutMessage = "Timeout elapsed before all messages could be consumed and processed";

    private static readonly string[] EndpointNames = ["topic1", "topic2"];

    private static readonly Dictionary<string, Func<TestingHelper, ValueTask>> EndpointNamesOverloads = new()
    {
        ["params"] = testingHelper => testingHelper.WaitUntilAllMessagesAreConsumedAsync(EndpointNames),
        ["timeout"] = testingHelper => testingHelper.WaitUntilAllMessagesAreConsumedAsync(TestTimeout, EndpointNames),
        ["throw"] = testingHelper => testingHelper.WaitUntilAllMessagesAreConsumedAsync(true, EndpointNames),
        ["throw+timeout"] = testingHelper => testingHelper.WaitUntilAllMessagesAreConsumedAsync(true, TestTimeout, EndpointNames),
        ["token"] = testingHelper => testingHelper.WaitUntilAllMessagesAreConsumedAsync(CancellationToken.None, EndpointNames),
        ["throw+token"] = testingHelper => testingHelper.WaitUntilAllMessagesAreConsumedAsync(true, CancellationToken.None, EndpointNames)
    };

    private static readonly Dictionary<string, Func<TestingHelper, CancellationToken, ValueTask>> TimeoutOverloads = new()
    {
        ["timeout"] = (testingHelper, _) => testingHelper.WaitUntilAllMessagesAreConsumedAsync(WaitTimeout, EndpointNames),
        ["throw+timeout"] = (testingHelper, _) => testingHelper.WaitUntilAllMessagesAreConsumedAsync(true, WaitTimeout),
        ["throw+timeout+endpoints"] = (testingHelper, _) => testingHelper.WaitUntilAllMessagesAreConsumedAsync(true, WaitTimeout, EndpointNames),
        ["token"] = (testingHelper, token) => testingHelper.WaitUntilAllMessagesAreConsumedAsync(token, EndpointNames),
        ["throw+token"] = (testingHelper, token) => testingHelper.WaitUntilAllMessagesAreConsumedAsync(true, token, EndpointNames)
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task WaitUntilConnectedAsync_ShouldReturnRightAway_WhenNoConsumerIsRegistered(bool registerEmptyCollection)
    {
        TestTestingHelper testingHelper = registerEmptyCollection
            ? CreateTestingHelper(services => services.AddSingleton<IConsumerCollection>(new ConsumerCollection()))
            : CreateTestingHelper();

        return Should.NotThrowAsync(testingHelper.WaitUntilConnectedAsync(new CancellationToken(true)).AsTask().WaitAsync(TestTimeout));
    }

    [Fact]
    public async Task WaitUntilConnectedAsync_ShouldComplete_WhenConsumersConnect()
    {
        IConsumerStatusInfo statusInfo = Substitute.For<IConsumerStatusInfo>();
        statusInfo.Status.Returns(ConsumerStatus.Started, ConsumerStatus.Started, ConsumerStatus.Connected);
        IConsumer consumer = Substitute.For<IConsumer>();
        consumer.StatusInfo.Returns(statusInfo);
        TestTestingHelper testingHelper = CreateTestingHelper(
            services => services.AddSingleton<IConsumerCollection>(new ConsumerCollection { consumer }));

        await testingHelper.WaitUntilConnectedAsync().AsTask().WaitAsync(TestTimeout);

        _ = statusInfo.Received(3).Status;
    }

    [Fact]
    public async Task WaitUntilConnectedAsync_ShouldThrowTimeoutException_WhenConsumerDoesNotConnectWithinTimeout()
    {
        TestingHelper testingHelper = CreateTestingHelper(ConsumerStatus.Started);

        TimeoutException exception = await Should.ThrowAsync<TimeoutException>(
            testingHelper.WaitUntilConnectedAsync(true, WaitTimeout).AsTask().WaitAsync(TestTimeout));

        exception.Message.ShouldBe("Timeout elapsed before the consumers successfully established a connection");
    }

    [Fact]
    public async Task WaitUntilConnectedAsync_ShouldThrowTimeoutException_WhenTokenIsCanceledBeforeConsumerConnects()
    {
        TestingHelper testingHelper = CreateTestingHelper(ConsumerStatus.Started);

        TimeoutException exception = await Should.ThrowAsync<TimeoutException>(
            testingHelper.WaitUntilConnectedAsync(new CancellationToken(true)).AsTask().WaitAsync(TestTimeout));

        exception.Message.ShouldBe("Timeout elapsed before the consumers successfully established a connection");
    }

    [Fact]
    public Task WaitUntilConnectedAsync_ShouldNotThrow_WhenConsumerDoesNotConnectWithinTimeoutAndThrowTimeoutExceptionIsFalse()
    {
        TestingHelper testingHelper = CreateTestingHelper(ConsumerStatus.Started);

        return Should.NotThrowAsync(testingHelper.WaitUntilConnectedAsync(false, WaitTimeout).AsTask().WaitAsync(TestTimeout));
    }

    [Theory]
    [InlineData("params")]
    [InlineData("timeout")]
    [InlineData("throw")]
    [InlineData("throw+timeout")]
    [InlineData("token")]
    [InlineData("throw+token")]
    public async Task WaitUntilAllMessagesAreConsumedAsync_ShouldWaitForSpecifiedEndpoints(string overload)
    {
        List<IReadOnlyCollection<string>> waitedEndpointNames = [];
        TestTestingHelper testingHelper = CreateTestingHelper();
        testingHelper.WaitAction = (endpointNames, _) =>
        {
            waitedEndpointNames.Add(endpointNames);
            return Task.CompletedTask;
        };

        await EndpointNamesOverloads[overload].Invoke(testingHelper).AsTask().WaitAsync(TestTimeout);

        waitedEndpointNames.ShouldHaveSingleItem().ShouldBe(EndpointNames);
    }

    [Fact]
    public async Task WaitUntilAllMessagesAreConsumedAsync_ShouldWaitForAllEndpoints_WhenNoEndpointIsSpecified()
    {
        List<IReadOnlyCollection<string>> waitedEndpointNames = [];
        List<CancellationToken> cancellationTokens = [];
        TestTestingHelper testingHelper = CreateTestingHelper();
        testingHelper.WaitAction = (endpointNames, cancellationToken) =>
        {
            waitedEndpointNames.Add(endpointNames);
            cancellationTokens.Add(cancellationToken);
            return Task.CompletedTask;
        };

        await testingHelper.WaitUntilAllMessagesAreConsumedAsync(true).AsTask().WaitAsync(TestTimeout);

        waitedEndpointNames.ShouldHaveSingleItem().ShouldBeEmpty();
        cancellationTokens.ShouldHaveSingleItem().CanBeCanceled.ShouldBeTrue();
    }

    [Fact]
    public async Task WaitUntilAllMessagesAreConsumedAsync_ShouldWaitForAllEndpoints_WhenEndpointNamesArrayIsNull()
    {
        List<IReadOnlyCollection<string>> waitedEndpointNames = [];
        TestTestingHelper testingHelper = CreateTestingHelper();
        testingHelper.WaitAction = (endpointNames, _) =>
        {
            waitedEndpointNames.Add(endpointNames);
            return Task.CompletedTask;
        };

        await WaitUntilAllMessagesAreConsumedWithoutNullableAnnotationsAsync(testingHelper).AsTask().WaitAsync(TestTimeout);

        waitedEndpointNames.ShouldHaveSingleItem().ShouldBeEmpty();
    }

    [Theory]
    [InlineData("timeout")]
    [InlineData("throw+timeout")]
    [InlineData("throw+timeout+endpoints")]
    [InlineData("token")]
    [InlineData("throw+token")]
    public async Task WaitUntilAllMessagesAreConsumedAsync_ShouldThrowTimeoutException_WhenMessagesAreNotConsumedInTime(string overload)
    {
        TestTestingHelper testingHelper = CreateTestingHelper();
        testingHelper.WaitAction = (_, cancellationToken) => Task.Delay(Timeout.Infinite, cancellationToken);
        using CancellationTokenSource cancellationTokenSource = new(WaitTimeout);

        TimeoutException exception = await Should.ThrowAsync<TimeoutException>(
            TimeoutOverloads[overload].Invoke(testingHelper, cancellationTokenSource.Token).AsTask().WaitAsync(TestTimeout));

        exception.Message.ShouldBe(ConsumedTimeoutMessage);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WaitUntilAllMessagesAreConsumedAsync_ShouldLogWarning_WhenMessagesAreNotConsumedInTimeAndThrowTimeoutExceptionIsFalse(
        bool specifyEndpoints)
    {
        LoggerSubstitute<TestTestingHelper> logger = new(LogLevel.Trace);
        TestTestingHelper testingHelper = CreateTestingHelper(logger: logger);

        // Like a wait canceled by its timeout, deterministically
        testingHelper.WaitAction = (_, _) => Task.FromException(new OperationCanceledException());

        ValueTask waitTask = specifyEndpoints
            ? testingHelper.WaitUntilAllMessagesAreConsumedAsync(false, TestTimeout, EndpointNames)
            : testingHelper.WaitUntilAllMessagesAreConsumedAsync(false, TestTimeout);
        await waitTask.AsTask().WaitAsync(TestTimeout);

        logger.Received(LogLevel.Warning, typeof(OperationCanceledException), ConsumedTimeoutMessage);
    }

    [Fact]
    public async Task WaitUntilAllMessagesAreConsumedAsync_ShouldWaitForOutboxBeforeAndAfterConsuming()
    {
        IOutboxWorker outboxWorker = Substitute.For<IOutboxWorker>();

        // Not empty at first, then empty, then not empty again after the first pass (as if a subscriber wrote to the outbox)
        outboxWorker.GetLengthAsync().Returns(
            Task.FromResult(1),
            Task.FromResult(0),
            Task.FromResult(1),
            Task.FromResult(0));
        using OutboxWorkerService outboxWorkerService = CreateOutboxWorkerService(outboxWorker);
        List<int> outboxChecksBeforeEachPass = [];
        TestTestingHelper testingHelper = CreateTestingHelper(outboxWorkerService);
        testingHelper.WaitAction = (_, _) =>
        {
            outboxChecksBeforeEachPass.Add(outboxWorker.ReceivedCalls().Count());
            return Task.CompletedTask;
        };

        await testingHelper.WaitUntilAllMessagesAreConsumedAsync(TestTimeout).AsTask().WaitAsync(TestTimeout);

        outboxChecksBeforeEachPass.ShouldBe([2, 4]);
        outboxWorker.ReceivedCalls().Count().ShouldBe(5);
    }

    [Fact]
    public async Task WaitUntilOutboxIsEmptyAsync_ShouldComplete_WhenOutboxIsEmptied()
    {
        IOutboxWorker outboxWorker = Substitute.For<IOutboxWorker>();
        outboxWorker.GetLengthAsync().Returns(Task.FromResult(1), Task.FromResult(0));
        using OutboxWorkerService outboxWorkerService = CreateOutboxWorkerService(outboxWorker);
        TestTestingHelper testingHelper = CreateTestingHelper(outboxWorkerService);

        await testingHelper.WaitUntilOutboxIsEmptyAsync().AsTask().WaitAsync(TestTimeout);

        await outboxWorker.Received(2).GetLengthAsync();
    }

    [Fact]
    public async Task WaitUntilOutboxIsEmptyAsync_ShouldThrowTimeoutException_WhenOutboxIsNotEmptiedInTime()
    {
        IOutboxWorker outboxWorker = Substitute.For<IOutboxWorker>();
        outboxWorker.GetLengthAsync().Returns(Task.FromResult(1));
        using OutboxWorkerService outboxWorkerService = CreateOutboxWorkerService(outboxWorker);
        TestTestingHelper testingHelper = CreateTestingHelper(outboxWorkerService);

        TimeoutException exception = await Should.ThrowAsync<TimeoutException>(
            testingHelper.WaitUntilOutboxIsEmptyAsync(WaitTimeout).AsTask().WaitAsync(TestTimeout));

        exception.Message.ShouldBe("Timeout elapsed before the outbox was emptied");
    }

    [Fact]
    public async Task WaitUntilOutboxIsEmptyAsync_ShouldThrowOperationCanceledException_WhenTokenIsCanceled()
    {
        IOutboxWorker outboxWorker = Substitute.For<IOutboxWorker>();
        outboxWorker.GetLengthAsync().Returns(Task.FromResult(1));
        using OutboxWorkerService outboxWorkerService = CreateOutboxWorkerService(outboxWorker);
        TestTestingHelper testingHelper = CreateTestingHelper(outboxWorkerService);

        await Should.ThrowAsync<OperationCanceledException>(
            testingHelper.WaitUntilOutboxIsEmptyAsync(new CancellationToken(true)).AsTask().WaitAsync(TestTimeout));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public async Task IsOutboxEmptyAsync_ShouldReturnWhetherOutboxIsEmpty(int length, bool expectedResult)
    {
        IOutboxWorker outboxWorker = Substitute.For<IOutboxWorker>();
        outboxWorker.GetLengthAsync().Returns(Task.FromResult(length));
        using OutboxWorkerService outboxWorkerService = CreateOutboxWorkerService(outboxWorker);
        TestTestingHelper testingHelper = CreateTestingHelper(outboxWorkerService);

        bool isEmpty = await testingHelper.IsOutboxEmptyAsync();

        isEmpty.ShouldBe(expectedResult);
    }

    [SuppressMessage("ReSharper", "AssignNullToNotNullAttribute", Justification = "Simulates a caller without the nullable annotations")]
    [SuppressMessage("ReSharper", "UnusedNullableDirective", Justification = "Needed by the compiler, unlike ReSharper")]
    private static ValueTask WaitUntilAllMessagesAreConsumedWithoutNullableAnnotationsAsync(TestingHelper testingHelper) =>
#nullable disable
        testingHelper.WaitUntilAllMessagesAreConsumedAsync((string[])null);
}
