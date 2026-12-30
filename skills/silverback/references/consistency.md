# Consistency between the database and the broker

| Flow | Use |
|---|---|
| Change the database and publish messages, all or nothing | Transactional outbox |
| Consume messages and change the database, exactly once | Client-side offset storage |
| Consume, change the database and publish | Both, in the same transaction |
| Consume from Kafka and produce to Kafka, without a database | Kafka transactions |

If the subscribers are idempotent, consuming needs none of this: the default at-least-once delivery is enough.

For the outbox and the offsets, **the database transaction must be enlisted explicitly**. Without it, everything seems to work, but the messages or offsets are stored outside the transaction. To enlist it correctly:

- **Enlist in the method that publishes, or in one of its callers.** A transaction enlisted inside an awaited helper, such as `await unitOfWork.BeginAsync()`, may not be enlisted for the caller, whose messages are then produced even if it rolls back.
- **Enlist and publish sequentially, not in parallel tasks.** Parallel tasks can share the enlistment, so a message can end up in the transaction of another task and be lost when that one rolls back.
- **Dispose the returned `IStorageTransaction`** to end the enlistment. Otherwise, the next enlistment or publish in the same flow throws.
- **Enlist once.** In a subscriber with client-side offsets, `offsetStoreScope.EnlistTransaction` covers the outbox too. Calling also `publisher.EnlistDbTransaction` throws.

## Transactional outbox

The messages are written to a table and produced by a background worker. The publishing code still uses `IPublisher`.

```csharp
services
    .AddDbContextFactory<AppDbContext>(options => options.UseNpgsql(connectionString))
    .AddSilverback()
    .WithConnectionToMessageBroker(options => options
        .AddKafka()
        .AddEntityFrameworkOutbox()
        .AddOutboxWorker(worker => worker
            .ProcessOutbox(outbox => outbox.UseEntityFramework<AppDbContext>())))
    .AddKafkaClients(clients => clients
        .WithBootstrapServers("PLAINTEXT://localhost:9092")
        .AddProducer("orders-producer", producer => producer
            .Produce<OrderExported>("orders-out", endpoint => endpoint
                .ProduceTo("orders")
                .StoreToOutbox(outbox => outbox.UseEntityFramework<AppDbContext>()))));
```

```csharp
await using IDbContextTransaction transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
await using IStorageTransaction storageTransaction = publisher.EnlistDbTransaction(transaction.GetDbTransaction());

dbContext.Orders.Add(order);
await dbContext.SaveChangesAsync(cancellationToken);
await publisher.PublishAsync(new OrderExported(order.Id, order.Total), cancellationToken);

await transaction.CommitAsync(cancellationToken);
```

Requirements:

- The producer endpoint has a name (`"orders-out"`), which the worker uses to find it.
- Both the outbox and the worker are configured. Without the worker, the messages stay in the table.
- With Entity Framework (`Silverback.Storage.EntityFramework`):
  - The context is registered with `AddDbContextFactory`, which also registers the scoped `AppDbContext`.
  - The context contains the tables, created with a migration.
  - The context has a second public constructor taking only the connection, which Silverback calls to join the enlisted transaction. Repeat there the options that affect the model, such as a naming convention.

```csharp
public class AppDbContext : DbContext
{
    [ActivatorUtilitiesConstructor]
    public AppDbContext(DbContextOptions<AppDbContext> options)
        : base(options)
    {
    }

    public AppDbContext(DbConnection connection)
        : base(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connection).Options)
    {
    }

    public DbSet<SilverbackOutboxMessage> Outbox { get; set; } = null!;

    public DbSet<SilverbackLock> Locks { get; set; } = null!;
}
```

Without Entity Framework, use `Silverback.Storage.PostgreSql` (`AddPostgreSqlOutbox()` and `UsePostgreSql(connectionString)`) and create the tables with `SilverbackStorageInitializer`.

Guide: <https://silverback-messaging.net/guides/broker/producing/outbox.html>

## Client-side offset storage

The consumer stores its offsets in the application's database, in the same transaction as the changes. Register the store with `AddEntityFrameworkKafkaOffsetStore()`, add a `DbSet<SilverbackStoredOffset>` to the context, and configure the consumer. The context needs the same registration and the same second constructor as [for the outbox](#transactional-outbox).

```csharp
.AddConsumer("orders-consumer", consumer => consumer
    .WithGroupId("billing")
    .DisableOffsetsCommit()
    .StoreOffsetsClientSide(offsetStore => offsetStore.UseEntityFramework<AppDbContext>())
    .Consume<OrderExported>("orders-in", endpoint => endpoint
        .ConsumeFrom("orders")))
```

The subscriber takes the `KafkaOffsetStoreScope`, enlists the transaction and stores the offsets before committing:

```csharp
public async Task OnOrderExportedAsync(
    OrderExported message,
    KafkaOffsetStoreScope offsetStoreScope,
    AppDbContext dbContext,
    CancellationToken cancellationToken)
{
    await using IDbContextTransaction transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
    await using IStorageTransaction storageTransaction = offsetStoreScope.EnlistTransaction(transaction.GetDbTransaction());

    dbContext.Invoices.Add(new Invoice { OrderId = message.OrderId, Total = message.Total });
    await dbContext.SaveChangesAsync(cancellationToken);
    await offsetStoreScope.StoreOffsetsAsync();

    await transaction.CommitAsync(cancellationToken);
}
```

Guide: <https://silverback-messaging.net/guides/broker/consuming/kafka/offset.html>

## Kafka transactions

Configure `EnableTransactions("transactional-id")` on the producer and publish within a transaction. It's aborted when disposed without a commit:

```csharp
using IKafkaTransaction transaction = publisher.InitKafkaTransaction();

await publisher.PublishAsync(new OrderExported(1, 42));
await publisher.PublishAsync(new OrderExported(2, 42));

transaction.Commit();
```

- All messages of the transaction must go through the same producer, which can then publish only within a transaction. Declare the dead-letter endpoints of the error policies in another producer.
- The transactional id must be unique for each running instance: an instance starting with the same id shuts out the other one.
- Transactions running at the same time in one process, such as in web requests, need different ids: pass a suffix from a small, stable set to `InitKafkaTransaction("slot-1")`. Each suffix creates a producer.
- Call `InitKafkaTransaction` in the method that publishes or in one of its callers, as when enlisting a database transaction.

To commit the consumed offsets in the same transaction, configure `SendOffsetsToTransaction()` on the consumer.

Guide: <https://silverback-messaging.net/guides/broker/producing/kafka/transactions.html>
