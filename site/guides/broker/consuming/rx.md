---
uid: rx
description: "Process batches and streams of consumed Kafka and MQTT messages with Rx.NET: which operators are safe, how failures are handled and how to avoid losing messages."
---

# Reactive Extensions (Rx)

The messages of a [batch](xref:batch-processing) or of an [unbounded stream](xref:batch-processing#streaming) can be processed with the operators of [Rx.NET](https://github.com/dotnet/reactive): declare the parameter of the subscriber as an `IEnumerable<T>`, turn it into an `IObservable<T>` with `ToObservable()` and call `Subscribe`.

> [!Note]
> The `Silverback.Core.Rx` package was dropped in Silverback 6.0, together with `AsObservable()` and `IMessageStreamObservable<T>`, but Rx is still supported. Declare the parameter of the subscriber as described below, instead of as an `IObservable<T>`.

## Adding Rx

Reference [System.Reactive](https://www.nuget.org/packages/System.Reactive):

```powershell
dotnet add package System.Reactive
```

The examples need these namespaces:

```csharp
using System;
using System.Reactive.Linq;
```

## Subscribing

```csharp
public void Handle(IEnumerable<MyMessage> messages) =>
    messages
        .ToObservable()
        .Where(message => message.IsRelevant)
        .Subscribe(Process);

private void Process(MyMessage message)
{
    // process each message
}
```

`Subscribe` requests the next message only after the handler returned, and blocks until the batch or the stream ends:

- A batch is committed as a whole, once `Subscribe` returned. With [`AllowStreaming`](xref:batch-processing#streaming), each message is committed as soon as the next one is requested.
- If the handler or an operator throws, `Subscribe` rethrows the exception. A batch is then handled by the [error policies](xref:error-policies), while an unbounded stream stops the consumer without committing the message.
- When the consumer is stopped or disconnected, the partitions are revoked, lost or [sought](xref:kafka-subscription#pause-resume-and-seek), or (with MQTT) the retry of another endpoint's message interrupts the batch or stream, `Subscribe` throws an `OperationCanceledException`, without invoking the `onCompleted` callback. If you pass an `onError` callback, it receives the exception instead.
- The subscriber keeps a dedicated thread until the batch or the stream ends (see [Subscribing to Batches](xref:batch-processing#subscribing-to-batches)).

> [!Note]
> `ToObservable()` is ambiguous on an <xref:Silverback.Messaging.Messages.IMessageStreamEnumerable`1>, which is both an `IEnumerable<T>` and an `IAsyncEnumerable<T>`, and doesn't compile if the `System.Linq` namespace is imported too (as with the implicit usings).

## Operators

The operators and the handler must process the messages synchronously, on the thread that called `Subscribe`. The handler can't be `async`: `Subscribe` wouldn't wait for it, and the messages would be committed before they're processed. An unbounded stream also needs them to pass each message on right away, because a message is committed as soon as the next one is requested:

| Operators | Batch | Unbounded stream |
| :-- | :-: | :-: |
| Pass each message on right away: `Where`, `Select`, `Do`, `Scan`, or `SelectMany` with a selector returning an `IEnumerable<T>` | Yes | Yes |
| Hold the messages back: e.g. `Buffer(50)` or `ToList` | Yes | **No** |
| Depend on the time, move the processing to another thread or start asynchronous work: e.g. `Throttle`, `Delay`, `ObserveOn`, or `SelectMany` with an asynchronous selector | **No** | **No** |

> [!Warning]
> With the operators marked with **No**, the messages can be committed before they're processed: if the processing fails or the application stops, they are lost. With the ones in the last row, an exception can also go unnoticed or terminate the process.

For the operators that use another observable, e.g. `SelectMany` with a selector returning an `IObservable<T>`, see the [Rules](#rules).

To process the messages asynchronously, enumerate an `IAsyncEnumerable<T>` with `await foreach`, without Rx. To process the messages of a batch concurrently, use `Parallel.ForEachAsync`, but not on an unbounded stream, where it commits the messages that are still being processed.

## Rules

> [!Important]
> Rx, not Silverback, decides when and on which thread a pipeline processes the messages. These are the known pitfalls, not every possible one: test your pipeline also with a message that fails and with a stop of the consumer, especially on an unbounded stream.

- **Use `Subscribe`, not `ForEachAsync`**, on the observable of an `IEnumerable<T>`. On an unbounded stream, `ForEachAsync` keeps consuming and committing the messages after a failure, without processing them.
- **Subscribe only once.** The messages aren't replayed: a second subscription doesn't fail, but the messages it missed are committed without being processed. Don't use `Retry` or `Repeat` on the observable, and don't build two pipelines from it: split it with `Publish(shared => ...)` instead. To retry, use the [error policies](xref:error-policies) of the batch, or retry inside the handler.
- **Let the exceptions leave the subscriber.** If you catch the exception around `Subscribe`, or handle the one of an operator with `Catch` or with an `onError` callback that doesn't rethrow it, the subscriber returns as if the processing succeeded and the failed message is committed. The `onError` callback doesn't receive the exceptions of the handler passed to `Subscribe`.
- **Avoid other observables inside the pipeline**: in an operator, in the handler and in the subscribers it publishes to. Rx queues them behind the pipeline, on the same thread. Blocking on one, e.g. with `ToEnumerable()` or `Wait()`, hangs the consumer, also when it's stopped. Subscribing to one on an unbounded stream commits the message before the observable is processed. Prefer a plain collection, e.g. a `SelectMany` selector returning an `IEnumerable<T>`. If you need an observable, run all of it with `Scheduler.Immediate`: pass it to every method that accepts a scheduler, e.g. `Observable.Range(1, 3, Scheduler.Immediate)` or `TakeLast(3, Scheduler.Immediate)`, and don't use an endless observable, which hangs the consumer even with `Take`.
- **An operator that ends early ends the batch or the stream**, like a `break`. With `Take(1)`, for example, the first message is committed and the next one starts a new batch or stream.

## Using an IAsyncEnumerable

Rx is supported on an `IAsyncEnumerable<T>` only to a certain extent. A batch can be processed by returning the `Task` of `ForEachAsync`. The `ToObservable()` is in the `System.Linq` namespace and comes from [System.Interactive.Async](https://www.nuget.org/packages/System.Interactive.Async), already referenced by `Silverback.Integration`:

```csharp
public Task HandleAsync(IAsyncEnumerable<MyMessage> messages) =>
    messages.ToObservable().ForEachAsync(Process);
```

> [!Warning]
> It can commit messages that failed or were never processed, especially if used incorrectly, because its `ToObservable()` can request the next message before the subscription can be canceled. Besides following the other [rules](#rules):
>
> - Don't use it on an unbounded stream, where a failed message can be committed.
> - Don't use operators that end early, such as `Take`, `TakeWhile` or `FirstAsync`: the message after the last one taken can be committed without ever being processed.
> - Don't use `Subscribe`, neither instead of `ForEachAsync`, because it returns before the messages are processed, nor inside the pipeline (e.g. on the groups of `GroupBy`): an exception can hang the consumer or terminate the process.
> - With the `Skip` [error policy](xref:error-policies), the message after the failed one can be skipped too, without being processed.
> - Avoid the operators that start asynchronous work: if a message fails or the consumer stops, `ForEachAsync` doesn't wait for the work already started.

## Returning Messages

An `IObservable<T>` returned by the subscriber of a single message is a plain result. To [republish](xref:bus#return-new-messages-republishing) its messages, return them as an `IEnumerable<T>` with `ToEnumerable()`. `Scheduler.Immediate`, from the `System.Reactive.Concurrency` namespace, avoids a hang if the subscriber is invoked from another Rx pipeline (see [Rules](#rules)):

```csharp
public IEnumerable<OtherSampleMessage> Handle(SampleMessage message) =>
    Observable
        .Range(1, 3, Scheduler.Immediate)
        .Select(i => new OtherSampleMessage(message.Id, i))
        .ToEnumerable();
```

The messages returned by the subscriber of a batch or of an unbounded stream aren't republished: publish them with the <xref:Silverback.Messaging.Publishing.IPublisher> instead.

## Additional Resources

- <xref:batch-processing> guide
- [Rx.NET](https://github.com/dotnet/reactive)
