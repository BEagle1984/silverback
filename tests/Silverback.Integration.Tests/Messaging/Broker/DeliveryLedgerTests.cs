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

    public DeliveryLedgerTests()
    {
        _ledger = new DeliveryLedger(messages => _resolved.AddRange(messages.Select(message => message.Identifier.ToLogString())));
    }

    [Fact]
    public void Add_ShouldTrackDeliveriesInReceiveOrder()
    {
        Add("3", "1", "2");

        GetUnexplained().ShouldBe(["3", "1", "2"]);
        _resolved.ShouldBeEmpty();
    }

    [Fact]
    public void Add_ShouldIgnoreMessage_WhenSameMessageIsUnresolved()
    {
        Add("1", "1");

        GetUnexplained().ShouldBe(["1"]);

        _ledger.Leave(Id("1"), DeliveryOutcome.Skipped);

        GetUnexplained().ShouldBeEmpty();
        _resolved.ShouldBe(["1"]);
    }

    [Fact]
    public void Add_ShouldTrackNewDelivery_WhenSameMessageWasResolved()
    {
        Add("1");
        _ledger.Leave(Id("1"), DeliveryOutcome.Skipped);

        Add("1");

        GetUnexplained().ShouldBe(["1"]);
    }

    [Fact]
    public void Join_ShouldExplainDeliveryWithoutResolvingIt()
    {
        Add("1", "2");

        _ledger.Join(Id("1"), new DeliveryTransaction());

        GetUnexplained().ShouldBe(["2"]);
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
        GetUnexplained().ShouldBe(["1"]);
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
        GetUnexplained().ShouldBe(["1"]);
    }

    [Fact]
    public void Leave_ShouldResolveDelivery_WhenSkipped()
    {
        Add("1");

        _ledger.Leave(Id("1"), DeliveryOutcome.Skipped);

        _resolved.ShouldBe(["1"]);
    }

    [Fact]
    public void Leave_ShouldExplainDeliveryWithoutResolvingIt_WhenReleased()
    {
        Add("1");

        _ledger.Leave(Id("1"), DeliveryOutcome.Released);

        GetUnexplained().ShouldBeEmpty();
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

    // There can be any number of them, e.g. if a custom behavior drops the messages
    [Fact]
    public void LeaveUnexplained_ShouldKeepOnlyFirstMessage()
    {
        Add("1", "2", "3", "4");

        _ledger.LeaveUnexplained(Id("2"));
        _resolved.ShouldBeEmpty();

        _ledger.LeaveUnexplained(Id("3"));
        _ledger.LeaveUnexplained(Id("4"));

        _resolved.ShouldBe(["3", "4"]);
        GetUnexplained().ShouldBe(["1", "2"]);
    }

    [Fact]
    public void LeaveUnexplained_ShouldIgnoreMessage_WhenInTransactionOrResolved()
    {
        Add("1", "2", "3", "4");
        _ledger.Join(Id("1"), new DeliveryTransaction());
        _ledger.Leave(Id("2"), DeliveryOutcome.Skipped);
        _ledger.LeaveUnexplained(Id("3"));
        _resolved.Clear();

        _ledger.LeaveUnexplained(Id("1"));
        _ledger.LeaveUnexplained(Id("2"));

        _resolved.ShouldBeEmpty();
        GetUnexplained().ShouldBe(["3", "4"]);
    }

    // The function takes other locks: it must be able to wait for another thread that uses the ledger
    [Fact]
    [SuppressMessage("ReSharper", "AccessToModifiedClosure", Justification = "Called after the assignment.")]
    public void OnResolved_ShouldBeCalledWithoutHoldingGate()
    {
        DeliveryLedger ledger = null!;
        bool? isGateFree = null;
        ledger = new DeliveryLedger(_ =>
            isGateFree = Task.Run(() => ledger.GetUnexplained()).Wait(TimeSpan.FromSeconds(10)));
        ledger.Add(new BrokerMessage(Id("1")));

        ledger.Leave(Id("1"), DeliveryOutcome.Committed);

        isGateFree.ShouldBe(true);
    }

    [Fact]
    public void Report_ShouldResolveDelivery_WhenNoFunctionIsSpecified()
    {
        DeliveryLedger ledger = new();
        ledger.Add(new BrokerMessage(Id("1")));

        ledger.Report(new DeliveryTransaction(), Id("1"), DeliveryOutcome.Committed);

        ledger.GetUnexplained().ShouldBeEmpty();
    }

    // E.g. the reading loop adds a message while a sequence is being committed
    [Fact]
    public async Task AddAndReport_ShouldResolveAllDeliveries_WhenCalledConcurrently()
    {
        const int tasksCount = 4;
        const int messagesCount = 20_000;
        int resolvedCount = 0;
        DeliveryLedger ledger = new(messages => Interlocked.Add(ref resolvedCount, messages.Count));

        await Task.WhenAll(Enumerable.Range(0, tasksCount).Select(taskIndex => Task.Run(() => AddAndReport(taskIndex))))
            .WaitAsync(TimeSpan.FromSeconds(30));

        resolvedCount.ShouldBe(tasksCount * messagesCount);
        ledger.GetUnexplained().ShouldBeEmpty();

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
    public void GetUnresolved_ShouldReturnUnresolvedDeliveriesInReceiveOrder()
    {
        DeliveryTransaction transaction = new();
        Add("1", "2", "3", "4", "5");
        _ledger.Leave(Id("1"), DeliveryOutcome.Released);
        _ledger.Leave(Id("2"), DeliveryOutcome.Skipped);
        _ledger.Report(new DeliveryTransaction(), Id("3"), DeliveryOutcome.Committed);
        _ledger.Join(Id("4"), transaction);

        _ledger.GetUnresolved().Select(delivery => delivery.Message.Identifier.ToLogString()).ShouldBe(["1", "4", "5"]);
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
        Delivery[] deliveries = [.. Enumerable.Range(1, 7).Select(number => _ledger.Add(new BrokerMessage(Id($"{number}"))))];

        _ledger.Join(Id("1"), transaction);
        _ledger.Join(Id("2"), transaction);
        _ledger.Skip([Id("3")]);
        _ledger.Leave(Id("4"), DeliveryOutcome.Released);
        _ledger.LeaveUnexplained(Id("5"));
        _ledger.LeaveUnexplained(Id("6"));
        GetResolved().ShouldBe(["3"]);

        _ledger.Report(transaction, Id("1"), DeliveryOutcome.Committed);

        // The sixth one was removed, but nothing resolved it
        GetResolved().ShouldBe(["1", "2", "3"]);
        _ledger.GetUnresolved().ShouldBe([deliveries[3], deliveries[4], deliveries[6]]);

        IEnumerable<string> GetResolved() =>
            deliveries.Where(delivery => delivery.IsResolved).Select(delivery => delivery.Message.Identifier.ToLogString());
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
        GetUnexplained().ShouldBe(["3"]);
    }

    [Theory]
    [InlineData(DeliveryOutcome.RolledBack)]
    [InlineData(DeliveryOutcome.Stopped)]
    [InlineData(DeliveryOutcome.Released)]
    internal void Report_ShouldExplainDeliveriesWithoutResolvingThem(DeliveryOutcome outcome)
    {
        DeliveryTransaction transaction = new();
        Add("1", "2");
        _ledger.Join(Id("2"), transaction);

        _ledger.Report(transaction, Id("1"), outcome);

        transaction.Outcome.ShouldBe(outcome);
        _resolved.ShouldBeEmpty();
        GetUnexplained().ShouldBeEmpty();
    }

    private static TestOffset Id(string value) => new("topic", value);

    private void Add(params string[] values)
    {
        foreach (string value in values)
        {
            _ledger.Add(new BrokerMessage(Id(value)));
        }
    }

    private IEnumerable<string> GetUnexplained() => _ledger.GetUnexplained().Select(message => message.Identifier.ToLogString());
}
