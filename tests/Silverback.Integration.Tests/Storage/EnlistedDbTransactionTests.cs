// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using NSubstitute;
using Shouldly;
using Silverback.Storage;
using Xunit;

namespace Silverback.Tests.Integration.Storage;

public class EnlistedDbTransactionTests
{
    [Fact]
    public void IsOpen_ShouldReturnTrue_WhenTransactionIsNotCompleted() =>
        EnlistedDbTransaction.IsOpen(Track(new TestTransaction(new TestConnection()))).ShouldBeTrue();

    [Fact]
    public void IsOpen_ShouldReturnTrue_WhenTransactionIsNotDbTransaction()
    {
        IStorageTransaction storageTransaction = Substitute.For<IStorageTransaction>();
        storageTransaction.UnderlyingTransaction.Returns(new object());
        EnlistedDbTransaction.Track(storageTransaction);

        EnlistedDbTransaction.IsOpen(storageTransaction).ShouldBeTrue();
    }

    [Fact]
    public void IsOpen_ShouldReturnFalse_WhenConnectionIsNotSetAnymore()
    {
        TestTransaction transaction = new(new TestConnection());
        IStorageTransaction storageTransaction = Track(transaction);

        transaction.GetConnection = () => null;

        EnlistedDbTransaction.IsOpen(storageTransaction).ShouldBeFalse();
    }

    [Fact]
    public void IsOpen_ShouldReturnFalse_WhenConnectionCannotBeReadAnymore()
    {
        TestTransaction transaction = new(new TestConnection());
        IStorageTransaction storageTransaction = Track(transaction);

        transaction.GetConnection = () => throw new ObjectDisposedException("transaction");

        EnlistedDbTransaction.IsOpen(storageTransaction).ShouldBeFalse();
    }

    [Fact]
    public void IsOpen_ShouldReturnFalse_WhenIsolationLevelCannotBeReadAnymore()
    {
        TestTransaction transaction = new(new TestConnection());
        IStorageTransaction storageTransaction = Track(transaction);

        transaction.GetIsolationLevel = () => throw new InvalidOperationException("Completed.");

        EnlistedDbTransaction.IsOpen(storageTransaction).ShouldBeFalse();
    }

    [Fact]
    public void IsOpen_ShouldReturnFalse_WhenConnectionIsNotSetWhileEnlisting() =>
        EnlistedDbTransaction.IsOpen(Track(new TestTransaction(new TestConnection()) { GetConnection = () => null })).ShouldBeFalse();

    [Theory]
    [InlineData(typeof(InvalidOperationException))]
    [InlineData(typeof(NotSupportedException))]
    public void IsOpen_ShouldReturnFalse_WhenConnectionCannotBeReadWhileEnlisting(Type exceptionType)
    {
        TestTransaction transaction = new(new TestConnection())
        {
            GetConnection = () => throw (Exception)Activator.CreateInstance(exceptionType)!
        };

        EnlistedDbTransaction.IsOpen(Track(transaction)).ShouldBeFalse();
    }

    [Fact]
    public void Track_ShouldRethrow_WhenConnectionFailsForAnotherReason()
    {
        TestTransaction transaction = new(new TestConnection()) { GetConnection = () => throw new ArithmeticException() };

        Should.Throw<ArithmeticException>(() => Track(transaction));
    }

    [Fact]
    public void IsOpen_ShouldReturnTrue_WhenThereIsNoUnderlyingTransaction() =>
        EnlistedDbTransaction.IsOpen(Substitute.For<IStorageTransaction>()).ShouldBeTrue();

    // The connection object can be reused, e.g. by a pooled DbContext
    [Fact]
    public void IsOpen_ShouldReturnFalse_WhenConnectionIsClosedAndOpenedAgain()
    {
        TestConnection connection = new();
        IStorageTransaction storageTransaction = Track(new TestTransaction(connection));

        connection.Close();
        EnlistedDbTransaction.IsOpen(storageTransaction).ShouldBeFalse();
        connection.Open();
        IStorageTransaction nextStorageTransaction = Track(new TestTransaction(connection));

        EnlistedDbTransaction.IsOpen(storageTransaction).ShouldBeFalse();
        EnlistedDbTransaction.IsOpen(nextStorageTransaction).ShouldBeTrue();
        connection.HandlersCount.ShouldBe(1);
    }

    [Fact]
    public void Track_ShouldNotConsiderTransactionOpenAgain_WhenEnlistedAgain()
    {
        TestConnection connection = new();
        IStorageTransaction storageTransaction = Track(new TestTransaction(connection));
        connection.Close();
        connection.Open();

        EnlistedDbTransaction.Track(storageTransaction);

        EnlistedDbTransaction.IsOpen(storageTransaction).ShouldBeFalse();
    }

    private static IStorageTransaction Track(DbTransaction transaction)
    {
        IStorageTransaction storageTransaction = Substitute.For<IStorageTransaction>();
        storageTransaction.UnderlyingTransaction.Returns(transaction);
        EnlistedDbTransaction.Track(storageTransaction);

        return storageTransaction;
    }

    private sealed class TestTransaction : DbTransaction
    {
        public TestTransaction(TestConnection connection)
        {
            GetConnection = () => connection;
        }

        public Func<DbConnection?> GetConnection { get; set; }

        public Func<IsolationLevel> GetIsolationLevel { get; set; } = () => IsolationLevel.ReadCommitted;

        public override IsolationLevel IsolationLevel => GetIsolationLevel.Invoke();

        protected override DbConnection? DbConnection => GetConnection.Invoke();

        public override void Commit() => throw new NotSupportedException();

        public override void Rollback() => throw new NotSupportedException();
    }

    private sealed class TestConnection : DbConnection
    {
        private StateChangeEventHandler? _stateChange;

        public override event StateChangeEventHandler? StateChange
        {
            add
            {
                _stateChange += value;
                HandlersCount++;
            }
            remove => _stateChange -= value;
        }

        public int HandlersCount { get; private set; }

        [AllowNull]
        public override string ConnectionString { get; set; } = "";

        public override string Database => "";

        public override string DataSource => "";

        public override string ServerVersion => "";

        public override ConnectionState State => ConnectionState.Open;

        public override void Open() => _stateChange?.Invoke(this, new StateChangeEventArgs(ConnectionState.Closed, ConnectionState.Open));

        public override void Close() => _stateChange?.Invoke(this, new StateChangeEventArgs(ConnectionState.Open, ConnectionState.Closed));

        public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => throw new NotSupportedException();

        protected override DbCommand CreateDbCommand() => throw new NotSupportedException();
    }
}
