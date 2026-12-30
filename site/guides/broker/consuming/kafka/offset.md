---
uid: kafka-offset
description: "Store Kafka consumer offsets in your own database with Silverback client-side offset storage for exactly-once processing with respect to your data."
---

# Kafka Offset Storage

Silverback can store Kafka consumer offsets **outside of Kafka**, using its storage layer (in-memory or a database). This is sometimes referred to as *client-side offset storage*.

This feature is primarily meant to enable **exactly-once processing** *with respect to your own database*, by persisting:

* your business changes (e.g., inserts/updates), and
* the “I have processed up to offset X” marker

in the **same database transaction**.

If the transaction commits, both the data and the new offset are persisted. If it rolls back and the subscriber fails, neither is persisted and the messages will be re-consumed, unless the [error policies](xref:error-policies) skip or move them: their offsets are then stored outside the failed transaction, so that they aren't skipped or moved again. The offsets of the messages that are discarded without reaching the subscribers (e.g., a duplicated chunk or the chunks of an incomplete chunked message) are stored as well, unless a batch or another sequence is in progress (see below). They aren't stored either if the consumer is stopping, or the partition was sought, or is being revoked or rolled back: the messages are then consumed again.

Like the Kafka commit, the stored offset never passes a message of the same partition that isn't processed yet, even when the Kafka offsets commit is disabled:

* If a previous message, batch or sequence is still being processed, or is rolled back, the offset isn't stored. Once the previous messages are processed, it's stored together with theirs.
* If a custom sequence, or a chunked message processed [incrementally](xref:consuming-chunking#buffered-or-incremental-processing), was interrupted because the consumer is stopping, or the partition was sought or is being revoked, `StoreOffsetsAsync` stores nothing: it's consumed again from the beginning.
* A stored offset never moves back, unless the partition is consumed again from a previous position (e.g. after a seek or a retry).

Call `StoreOffsetsAsync` once the loop over a batch or custom sequence ended, or after reading the whole chunked message. If you call it before, it stores the offsets of the previous messages only, and not the one of the message being processed. Without a transaction, Silverback stores the rest once the subscriber returned. With one, see the [rules](#rules).

An offset can be committed to Kafka without being stored. This applies to a message that is filtered out, unhandled, discarded or skipped while a batch or another sequence is in progress, and to a message dropped by a [custom behavior](xref:consumer-behaviors#custom-behaviors) sorted before the <xref:Silverback.Messaging.Consuming.Transaction.TransactionHandlerConsumerBehavior>, or by one that drops the first message of a batch or custom sequence. With batch processing, a message that is filtered out, unhandled or dropped isn't stored even when no batch is in progress. It rarely happens to a processed message as well, if the previous ones are completed right after its offset was left out. The offset is then stored with the next processed message of the partition. If the consumer is restarted (or the partition is reassigned) before, the message is consumed again.

If the partition is revoked while a message is being processed, its offset is stored anyway when the message is committed (atomically with your changes, if stored in your transaction), so that the message isn't processed again after the partition is reassigned. The offsets of the skipped or moved messages of a revoked partition aren't stored instead, so these messages are consumed again by the next owner of the partition. The same applies to a message that is skipped or moved after its partition was [sought](xref:kafka-subscription#pause-resume-and-seek).

If the partition is lost instead of being revoked (e.g. after a session timeout), another consumer may already be processing it. From when the consumer is notified, the offsets of the messages still being processed aren't stored anymore: `StoreOffsetsAsync` returns without storing anything, and the messages are processed again by the next owner of the partition. Your transaction is still committed, without the offset, so your changes are saved a second time: make them idempotent to tolerate a lost partition.

Some offsets can still be stored after the loss, also over the ones of the new owner. An offset stored right before the notification can still be saved, e.g. when your transaction is committed. The consumer isn't notified while it doesn't poll because the buffer of a partition is full (see `LimitBackpressure` in <xref:consuming>). If it exceeded `max.poll.interval.ms`, it's notified only once all its subscribers returned, and their offsets are stored until then.

If the partition is assigned to the same consumer again before the subscribers returned, the client reconnects: the `CancellationToken` of all its subscribers is canceled and, once they returned, the consumer starts from the stored offsets. No partition is consumed in the meantime, so let the subscribers return as soon as their token is canceled. As after any reconnection, the partitions that you paused are consumed again. If only other partitions are assigned in the meantime, their stored offsets are read while the lost messages are still being processed (unless the partitions are assigned cooperatively, since the others then stay assigned): if that read waits for the transaction of a subscriber (e.g. SQL Server without snapshot isolation) and times out, the client reconnects, or the consumer stops if the auto recovery is disabled.

Once a partition restarted after a <xref:Silverback.Messaging.Broker.IKafkaConsumer.Seek(Confluent.Kafka.TopicPartitionOffset)>, only the offsets committed since then count: the messages before the last committed one can be stored again as they are consumed again, while the offsets of the messages received before the seek aren't stored anymore. After seeking back, the first offset stored replaces the greater one, so a restart or a reconnection continues from there. A custom `IKafkaOffsetStore` must support it, see <xref:Silverback.Messaging.Consuming.KafkaOffsetStore.IKafkaOffsetStore>.

> [!Important]
> Until the first offset of a partition is stored (or committed to Kafka), the consumer starts from the position defined by `auto.offset.reset` whenever the partition is assigned. With the default (`latest`), the messages not yet processed are skipped if the client reconnects, or if the partition is lost or assigned to another consumer. Use `AutoResetOffsetToEarliest()` with a client-side offset store, not to skip them.

> [!Note]
> If the offsets of a skipped or moved message cannot be stored, the store is retried once and then the error is logged (`SkippedOffsetsStoreError`, see [Logging](xref:logging)). The message is skipped or moved anyway and the stored offsets are updated by the next processed message. If the consumer is restarted (or the partition is reassigned) before, the message is consumed and skipped or moved again.

> [!Important]
> Client-side offset storage is not a Kafka feature. It’s an application pattern.
> Silverback deliberately repositions the consumer based on the offsets stored in your chosen storage, instead of relying on the server-side Kafka offsets.
> You can even disable storing the offsets in the Kafka broker using `DisableOffsetsCommit()`.

## When to Use It

Use client-side offset storage when your application:
* processes incoming messages and writes to a database
* needs deterministic recovery after crashes/restarts
* wants to avoid the classic “processed but offset not committed” / “offset committed but processing rolled back” failure modes

This pairs well with the <xref:outbox> if your consuming flow produces new messages as part of the same unit of work.

## How It Works (High Level)

1. As messages are processed, Silverback tracks the offsets that are safe to mark as processed. 
2. When offsets are stored, they are written to the configured store.
3. When the consumer reconnects (or partitions are assigned), Silverback loads the stored offsets and repositions the consumer accordingly.

## Configuration

The configuration has two parts:

1. Register the offset store implementation (storage package)
2. Enable client-side offset storage on the consumer

All examples below intentionally call `.DisableOffsetsCommit()` so that Kafka broker offsets aren’t used.

### In-Memory Offset Store

Use this for development/testing only (offsets are lost on process restart).

```csharp
services
    .AddSilverback()
    .WithConnectionToMessageBroker(options => options
        .AddKafka()
        .AddInMemoryKafkaOffsetStore())
    .AddKafkaClients(clients => clients
        .WithBootstrapServers("PLAINTEXT://localhost:9092")
        .AddConsumer(consumer => consumer
            .WithGroupId("my-group")
            .AutoResetOffsetToEarliest()
            .DisableOffsetsCommit()
            .StoreOffsetsClientSide(offsetStore => offsetStore.UseMemory())
            .Consume(endpoint => endpoint
                .ConsumeFrom("my-topic"))));
```

### SQLite Offset Store

```csharp
services
    .AddSilverback()
    .WithConnectionToMessageBroker(options => options
        .AddKafka()
        .AddSqliteKafkaOffsetStore())
    .AddKafkaClients(clients => clients
        .WithBootstrapServers("PLAINTEXT://localhost:9092")
        .AddConsumer(consumer => consumer
            .WithGroupId("my-group")
            .AutoResetOffsetToEarliest()
            .DisableOffsetsCommit()
            .StoreOffsetsClientSide(offsetStore => offsetStore.UseSqlite(connectionString))
            .Consume(endpoint => endpoint
                .ConsumeFrom("my-topic"))));
```

### PostgreSQL Offset Store

```csharp
services
    .AddSilverback()
    .WithConnectionToMessageBroker(options => options
        .AddKafka()
        .AddPostgreSqlKafkaOffsetStore())
    .AddKafkaClients(clients => clients
        .WithBootstrapServers("PLAINTEXT://localhost:9092")
        .AddConsumer(consumer => consumer
            .WithGroupId("my-group")
            .AutoResetOffsetToEarliest()
            .DisableOffsetsCommit()
            .StoreOffsetsClientSide(offsetStore => offsetStore.UsePostgreSql(connectionString))
            .Consume(endpoint => endpoint
                .ConsumeFrom("my-topic"))));
```

### Entity Framework Offset Store

When using Entity Framework, offsets are stored using a `DbContext`.

```csharp
services
    .AddDbContextFactory<AppDbContext>(options => options.UseNpgsql(connectionString))
    .AddSilverback()
    .WithConnectionToMessageBroker(options => options
        .AddKafka()
        .AddEntityFrameworkKafkaOffsetStore())
    .AddKafkaClients(clients => clients
        .WithBootstrapServers("PLAINTEXT://localhost:9092")
        .AddConsumer(consumer => consumer
            .WithGroupId("my-group")
            .AutoResetOffsetToEarliest()
            .DisableOffsetsCommit()
            .StoreOffsetsClientSide(offsetStore => offsetStore.UseEntityFramework<AppDbContext>())
            .Consume(endpoint => endpoint
                .ConsumeFrom("my-topic"))));

public class AppDbContext : DbContext
{
    // ...your entities...

    public DbSet<SilverbackStoredOffset> KafkaOffsets { get; set; } = null!;
}
```

> [!Note]
> For more details about storage packages and setup, see the <xref:storage> guide.

## Exactly-Once Semantics with Transactions

To make offset writes **atomic** with your business changes, enlist the database transaction in the offset store.

Silverback exposes a `KafkaOffsetStoreScope` that you can inject into your subscriber. You then:

1. Start a transaction for your business work
2. Enlist that transaction in the scope
3. Perform your business work
4. Store offsets
5. Commit

If you roll back the transaction, let the subscriber throw: the messages are then consumed again, or handled by the error policies. **A subscriber that returns normally marks its messages as processed**, even if it rolled back its transaction, and their offsets are stored with the next message at the latest.

### A Minimal Example

```csharp
public class MySubscriber
{
    private readonly DbConnection _connection;

    public MySubscriber(DbConnection connection) => _connection = connection;

    public async Task OnMessageReceivedAsync(MyMessage message, KafkaOffsetStoreScope offsetStoreScope)
    {
        await _connection.OpenAsync();

        await using (DbTransaction tx = await _connection.BeginTransactionAsync())
        {
            // Make offset persistence part of the same transaction
            offsetStoreScope.EnlistTransaction(tx);

            // 1) Your business changes
            await SaveBusinessChangesAsync(message, tx);

            // 2) Mark offsets as processed (persist them)
            await offsetStoreScope.StoreOffsetsAsync();

            await tx.CommitAsync();
        }
    }

    private static Task SaveBusinessChangesAsync(MyMessage message, DbTransaction tx)
    {
        // ...insert/update your database rows here...
        return Task.CompletedTask;
    }
}
```

> [!Important]
> Calling `StoreOffsetsAsync()` without enlisting a transaction still stores offsets, but you lose the atomic “exactly-once w.r.t. DB” guarantee.
>
> The guarantee doesn't cover a partition that is lost while its messages are being processed (e.g. after a session timeout, see above).

### Entity Framework Transaction Example

```csharp
public async Task OnMessageReceivedAsync(MyMessage message, KafkaOffsetStoreScope offsetStoreScope, AppDbContext db)
{
    await using var tx = await db.Database.BeginTransactionAsync();

    offsetStoreScope.EnlistTransaction(tx.GetDbTransaction());

    // ...db.Add / db.Update ...
    await db.SaveChangesAsync();

    await offsetStoreScope.StoreOffsetsAsync();

    await tx.CommitAsync();
}
```

### Rules

* Call `StoreOffsetsAsync` as the last thing before committing the transaction, and await it before the subscriber returns. It throws an `InvalidOperationException` if it's called after the subscriber returned, and the messages were retried, the consumer was stopped, or the partition was sought, revoked or lost. In the other cases a late call isn't detected.
* Offsets stored without a transaction, or in one that was committed, stay stored if the subscriber (or another one of the same message) fails afterward. If the client reconnects or the application restarts before the messages are retried, **they are skipped**. Commit the transaction as the last thing, or don't call `StoreOffsetsAsync` and let Silverback store the offsets once all the subscribers returned.
* When you store the offsets of a batch or custom sequence in a transaction, read it until its end and call `StoreOffsetsAsync` after the loop. The messages received after the last call aren't included, and neither is the one being processed if the subscriber leaves the loop early (e.g. with `break`). Their offsets are stored with the next processed message, so they are processed again if the consumer restarts in the meantime.
* If the subscriber doesn't call `StoreOffsetsAsync`, Silverback stores the offsets once it returned: in the enlisted transaction, if it's still open (e.g. because it's committed when the service scope is disposed), otherwise on its own connection.
* Only one transaction can be enlisted at a time. Before enlisting another one (e.g. to retry), dispose the `IStorageTransaction` returned by `EnlistTransaction`. Dispose it also if the connection is shared with the subscribers of other messages.
* Calling `StoreOffsetsAsync` again for the same messages has no effect, unless they were stored in a transaction and another one was enlisted (or another `TransactionScope` begun) in the meantime. Don't roll back to a savepoint that precedes the call: the offsets wouldn't be stored again in the same transaction.
* In a transaction (enlisted or a `TransactionScope`), await each call of `StoreOffsetsAsync` before the next one: concurrent calls can fail, and make the whole transaction fail.
* If several subscribers of the same message run in parallel, let only one of them store the offsets. If each one stores them on its own, e.g. in its own transaction, they get in each other's way: the message can fail, be processed again although one of the transactions was already committed, or be skipped after a restart although one of the subscribers failed. It's safer to let Silverback store the offsets, once all of them returned.
* Use the `READ COMMITTED` isolation level with PostgreSQL and Entity Framework. With a stricter one, storing the offsets fails if they were changed since the transaction began.
* SQLite locks the whole database while a transaction is open: keep the transactions short, or the other stores wait for them and may time out.

## Batch Processing

If batch processing is enabled, offsets are tracked for the entire batch. Calling `StoreOffsetsAsync` after the loop over the batch marks the whole batch as processed.

```csharp
.AddConsumer(consumer => consumer
    .WithGroupId("my-group")
    .AutoResetOffsetToEarliest()
    .DisableOffsetsCommit()
    .StoreOffsetsClientSide(offsetStore => offsetStore.UsePostgreSql(connectionString))
    .Consume(endpoint => endpoint
        .ConsumeFrom("my-topic")
        .EnableBatchProcessing(100)))
```

> [!Note]
> In batch mode, a failure after processing items 1..N but before storing offsets can lead to reprocessing of part (or all) of the batch after restart. Design your handler code to be idempotent.

## Provisioning the Required Tables

Depending on the chosen storage:

* **Entity Framework**: create the table via migrations (because it’s part of your `DbContext`).
* **Relational storage packages (SQLite/PostgreSQL, etc.)**: you can create the table using `SilverbackStorageInitializer`.

Examples:

```csharp
await storageInitializer.CreateSqliteKafkaOffsetStoreAsync(connectionString);
// or
await storageInitializer.CreatePostgreSqlKafkaOffsetStoreAsync(connectionString);
```

> [!Important]
> The PostgreSQL tables created before version 6 store the offsets in an `INTEGER` column, which can't hold more than 2,147,483,647. The initializer doesn't change an existing table, so alter it (replace the table name if you customized it):
>
> ```sql
> ALTER TABLE "SilverbackKafkaOffsets" ALTER COLUMN "Offset" TYPE BIGINT;
> ```

## Gotchas and Best Practices

* **Always disable Kafka offset commits** when using client-side offset storage: `DisableOffsetsCommit()`.
* Keep the same **GroupId** and topic naming; offsets are keyed by consumer group and partition.
* Use **a durable store** (SQLite/PostgreSQL/EF) in production.
* For “exactly-once w.r.t. DB”, always **enlist the same transaction** used for your business changes.
* Consider pairing this with <xref:outbox> if you also publish messages during processing.

## Additional Resources

- [API Reference](xref:Silverback)
- <xref:storage>
- <xref:outbox>
