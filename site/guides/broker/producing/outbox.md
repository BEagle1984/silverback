---
uid: outbox
description: "Use the transactional outbox to publish messages atomically with your database changes, with Entity Framework support, a distributed lock and a health check."
---

# Transactional Outbox

The [transactional outbox pattern](https://microservices.io/patterns/data/transactional-outbox.html) purpose is to reliably update the database and publish the messages in the same atomic transaction. This is achieved storing the outbound messages into a temporary outbox table, whose changes are committed together with the other changes to the rest of the data.

<figure>
	<a href="~/images/diagrams/outbound-outboxtable.svg"><img src="~/images/diagrams/outbound-outboxtable.svg" alt="Transactional outbox: messages are stored in an outbox table and produced by a worker."></a>
    <figcaption>Messages 1, 2 and 3 are stored in the outbox table and produced by a separate thread or process.</figcaption>
</figure>

To implement the outbox you need to reference the storage package for the database you are using, or the one for Entity Framework if you are using it. More details can be found in the <xref:storage> guide.

The messages can be published to the outbox using the regular `IPublisher` but they will be stored in the outbox table and produced by the outbox worker.

> [!Important]
> The current <xref:Silverback.Messaging.Producing.TransactionalOutbox.OutboxWorker> cannot scale horizontally and starting multiple instances will cause the messages to be produced multiple times. The outbox worker relies therefore on the distributed locks to ensure that only one instance is running at a time.

## Configuration

A few things need to be configured to enable the outbox:
* The outbox table must be created in the database (unless using Entity Framework)
* The outbox worker must be configured to process the outbox table
* The desired endpoints must be configured to use the outbox

# [Entity Framework](#tab/ef)
```csharp
services
    .AddSilverback()
    .WithConnectionToMessageBroker(options => options
        .AddKafka()
        .AddEntityFrameworkOutbox()
        .AddOutboxWorker(worker => worker
            .ProcessOutbox(outbox => outbox
                .UseEntityFramework<AppDbContext>())))
    .AddKafkaClients(clients => clients
        .WithBootstrapServers("PLAINTEXT://localhost:9092")
        .AddProducer("producer1", producer => producer
            .Produce<MyMessage>("endpoint1", endpoint => endpoint
                .ProduceTo("my-topic")
                .StoreToOutbox(outbox => outbox
                    .UseEntityFramework<AppDbContext>()))));
```
# [PostgreSQL](#tab/postgres)
```csharp
services
    .AddSilverback()
    .WithConnectionToMessageBroker(options => options
        .AddKafka()
        .AddPostgreSqlOutbox()
        .AddOutboxWorker(worker => worker
            .ProcessOutbox(outbox => outbox
                .UsePostgreSql(connectionString))))
    .AddKafkaClients(clients => clients
        .WithBootstrapServers("PLAINTEXT://localhost:9092")
        .AddProducer("producer1", producer => producer
            .Produce<MyMessage>("endpoint1", endpoint => endpoint
                .ProduceTo("my-topic")
                .StoreToOutbox(outbox => outbox
                    .UsePostgreSql(connectionString)))));
```
# [Sqlite](#tab/sqlite)
```csharp
services
    .AddSilverback()
    .WithConnectionToMessageBroker(options => options
        .AddKafka()
        .AddSqliteOutbox()
        .AddOutboxWorker(worker => worker
            .ProcessOutbox(outbox => outbox
                .UseSqlite(connectionString))))
    .AddKafkaClients(clients => clients
        .WithBootstrapServers("PLAINTEXT://localhost:9092")
        .AddProducer("producer1", producer => producer
            .Produce<MyMessage>("endpoint1", endpoint => endpoint
                .ProduceTo("my-topic")
                .StoreToOutbox(outbox => outbox.UseSqlite(connectionString)))));
```
***

> [!Important]
> The endpoints must have a name assigned to be able to store the messages in the outbox. The name is used by the outbox worker to uniquely identify the actual target endpoint.

### Transactionality

You most probably want the writing to the outbox to be part of the same transaction as the other changes to the database. This is **not** done automatically, and you need to begin and **enlist** the transaction manually.

```csharp
await using (IDbContextTransaction transaction = await dbContext.Database.BeginTransactionAsync())
{
    await using IStorageTransaction storageTransaction = publisher.EnlistDbTransaction(transaction.GetDbTransaction());

    await publisher.PublishAsync(...);
    await publisher.PublishAsync(...);
    await publisher.PublishAsync(...);

    await transaction.CommitAsync();
}
```

The example above shows how to use Entity Framework, but the same applies to any other database access library. The important part is to enlist the transaction in the publisher before publishing the messages, and to dispose the returned <xref:Silverback.Storage.IStorageTransaction> at the end, to be able to enlist another transaction.

> [!Important]
> Enlist the transaction in the same method that publishes the messages, or in one of its callers. If it's enlisted in an asynchronous method that you await before publishing (e.g. the `BeginAsync` method of a unit of work), the messages might be written outside the transaction. Don't enlist or publish in parallel tasks either, since they might share the enlisted transaction.

This step is required even if using the <xref:Silverback.Domain.EntityFrameworkDomainEventsPublisher`1> to automatically publish the domain events when saving the changes to the database.

### Entity Framework DbContext

When using Entity Framework, the `DbContext` must be configured to include the outbox and the locks table (if used). The tables must be provisioned via migrations or by creating them manually.

```csharp
private class AppDbContext : DbContext
{
    ...

    public DbSet<SilverbackOutboxMessage> Outbox { get; set; } = null!;

    public DbSet<SilverbackLock> Locks { get; set; } = null!;
}
```

### Distributed Lock

The default locking mechanism from the selected storage package is automatically used (custom locks table for Entity Framework, advisory locks for PostgreSQL, in-memory for Sqlite, etc.), but you can customize this. The following example shows how to leverage PostgreSQL advisory locks with Entity Framework.

```csharp
.AddOutboxWorker(worker => worker
    .WithDistributedLock(distributedLock => distributedLock
        .UsePostgreSqlAdvisoryLock("outbox", connectionString))
    .ProcessOutbox(outbox => outbox
        .UsePostgreSql(connectionString)))
```

> [!Note]
> Both advisory locks and the custom locks table are implemented in the PostgreSQL storage package. The advisory locks are used by default, but you can switch to the custom locks table using `UsePostgreSqlTable`.

### Retries and Message Order

The outbox worker checks the outbox at a regular interval (500 milliseconds by default) and produces the stored messages in batches.

By default, the message order is enforced: the worker stops processing the batch at the first message that fails to produce, and the next iteration retries from that message. With `DisableMessageOrderEnforcement`, the worker skips the failed messages and goes on with the next ones in the batch, and the next iteration retries the skipped messages.

The next iteration is delayed by the interval or by the retry delay configured with `WithIncrementalRetryDelay` or `WithExponentialRetryDelay`, whichever is longer, when the processing of the batch is aborted or none of its messages could be produced. Otherwise the worker goes on right away with the next batch, so that a failing message doesn't slow down the others. Note that the failing messages are skipped only within a batch: if at least `BatchSize` failing messages are at the head of the queue, they block the messages behind them.

The produce errors are often reported asynchronously (e.g. by the Kafka delivery reports), so the failure might be detected only after the whole batch was handed over to the producer. In that case, the messages following the failed one might already have been produced, even if the message order is enforced, and the next iteration starts right away if any message of the batch was produced.

```csharp
.AddOutboxWorker(worker => worker
    .ProcessOutbox(outbox => outbox
        .UsePostgreSql(connectionString))
    .WithInterval(TimeSpan.FromMilliseconds(100))
    .WithExponentialRetryDelay(TimeSpan.FromSeconds(1), 2, TimeSpan.FromMinutes(5))
    .DisableMessageOrderEnforcement())
```

### Provisioning the Required Tables

The outbox table and the locks table (if used) must be created in the database. If you are using Entity Framework, you can create the tables by running the migrations. If you are using a different storage package, you can normally use the `SilverbackStorageInitializer` to create the necessary tables.

```csharp
await storageInitializer.CreateSqliteOutboxAsync(connectionString);
```

## Health Check

A health check is available to monitor the outbox and alert if messages are taking too long to be produced or the queue is growing too much.

```csharp
.AddHealthChecks()
.AddOutboxCheck(
    maxAge: TimeSpan.FromSeconds(30),
    maxQueueLength: 100)
```

## Additional Resources

- [API Reference](xref:Silverback)
- <xref:storage> guide
