---
uid: bus
description: "Use the Silverback in-process message bus in .NET: define message models, publish messages, write subscribers and republish returned messages."
---

# Using the Message Bus

The message bus is the central component of Silverback that allows you to publish messages and have them delivered to the appropriate subscribers.

## Creating the Message Model

First, we need to create a message class. The message class can be any POCO class. Any CLR type can be used or referenced since messages are only exchanged in memory, making it similar to calling a method directly.

```csharp
public class SampleMessage
{
    public string Content { get; set; }
}
```

It is not mandatory, but it is recommended to use the [Silverback.Core.Model](https://www.nuget.org/packages/Silverback.Core.Model) package (documented in the next chapter) to enhance semantics and improve code readability.

### Silverback.Core.Model

Dedicated interfaces for events, commands, and queries are available in [Silverback.Core.Model](https://www.nuget.org/packages/Silverback.Core.Model) to help define the meaning of each message, making the code more structured and readable.

The _integration_ variations are designed for messages exchanged via a message broker like Apache Kafka or MQTT.

These are the available interfaces:

- <xref:Silverback.Messaging.Messages.IEvent> is used to notify other services of an event that has occurred. Events are fire-and-forget messages, meaning no response is expected.
- <xref:Silverback.Messaging.Messages.ICommand> and <xref:Silverback.Messaging.Messages.ICommand`1> are used to trigger actions in another service or component. Commands are typically consumed by a single subscriber and can return a value (of type `TResult`).
- <xref:Silverback.Messaging.Messages.IQuery`1> functions similarly to <xref:Silverback.Messaging.Messages.ICommand`1> but always returns a result, as it represents a data request.
- The <xref:Silverback.Messaging.Messages.IIntegrationMessage> interface identifies messages exchanged through a message broker. It has two specialized variations: <xref:Silverback.Messaging.Messages.IIntegrationEvent> and <xref:Silverback.Messaging.Messages.IIntegrationCommand>.

## Publishing Messages

To publish a message, you need an instance of <xref:Silverback.Messaging.Publishing.IPublisher>, which is registered with the DI container as a transient service.

```csharp
using Silverback.Messaging.Publishing;

public class MyPublishingService
{
    private readonly IPublisher _publisher;

    public MyPublishingService(IPublisher publisher)
    {
        _publisher = publisher;
    }

    public async Task PublishSomething()
    {
        SampleMessage message = new SampleMessage
        {
            Content = "Silverback rocks!"
        };
        await _publisher.PublishAsync(message);
    }
}
```

The publisher provides both synchronous and asynchronous versions of each method.

> [!Note]
> Prefer the asynchronous methods on a thread with a `SynchronizationContext` (e.g. a UI thread), or call the synchronous ones from another thread. The synchronous methods block the thread and hang if anything they wait for has to resume on it, for example when a collection of messages is routed to a producer endpoint configured with `EnableSubscribing`, or an `IAsyncEnumerable<T>` to any producer endpoint.

> [!Important]
> The publisher is a transient service, meaning it can be resolved from the root provider and injected into singleton services, but it will throw an exception if the published message has to be handled by a scoped subscriber.
> Producing to a message broker does *not* require a scope and is therefore safe to be done from a singleton service.

### Return Values

Subscribers can return a result after processing a message.

```csharp
public async Task<QueryResult> PublishSomething()
{
    MyQuery query = new MyQuery { ... };
    IReadOnlyCollection<QueryResult> results = await _publisher.PublishAsync<QueryResult>(query);
    return results.Single();
}
```

> [!Note]
> The call to `Single()` is required because Silverback allows multiple subscribers for the same message, collecting multiple return values. This is unnecessary when using the specialized publishers described in the next chapter. The `ICommand` and `IQuery` interfaces specify the `TResult` type for better clarity.

### Silverback.Core.Model Extensions

Each message type (<xref:Silverback.Messaging.Messages.IEvent>, <xref:Silverback.Messaging.Messages.ICommand>/<xref:Silverback.Messaging.Messages.ICommand`1>, and <xref:Silverback.Messaging.Messages.IQuery`1>) includes specialized extensions for <xref:Silverback.Messaging.Publishing.IPublisher> to improve semantics and clarity.

```csharp
public class MyService
{
    private readonly IPublisher _publisher;
    
    public MyService(IPublisher publisher)
    {
        _publisher = publisher;
    }
    
    public async Task PublishEvent()
    {
        MyEvent myEvent = new MyEvent() { ... };
        await _publisher.PublishEventAsync(myEvent);
    }
    
    public async Task ExecuteCommand()
    {
        MyCommand myCommand = new MyCommand() { ... };
        await _publisher.ExecuteCommandAsync(myCommand);
    }
}
```

Alternatively to the extension methods you can use the <xref:Silverback.Messaging.Publishing.IApplicationPublisher>. This interface declares the same methods defined as extensions for the basic <xref:Silverback.Messaging.Publishing.IPublisher>, offering better testability (as you cannot mock extension methods).

```csharp
public class Startup
{
    public void ConfigureServices(IServiceCollection services)
    {
        services
            .AddSilverback()
            .AddApplicationPublisher();
    }
}
```
```csharp
public class MyService
{
    private readonly IApplicationPublisher _publisher;
    
    public MyService(IApplicationPublisher publisher)
    {
        _publisher = publisher;
    }
    
    public async Task PublishEvent()
    {
        MyEvent myEvent = new MyEvent() { ... };
        await _publisher.PublishEventAsync(myEvent);
    }
    
    public async Task ExecuteCommand()
    {
        MyCommand myCommand = new MyCommand() { ... };
        await _publisher.ExecuteCommandAsync(myCommand);
    }
}
```

## Subscribing to Messages

Now, we need to write a subscriber method to process the published messages.

Silverback’s message bus routes messages based on their type. When a message is published, Silverback evaluates the signatures of the subscribed methods and invokes those accepting the specific message type, a base type, or an implemented interface.

### Subscriber Class

The preferred way to subscribe is by implementing message handling logic in a dedicated subscriber class.

```csharp
public class SubscribingService
{
    public async Task OnMessageReceived(SampleMessage message)
    {
        // Process message
    }
}
```

The subscriber class must be registered with the DI container using the `AddScopedSubscriber`, `AddSingletonSubscriber`, or `AddTransientSubscriber` extension methods.

```csharp
public class Startup
{
    public void ConfigureServices(IServiceCollection services)
    {
        services
            .AddSilverback()
            .AddScopedSubscriber<SubscribingService>();
    }
}
```

By default, all public methods in a registered subscriber class (excluding the ones declared in the base classes) are subscribed. To subscribe non-public methods, or methods from the base classes, or customize the subscription options, use the <xref:Silverback.Messaging.Subscribers.SubscribeAttribute> to decorate the methods.

You can also disable automatic subscription of public methods:

```csharp
services
    .AddSilverback()
    .AddScopedSubscriber<SubscribingService>(autoSubscribeAllPublicMethods: false);
```

### Delegate-Based Subscription

In some cases you may prefer to subscribe a method delegate (or an inline lambda) directly using the `AddDelegateSubscriber` method.

```csharp
public class Startup
{
    public void ConfigureServices(IServiceCollection services)
    {
        services
            .AddSilverback()
            .AddDelegateSubscriber((SampleMessage message) =>
            {
                // TODO: Process messages
            });
    }
}
```

### Supported Methods and Parameters

The subscribed method (or delegate) can either be synchronous or asynchronous (returning a `Task` or a `ValueTask`).

The first parameter must be the message and the parameter type can be the specific message, a base class or an implemented interface.

The method can declare further parameters, which are resolved at each invocation: a `CancellationToken` receives the token passed to the publisher (see [Cancellation](#cancellation)), while any other parameter is resolved from the service provider (see [Injecting Services](#injecting-services)).

### Injecting Services

Besides the constructor injection, the services can be injected directly into the subscribed method, declaring them as additional parameters after the message.

```csharp
public class SubscribingService
{
    public async Task OnMessageReceived(BasketCheckoutMessage message, CheckoutService service)
    {
        service.Checkout(message.BasketId, message.UserId);
    }
}
```

This is also the way to inject services into a delegate subscriber.

```csharp
public class Startup
{
    public void ConfigureServices(IServiceCollection services)
    {
        services
            .AddSilverback()
            .AddDelegateSubscriber(
                (BasketCheckoutMessage message, CheckoutService service) =>
                {
                    service.Checkout(message.BasketId, message.UserId);
                });
    }
}
```

- The parameters are resolved from the same service provider as the subscriber itself: the one of the publisher, which for the messages consumed from a message broker is the scope created for each message (see <xref:consuming>). A singleton subscriber can therefore take a scoped service as a method parameter, which it couldn't take in its constructor.
- The services must be registered, otherwise the invocation fails with an `InvalidOperationException`.

### Subscriber Return Values

A subscriber can also have a return value that can be collected by the publisher.

```csharp
public class SubscribingService
{
    public async Task<SampleResult> OnMessageReceived(SampleMessage message)
    {
        ...

        return new SampleResult(...);
    }
}
```

A `null` returned by a subscriber is collected as a result as well, as long as the expected `TResult` accepts it (a reference type or a nullable value type) and the return type declared by the subscriber is compatible with `TResult`: either one of the two types can be assigned to the other (e.g. the same type, a derived type or a base type such as `object`), or one of them is an interface and a class deriving from the other could implement it. The `null` returned by a subscriber declaring any other return type (e.g. `int?` when expecting a `string`) is discarded. The subscribers without a return value (`void`, `Task` or `ValueTask`) don't contribute any result. The ones returning messages (see [Return New Messages](#return-new-messages-republishing)) contribute the results of the republished messages instead, and nothing when they return `null`.

Ideally, you should use the specialized interfaces <xref:Silverback.Messaging.Messages.ICommand`1> and <xref:Silverback.Messaging.Messages.IQuery`1> to define the return type and make it easier to handle the result.

### Return New Messages (Republishing)

The subscriber method can also return a message or a collection of messages (an [IEnumerable<T>](https://learn.microsoft.com/dotnet/api/system.collections.generic.ienumerable-1), including any type implementing it, or an [IAsyncEnumerable<T>](https://learn.microsoft.com/dotnet/api/system.collections.generic.iasyncenumerable-1)) that will be automatically republished to the internal bus. A returned `IObservable<T>` is a plain result, like any other value (see [Returning Messages](xref:rx#returning-messages) to republish its messages).

```csharp
public class SubscribingService
{
    public async Task<OtherSampleMessage> OnMessageReceived(SampleMessage message)
    {
        ...

        return new OtherSampleMessage
        {
            ...
        };
    }
}
```

or

```csharp
public class SubscribingService
{
    public IEnumerable<IMessage> OnMessageReceived(SampleMessage message)
    {
        yield return new OtherSampleMessage1
        {
            ...
        };
        yield return new OtherSampleMessage2
        {
            ...
        };
    }
}
```

Silverback recognizes only the messages implementing <xref:Silverback.Messaging.Messages.IMessage> as messages to be republished (<xref:Silverback.Messaging.Messages.IEvent>, <xref:Silverback.Messaging.Messages.ICommand>/<xref:Silverback.Messaging.Messages.ICommand`1>, and <xref:Silverback.Messaging.Messages.IQuery`1> all implement that interface), but you can register your own types, base types or interfaces.

```csharp
public class Startup
{
    public void ConfigureServices(IServiceCollection services)
    {
        services
            .AddSilverback()
            .HandleMessagesOfType<ICustomMessage>();
    }
}
```

The returned messages are republished one after the other, in order:

- The next message of an `IEnumerable<T>` or `IAsyncEnumerable<T>` is requested only once the previous one was processed by its subscribers.
- The `null` elements are skipped.
- A message that is also a collection of messages is published whole, like when passing it to the publisher.
- The messages can be structs (but a struct cannot be produced to a message broker), except in an `IAsyncEnumerable<T>`, which causes a `NotSupportedException`: return an `IEnumerable<T>`, or use as `T` a message interface implemented by the struct (<xref:Silverback.Messaging.Messages.IMessage> or an interface registered with `HandleMessagesOfType`). A collection of nullable structs isn't republished.
- The `CancellationToken` passed to `PublishAsync` isn't passed to the subscribers of the returned messages, nor to the `IAsyncEnumerable<T>`. Once a subscriber completed, the messages it returned are published, even if the consumer of the original message is being stopped. If the returned enumerable observes the token of the subscriber, it must throw when it's canceled: if it just ends, the original message is considered processed and the missing messages are lost.
- The synchronous `Publish` republishes them on the thread that invoked the subscriber. With an `IAsyncEnumerable<T>`, that thread is blocked while retrieving the next message, and the subscribers of the returned messages don't see its `SynchronizationContext` (e.g. of a UI thread) nor its `TaskScheduler`.
- With `HandleMessagesOfType<object>()`, every returned value is a message, and a collection of structs is published whole unless the struct is also a message type (it implements <xref:Silverback.Messaging.Messages.IMessage> or is registered). A subscriber of `object` must not return any value, since it would receive it in turn, endlessly.

> [!Note]
> A returned message is never a result, not even when it's of the expected type: `PublishAsync<OrderDto>` returns nothing if `OrderDto` is itself a message. To return it as a result, the type must neither implement <xref:Silverback.Messaging.Messages.IMessage> nor match a type registered with `HandleMessagesOfType`.

The results of the republished messages become the results of the subscriber that returned them. A subscriber can therefore return a query or a command to be handled by another subscriber, and `ExecuteQuery`/`ExecuteCommand` return the result of that subscriber. The subscriber of a returned message can return another message in turn, and when several messages are returned, the results of all of them are collected, in order.

```csharp
public class DocumentQueriesRouter
{
    public IQuery<DocumentModel?> Route(GetDocumentQuery query) =>
        query.IsArchived
            ? new GetArchivedDocumentQuery(query.Id)
            : new GetActiveDocumentQuery(query.Id);
}
```

The `null` returned by the subscriber of the returned message is matched against the expected result type as described in [Subscriber Return Values](#subscriber-return-values), according to the return type declared by that subscriber.

A returned message that no subscriber handles, or that is routed to a message broker, contributes no result. It doesn't cause an <xref:Silverback.Messaging.Publishing.UnhandledMessageException>, even when `throwIfUnhandled` is set. `ExecuteQuery` and the `ExecuteCommand` overloads returning a result (for an <xref:Silverback.Messaging.Messages.ICommand`1>) throw an `InvalidOperationException` because there's no result to return, while a returned command without a result (an <xref:Silverback.Messaging.Messages.ICommand>) is silently ignored.

### Filtering

A subscriber receives all published messages matching its parameter type. To narrow them down, add one or more filters: a filter implements <xref:Silverback.Messaging.Subscribers.IMessageFilter> and decides for each message whether the subscriber processes it.

Silverback provides the filters to route the consumed messages according to the consumer that received them: <xref:Silverback.Messaging.Subscribers.ConsumerNameFilterAttribute>, <xref:Silverback.Messaging.Subscribers.KafkaGroupIdFilterAttribute> and <xref:Silverback.Messaging.Subscribers.MqttClientIdFilterAttribute> (see <xref:multiple-consumers>). To write your own, derive from <xref:Silverback.Messaging.Subscribers.MessageFilterAttribute> and decorate the subscribed methods with it:

```csharp
public sealed class TenantFilterAttribute : MessageFilterAttribute
{
    public TenantFilterAttribute(string tenant)
    {
        Tenant = tenant;
    }

    public string Tenant { get; }

    public override bool MustProcess(object message) =>
        message switch
        {
            IInboundEnvelope envelope => envelope.Headers.GetValue("x-tenant") == Tenant,
            ITenantMessage tenantMessage => tenantMessage.Tenant == Tenant,
            _ => false
        };
}

public class OrderSubscriber
{
    [TenantFilter("eu")]
    public async Task OnOrderCreatedAsync(OrderCreatedEvent message)
    {
        // Process the orders of the EU tenant
    }
}
```

The filters can also be passed when registering the subscriber, via the `Filters` property of the <xref:Silverback.Messaging.Subscribers.Subscriptions.TypeSubscriptionOptions> or <xref:Silverback.Messaging.Subscribers.Subscriptions.DelegateSubscriptionOptions>. Any <xref:Silverback.Messaging.Subscribers.IMessageFilter> implementation can be used there, not only the attributes.

```csharp
services
    .AddSilverback()
    .AddScopedSubscriber<OrderExporter>(
        new TypeSubscriptionOptions
        {
            Filters = [new TenantFilterAttribute("eu")]
        });
```

- The filter receives the published object: the message itself, or the <xref:Silverback.Messaging.Messages.IInboundEnvelope> wrapping it when the message is consumed from a broker, even if the subscriber takes the message alone.
- A subscriber with multiple filters only processes the messages that pass all of them.
- The filters of a subscriber receiving a stream or a batch (e.g. `IAsyncEnumerable<T>`, see <xref:batch-processing>) are applied to each message in it, and the subscriber is invoked only once a message passes them. These filters may also receive the messages of other types pushed into the same stream (e.g. a batch of mixed message types), so they must return `false` for the messages they don't recognize, rather than throwing.
- `MustProcess` is synchronous and invoked for each message and subscriber, so keep it fast. The attributes are instantiated via reflection, so they can't inject any service.
- A consumed message that no subscriber processes because of the filters counts as unhandled, which by default throws an <xref:Silverback.Messaging.Publishing.UnhandledMessageException> (see [the FAQ](xref:faq#the-consumer-stops-with-an-unhandledmessageexception)).

> [!Tip]
> To skip a consumed message for all the subscribers, prefer the endpoint filter (see [Filtering](xref:consuming#filtering)): it can be asynchronous, can inject services, and commits the skipped messages without treating them as unhandled.

## Cancellation

If a subscriber method accepts a `CancellationToken`, Silverback will forward the optional cancellation token to the subscribers.

```csharp
await _publisher.ExecuteCommandAsync(myCommand, cancellationToken);
```

The cancellation token can be used to interrupt long-running operations or can be passed to other API such as HTTP requests or database operations supporting cancellation.

```csharp
public async Task OnCommandReceived(MyCommand command, CancellationToken cancellationToken)
{
    while (...) // Long-running operation
    {
        cancellationToken.ThrowIfCancellationRequested();
        
        // Processing
    }
}
```

## Behaviors

Behaviors allow you to implement a custom pipeline (similar to the ASP.NET middleware), adding cross-cutting concerns like logging and validation.

```csharp
public class TracingBehavior : IBehavior
{
    private readonly ITracer _tracer;

    public TracingBehavior(ITracer tracer)
    {
        _tracer = tracer;
    }
    
    public async ValueTask<IReadOnlyCollection<object?>> HandleAsync(
        IPublisher publisher,
        object message,
        MessageHandler next,
        CancellationToken cancellationToken)
    {
        try
        {
            _tracer.TraceProcessing(message);
            IReadOnlyCollection<object?> result = await next(message);
            _tracer.TraceProcessed(message);
            return result;
        }
        catch (Exception ex)
        {
            _tracer.TraceError(message, ex);
            throw;
        }
    }
}
```

Register the behavior with the DI container using `AddScopedBehavior`, `AddSingletonBehavior`, or `AddTransientBehavior`.

```csharp
services
    .AddSilverback()
    .AddScopedBehavior<TracingBehavior>();
```

If execution order is important, implement <xref:Silverback.ISorted> and specify the `SortIndex`.

```csharp
public class SortedBehavior : IBehavior, ISorted
{
    public int SortIndex => 120;
    
    public ValueTask<IReadOnlyCollection<object?>> HandleAsync(
        IPublisher publisher,
        object message,
        MessageHandler next,
        CancellationToken cancellationToken)
    {
        return next(message);
    }
}
```

