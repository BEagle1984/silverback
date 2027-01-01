// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using Silverback.Messaging.Broker;
using Silverback.Tests.Types;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Broker;

public class DeliveryLedgerTests
{
    private readonly DeliveryLedger _ledger;

    private readonly List<string> _resolved = [];

    private bool _isRefusing;

    public DeliveryLedgerTests()
    {
        _ledger = new DeliveryLedger(messages =>
        {
            _resolved.AddRange(messages.Select(message => message.Identifier.ToLogString()));
            return !_isRefusing;
        });
    }

    [Fact]
    public void Add_ShouldIgnoreMessage_WhenSameMessageIsUnresolved()
    {
        Add("1", "1");

        _ledger.Leave(Id("1"), DeliveryOutcome.Skipped);

        IsTracked("1").ShouldBeFalse();
        _resolved.ShouldBe(["1"]);
    }

    [Fact]
    public void Add_ShouldTrackNewDelivery_WhenSameMessageWasResolved()
    {
        Add("1");
        _ledger.Leave(Id("1"), DeliveryOutcome.Skipped);

        Add("1");

        IsTracked("1").ShouldBeTrue();
    }

    [Fact]
    public void Join_ShouldAddDeliveryToTransactionWithoutResolvingIt()
    {
        DeliveryTransaction transaction = new();
        Add("1", "2");

        _ledger.Join(Id("1"), transaction);

        _ledger.GetUnresolved(transaction, null).ShouldBe([Id("1")]);
        _resolved.ShouldBeEmpty();
    }

    [Fact]
    public void Join_ShouldIgnoreUnknownMessage()
    {
        DeliveryTransaction transaction = new();

        _ledger.Join(Id("1"), transaction);
        _ledger.Report(transaction, Id("1"), DeliveryOutcome.Committed);

        _resolved.ShouldBeEmpty();
    }

    [Fact]
    public void Join_ShouldNotDuplicateDelivery_WhenAlreadyInTransaction()
    {
        DeliveryTransaction transaction = new();
        Add("1");

        _ledger.Join(Id("1"), transaction);
        _ledger.Join(Id("1"), transaction);

        transaction.Deliveries.Count.ShouldBe(1);
    }

    [Fact]
    public void Join_ShouldMoveAllDeliveries_WhenInAnotherTransaction()
    {
        DeliveryTransaction messageTransaction = new();
        DeliveryTransaction batchTransaction = new();
        Add("chunk1", "chunk2", "other");
        _ledger.Join(Id("chunk1"), messageTransaction);
        _ledger.Join(Id("chunk2"), messageTransaction);
        _ledger.Join(Id("other"), batchTransaction);

        _ledger.Join(Id("chunk1"), batchTransaction);
        _ledger.Report(messageTransaction, Id("chunk1"), DeliveryOutcome.Committed);

        _resolved.ShouldBeEmpty();

        _ledger.Report(batchTransaction, Id("other"), DeliveryOutcome.Committed);

        _resolved.ShouldBe(["other", "chunk1", "chunk2"], ignoreOrder: true);
    }

    [Fact]
    public void Join_ShouldResolveDelivery_WhenTransactionIsAlreadyCompleted()
    {
        DeliveryTransaction transaction = new();
        Add("1", "2");
        _ledger.Report(transaction, Id("1"), DeliveryOutcome.Committed);

        _ledger.Join(Id("2"), transaction).ShouldBeTrue();

        _resolved.ShouldBe(["1", "2"]);
    }

    [Fact]
    public void Join_ShouldReturnFalse_WhenDeliveryIsNotResolved()
    {
        Add("1");

        _ledger.Join(Id("1"), new DeliveryTransaction()).ShouldBeFalse();
        _ledger.Join(Id("unknown"), new DeliveryTransaction { Outcome = DeliveryOutcome.Committed }).ShouldBeFalse();

        _resolved.ShouldBeEmpty();
    }

    [Fact]
    public void GetUnresolved_ShouldReturnUnresolvedMessagesOfTransactionAndOwnOneUnlessInOtherTransaction()
    {
        DeliveryTransaction transaction = new();
        Add("1", "2", "3", "4");
        _ledger.Join(Id("1"), transaction);
        _ledger.Join(Id("2"), transaction);
        _ledger.Join(Id("4"), new DeliveryTransaction());
        _ledger.Skip([Id("1")]);

        // Received again
        Add("1");

        _ledger.GetUnresolved(transaction, null).ShouldBe([Id("2")]);
        _ledger.GetUnresolved(transaction, Id("2")).ShouldBe([Id("2")]);
        _ledger.GetUnresolved(transaction, Id("3")).ShouldBe([Id("2"), Id("3")]);
        _ledger.GetUnresolved(transaction, Id("4")).ShouldBe([Id("2")]);
        _ledger.GetUnresolved(transaction, Id("unknown")).ShouldBe([Id("2")]);

        _ledger.Report(transaction, Id("2"), DeliveryOutcome.Committed);

        _ledger.GetUnresolved(transaction, Id("2")).ShouldBeEmpty();
    }

    [Fact]
    public void GetUnresolved_ShouldReturnAllUnresolvedMessages()
    {
        Add("1", "2", "3");
        _ledger.Join(Id("1"), new DeliveryTransaction());
        _ledger.Skip([Id("2")]);

        _ledger.GetUnresolved().ShouldBe([Id("1"), Id("3")], true);
    }

    [Fact]
    public void TryDrop_ShouldResolveOnlyDeliveryWithoutTransaction()
    {
        Add("1", "2", "3");
        _ledger.Join(Id("1"), new DeliveryTransaction());
        _ledger.Leave(Id("2"), DeliveryOutcome.Skipped);
        _resolved.Clear();

        _ledger.TryDrop(Id("1")).ShouldBeFalse();
        _ledger.TryDrop(Id("2")).ShouldBeFalse();
        _resolved.ShouldBeEmpty();

        _ledger.TryDrop(Id("3")).ShouldBeTrue();
        _ledger.TryDrop(Id("3")).ShouldBeFalse();
        _resolved.ShouldBe(["3"]);
    }

    [Fact]
    public void Report_ShouldReplaceOutcome_WhenNotResolved()
    {
        DeliveryTransaction transaction = new();
        Add("1");
        _ledger.Report(transaction, Id("1"), DeliveryOutcome.RolledBack);

        _ledger.Report(transaction, Id("1"), DeliveryOutcome.Skipped);

        transaction.Outcome.ShouldBe(DeliveryOutcome.Skipped);
        _resolved.ShouldBe(["1"]);
    }

    [Fact]
    public void Report_ShouldNotReplaceOutcome_WhenResolved()
    {
        DeliveryTransaction transaction = new();
        Add("1");
        _ledger.Report(transaction, Id("1"), DeliveryOutcome.Committed);

        // Received again
        Add("1");
        _ledger.Report(transaction, Id("1"), DeliveryOutcome.RolledBack);

        transaction.Outcome.ShouldBe(DeliveryOutcome.Committed);
        IsTracked("1").ShouldBeTrue();
    }

    [Fact]
    public void Report_ShouldLeaveOwnDeliveryToItsTransaction_WhenItJoinedAnotherOne()
    {
        DeliveryTransaction transaction = new();
        Add("1");
        _ledger.Join(Id("1"), new DeliveryTransaction());

        _ledger.Report(transaction, Id("1"), DeliveryOutcome.Committed);

        _resolved.ShouldBeEmpty();
    }

    // E.g. the messages follow another one that was rolled back
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Report_ShouldReturnWhetherOutcomeWasAccepted(bool isRefused)
    {
        _isRefusing = isRefused;
        DeliveryTransaction transaction = new();
        Add("1");

        _ledger.Report(transaction, Id("1"), DeliveryOutcome.Committed).ShouldBe(!isRefused);

        transaction.IsRefused.ShouldBe(isRefused);
    }

    [Fact]
    public void Report_ShouldReturnSameAnswer_WhenTransactionIsAlreadyCompleted()
    {
        DeliveryTransaction acceptedTransaction = new();
        DeliveryTransaction refusedTransaction = new();
        Add("1", "2");
        _ledger.Report(acceptedTransaction, Id("1"), DeliveryOutcome.Committed);
        _isRefusing = true;
        _ledger.Report(refusedTransaction, Id("2"), DeliveryOutcome.Committed);

        _ledger.Report(acceptedTransaction, Id("1"), DeliveryOutcome.Committed).ShouldBeTrue();
        _isRefusing = false;
        _ledger.Report(refusedTransaction, Id("2"), DeliveryOutcome.Skipped).ShouldBeFalse();

        _resolved.ShouldBe(["1", "2"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TryDrop_ShouldResolveDeliveryAndReturnWhetherItWasAccepted_WhenNotInTransaction(bool isRefused)
    {
        _isRefusing = isRefused;
        Add("1", "2");

        _ledger.TryDrop(Id("1")).ShouldBe(!isRefused);

        _resolved.ShouldBe(["1"]);
        IsTracked("2").ShouldBeTrue();
    }

    [Fact]
    public void TryDrop_ShouldIgnoreMessage_WhenInTransactionOrResolvedOrUnknown()
    {
        Add("1", "2", "3");
        _ledger.Join(Id("1"), new DeliveryTransaction());
        _ledger.Leave(Id("2"), DeliveryOutcome.Committed);
        _ledger.Leave(Id("3"), DeliveryOutcome.Released);
        _resolved.Clear();

        _ledger.TryDrop(Id("1")).ShouldBeFalse();
        _ledger.TryDrop(Id("2")).ShouldBeFalse();
        _ledger.TryDrop(Id("3")).ShouldBeFalse();
        _ledger.TryDrop(Id("4")).ShouldBeFalse();

        _resolved.ShouldBeEmpty();
    }

    [Fact]
    public void Skip_ShouldResolveOnlySpecifiedDeliveries_WhenInTransaction()
    {
        DeliveryTransaction transaction = new();
        Add("1", "2", "3");
        _ledger.Join(Id("1"), transaction);
        _ledger.Join(Id("2"), transaction);
        _ledger.Join(Id("3"), transaction);

        _ledger.Skip([Id("1"), Id("2"), Id("unknown")]);

        transaction.Outcome.ShouldBeNull();
        _resolved.ShouldBe(["1", "2"]);

        _ledger.Report(transaction, Id("1"), DeliveryOutcome.Committed);

        _resolved.ShouldBe(["1", "2", "3"]);
    }

    // The transaction of the message that starts a sequence is the one of the sequence, even if the sequence ignores that message
    [Fact]
    public void Skip_ShouldNotResolveNextDeliveries_WhenMessageStartedSequence()
    {
        DeliveryTransaction batchTransaction = new();
        Add("ignored", "1");

        _ledger.Skip([Id("ignored")]);
        _ledger.Join(Id("1"), batchTransaction);

        _resolved.ShouldBe(["ignored"]);
    }

    [Fact]
    public void Skip_ShouldNotAffectNewDelivery_WhenMessageIsReceivedAgain()
    {
        DeliveryTransaction transaction = new();
        Add("1", "2");
        _ledger.Join(Id("1"), transaction);
        _ledger.Skip([Id("1")]);
        Add("1");

        _ledger.Report(transaction, Id("2"), DeliveryOutcome.Committed);

        _resolved.ShouldBe(["1", "2"]);
        IsTracked("1").ShouldBeTrue();
    }

    [Fact]
    public void Leave_ShouldResolveDelivery_WhenSkipped()
    {
        Add("1");

        _ledger.Leave(Id("1"), DeliveryOutcome.Skipped);

        _resolved.ShouldBe(["1"]);
    }

    [Fact]
    public void Leave_ShouldAddDeliveryToTransactionWithoutResolvingIt_WhenReleased()
    {
        Add("1");

        _ledger.Leave(Id("1"), DeliveryOutcome.Released);

        IsTracked("1").ShouldBeFalse();
        _resolved.ShouldBeEmpty();
    }

    [Fact]
    public void Leave_ShouldBeIgnored_WhenDeliveryIsInTransaction()
    {
        DeliveryTransaction transaction = new();
        Add("1");
        _ledger.Join(Id("1"), transaction);

        _ledger.Leave(Id("1"), DeliveryOutcome.Skipped);

        transaction.Outcome.ShouldBeNull();
        _resolved.ShouldBeEmpty();
    }

    // The function takes other locks: it must be able to wait for another thread that uses the ledger
    [Fact]
    [SuppressMessage("ReSharper", "AccessToModifiedClosure", Justification = "Called after the assignment.")]
    public void OnResolved_ShouldBeCalledWithoutHoldingGate()
    {
        DeliveryLedger ledger = null!;
        bool? isGateFree = null;
        ledger = new DeliveryLedger(_ =>
        {
            isGateFree = Task.Run(() => ledger.GetUnresolved(new DeliveryTransaction(), null)).Wait(TimeSpan.FromSeconds(10));
            return true;
        });
        ledger.Add(new BrokerMessage(Id("1")));

        ledger.Leave(Id("1"), DeliveryOutcome.Committed);

        isGateFree.ShouldBe(true);
    }

    [Fact]
    public void Report_ShouldResolveDelivery_WhenNoFunctionIsSpecified()
    {
        DeliveryLedger ledger = new();
        ledger.Add(new BrokerMessage(Id("1")));

        ledger.Report(new DeliveryTransaction(), Id("1"), DeliveryOutcome.Committed).ShouldBeTrue();

        ledger.GetUnresolved(new DeliveryTransaction(), Id("1")).ShouldBeEmpty();
    }

    // E.g. the reading loop adds a message while a sequence is being committed
    [Fact]
    public async Task AddAndReport_ShouldResolveAllDeliveries_WhenCalledConcurrently()
    {
        const int tasksCount = 4;
        const int messagesCount = 20_000;
        int resolvedCount = 0;
        DeliveryLedger ledger = new(messages =>
        {
            Interlocked.Add(ref resolvedCount, messages.Count);
            return true;
        });

        await Task.WhenAll(Enumerable.Range(0, tasksCount).Select(taskIndex => Task.Run(() => AddAndReport(taskIndex))))
            .WaitAsync(TimeSpan.FromSeconds(30));

        resolvedCount.ShouldBe(tasksCount * messagesCount);

        void AddAndReport(int taskIndex)
        {
            for (int i = 0; i < messagesCount; i++)
            {
                TestOffset identifier = new($"topic{taskIndex}", $"{i}");
                ledger.Add(new BrokerMessage(identifier));
                ledger.Report(new DeliveryTransaction(), identifier, DeliveryOutcome.Committed);
            }
        }
    }

    [Fact]
    public void Add_ShouldReturnNewDelivery_WhenMessageIsNotTracked()
    {
        BrokerMessage message = new(Id("1"));

        Delivery delivery = _ledger.Add(message);
        _ledger.Add(new BrokerMessage(Id("1"))).ShouldBeSameAs(delivery);
        _ledger.Leave(Id("1"), DeliveryOutcome.Committed);
        Delivery nextDelivery = _ledger.Add(new BrokerMessage(Id("1")));

        delivery.Message.ShouldBeSameAs(message);
        delivery.IsResolved.ShouldBeTrue();
        nextDelivery.ShouldNotBeSameAs(delivery);
        nextDelivery.IsResolved.ShouldBeFalse();
    }

    [Fact]
    public void IsResolved_ShouldBeSetOnlyForCommittedAndSkippedDeliveries()
    {
        DeliveryTransaction transaction = new();
        Delivery[] deliveries = [.. Enumerable.Range(1, 5).Select(number => _ledger.Add(new BrokerMessage(Id($"{number}"))))];

        _ledger.Join(Id("1"), transaction);
        _ledger.Join(Id("2"), transaction);
        _ledger.Skip([Id("3")]);
        _ledger.Leave(Id("4"), DeliveryOutcome.Released);
        GetResolved().ShouldBe(["3"]);

        _ledger.Report(transaction, Id("1"), DeliveryOutcome.Committed);

        GetResolved().ShouldBe(["1", "2", "3"]);

        IEnumerable<string> GetResolved() =>
            deliveries.Where(delivery => delivery.IsResolved).Select(delivery => delivery.Message.Identifier.ToLogString());
    }

    [Fact]
    public void AreWaitingForInput_ShouldReturnTrue_WhenTransactionsExpectInput()
    {
        Add("1", "2", "3");
        JoinExpectingInput("1", new DeliveryTransaction());
        JoinExpectingInput("2", new DeliveryTransaction());

        _ledger.AreWaitingForInput([Id("1"), Id("2")]).ShouldBeTrue();
        _ledger.AreWaitingForInput([Id("1"), Id("3")]).ShouldBeFalse();
    }

    [Fact]
    public void AreWaitingForInput_ShouldReturnFalse_WhenTransactionDoesNotExpectInput()
    {
        Add("1");
        _ledger.Join(Id("1"), new DeliveryTransaction());

        _ledger.AreWaitingForInput([Id("1")]).ShouldBeFalse();
    }

    [Fact]
    public void AreWaitingForInput_ShouldReturnFalse_WhenDeliveryIsUnknownOrResolved()
    {
        DeliveryTransaction transaction = new();
        Add("1");
        JoinExpectingInput("1", transaction);
        _ledger.Skip([Id("1")]);

        _ledger.AreWaitingForInput([Id("1")]).ShouldBeFalse();
        _ledger.AreWaitingForInput([Id("2")]).ShouldBeFalse();
    }

    [Fact]
    public void GetWaitingForInput_ShouldReturnOnlyWaitingDeliveries()
    {
        DeliveryTransaction failedTransaction = new();
        Add("1", "2", "3", "4", "5");
        JoinExpectingInput("1", new DeliveryTransaction());
        JoinExpectingInput("2", new DeliveryTransaction());
        _ledger.Join(Id("3"), new DeliveryTransaction());
        JoinExpectingInput("4", failedTransaction);
        _ledger.Report(failedTransaction, Id("4"), DeliveryOutcome.RolledBack);

        _ledger.GetWaitingForInput().ShouldBe([Id("1"), Id("2")], ignoreOrder: true);
    }

    [Fact]
    public void CloseInput_ShouldStopWaitingForGood()
    {
        DeliveryTransaction transaction = new();
        Add("1", "2");
        JoinExpectingInput("1", transaction);

        _ledger.CloseInput(transaction);
        JoinExpectingInput("2", transaction);

        _ledger.AreWaitingForInput([Id("1")]).ShouldBeFalse();
        _ledger.AreWaitingForInput([Id("2")]).ShouldBeFalse();
    }

    [Fact]
    public void Join_ShouldStopWaiting_UntilInputIsExpectedAgain()
    {
        DeliveryTransaction transaction = new();
        Add("chunk1", "chunk2", "next");
        JoinExpectingInput("chunk1", transaction);

        _ledger.Join(Id("chunk2"), transaction);

        _ledger.AreWaitingForInput([Id("chunk1")]).ShouldBeFalse();

        JoinExpectingInput("next", transaction);

        _ledger.AreWaitingForInput([Id("chunk1"), Id("chunk2"), Id("next")]).ShouldBeTrue();
    }

    [Fact]
    public void Join_ShouldFollowInputOfNewTransaction_WhenMovedFromAnotherOne()
    {
        DeliveryTransaction messageTransaction = new();
        DeliveryTransaction batchTransaction = new();
        Add("chunk1", "chunk2");
        JoinExpectingInput("chunk1", messageTransaction);
        JoinExpectingInput("chunk2", messageTransaction);

        _ledger.Join(Id("chunk1"), batchTransaction);

        _ledger.AreWaitingForInput([Id("chunk1")]).ShouldBeFalse();
        _ledger.AreWaitingForInput([Id("chunk2")]).ShouldBeFalse();
    }

    [Theory]
    [InlineData(DeliveryOutcome.RolledBack)]
    [InlineData(DeliveryOutcome.Released)]
    [InlineData(DeliveryOutcome.Stopped)]
    internal void Report_ShouldAcceptOutcome_WhenNothingIsResolved(DeliveryOutcome outcome)
    {
        _isRefusing = true;
        Add("1");

        _ledger.Report(new DeliveryTransaction(), Id("1"), outcome).ShouldBeTrue();

        _resolved.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(DeliveryOutcome.Committed)]
    [InlineData(DeliveryOutcome.Skipped)]
    internal void Report_ShouldResolveAllDeliveries(DeliveryOutcome outcome)
    {
        DeliveryTransaction transaction = new();
        Add("1", "2", "3");
        _ledger.Join(Id("1"), transaction);
        _ledger.Join(Id("2"), transaction);

        _ledger.Report(transaction, Id("1"), outcome);

        transaction.Outcome.ShouldBe(outcome);
        _resolved.ShouldBe(["1", "2"]);
        IsTracked("3").ShouldBeTrue();
    }

    [Theory]
    [InlineData(DeliveryOutcome.RolledBack)]
    [InlineData(DeliveryOutcome.Stopped)]
    [InlineData(DeliveryOutcome.Released)]
    internal void Report_ShouldAddOwnDeliveryToTransactionWithoutResolvingAny(DeliveryOutcome outcome)
    {
        DeliveryTransaction transaction = new();
        Add("1", "2");
        _ledger.Join(Id("2"), transaction);

        _ledger.Report(transaction, Id("1"), outcome);

        transaction.Outcome.ShouldBe(outcome);
        _resolved.ShouldBeEmpty();
        _ledger.GetUnresolved(transaction, null).ShouldBe([Id("2"), Id("1")]);
    }

    [Theory]
    [InlineData(DeliveryOutcome.RolledBack)]
    [InlineData(DeliveryOutcome.Stopped)]
    [InlineData(DeliveryOutcome.Released)]
    internal void AreWaitingForInput_ShouldReturnFalse_WhenTransactionHasOutcome(DeliveryOutcome outcome)
    {
        DeliveryTransaction transaction = new();
        Add("1");
        JoinExpectingInput("1", transaction);

        _ledger.Report(transaction, Id("1"), outcome);

        _ledger.AreWaitingForInput([Id("1")]).ShouldBeFalse();
    }

    private static TestOffset Id(string value) => new("topic", value);

    private void JoinExpectingInput(string value, DeliveryTransaction transaction)
    {
        _ledger.Join(Id(value), transaction);
        _ledger.ExpectInput(transaction);
    }

    private void Add(params string[] values)
    {
        foreach (string value in values)
        {
            _ledger.Add(new BrokerMessage(Id(value)));
        }
    }

    // Returns whether the message is unresolved and no transaction decides its outcome yet
    private bool IsTracked(string value) => _ledger.GetUnresolved(new DeliveryTransaction(), Id(value)).Count > 0;
}
