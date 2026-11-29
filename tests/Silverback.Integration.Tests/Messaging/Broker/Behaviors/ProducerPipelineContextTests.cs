// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Diagnostics;
using System.Threading.Tasks;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Messages;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Broker.Behaviors;

public class ProducerPipelineContextTests
{
    [Fact]
    public void Clone_ShouldReturnNewIdenticalContext()
    {
        ProducerPipelineContext context = CreateContext();

        ProducerPipelineContext clonedContext = context.Clone();

        clonedContext.ShouldNotBeSameAs(context);
        clonedContext.Envelope.ShouldBeSameAs(context.Envelope);
        clonedContext.Producer.ShouldBeSameAs(context.Producer);
        clonedContext.Pipeline.ShouldBeSameAs(context.Pipeline);
        clonedContext.ServiceProvider.ShouldBeSameAs(context.ServiceProvider);
        clonedContext.CurrentStepIndex.ShouldBe(context.CurrentStepIndex);
    }

    [Fact]
    public void Clone_ShouldReturnNewIdenticalContextWithCallbacks()
    {
        ProducerPipelineContext<int> context = CreateContextWithCallbacks();

        ProducerPipelineContext<int> clonedContext = (ProducerPipelineContext<int>)context.Clone();

        clonedContext.ShouldNotBeSameAs(context);
        clonedContext.Envelope.ShouldBeSameAs(context.Envelope);
        clonedContext.Producer.ShouldBeSameAs(context.Producer);
        clonedContext.Pipeline.ShouldBeSameAs(context.Pipeline);
        clonedContext.ServiceProvider.ShouldBeSameAs(context.ServiceProvider);
        clonedContext.CurrentStepIndex.ShouldBe(context.CurrentStepIndex);
        clonedContext.CallbackTracker.ShouldNotBeNull();
        clonedContext.CallbackTracker.ShouldBeSameAs(context.CallbackTracker);
    }

    [Fact]
    public void Clone_ShouldReturnNewContextWithReplacedEnvelope()
    {
        IOutboundEnvelope? newEnvelope = Substitute.For<IOutboundEnvelope>();
        ProducerPipelineContext context = CreateContext();

        ProducerPipelineContext clonedContext = context.Clone(newEnvelope);

        clonedContext.ShouldNotBeSameAs(context);
        clonedContext.Envelope.ShouldBeSameAs(newEnvelope);
        clonedContext.Producer.ShouldBeSameAs(context.Producer);
        clonedContext.Pipeline.ShouldBeSameAs(context.Pipeline);
        clonedContext.ServiceProvider.ShouldBeSameAs(context.ServiceProvider);
        clonedContext.CurrentStepIndex.ShouldBe(context.CurrentStepIndex);
    }

    [Fact]
    public void Clone_ShouldReturnNewContextWithCallbacksWithReplacedEnvelope()
    {
        IOutboundEnvelope? newEnvelope = Substitute.For<IOutboundEnvelope>();
        ProducerPipelineContext<int> context = CreateContextWithCallbacks();

        ProducerPipelineContext<int> clonedContext = (ProducerPipelineContext<int>)context.Clone(newEnvelope);

        clonedContext.ShouldNotBeSameAs(context);
        clonedContext.Envelope.ShouldBeSameAs(newEnvelope);
        clonedContext.Producer.ShouldBeSameAs(context.Producer);
        clonedContext.Pipeline.ShouldBeSameAs(context.Pipeline);
        clonedContext.ServiceProvider.ShouldBeSameAs(context.ServiceProvider);
        clonedContext.CurrentStepIndex.ShouldBe(context.CurrentStepIndex);
        clonedContext.CallbackTracker.ShouldNotBeNull();
        clonedContext.CallbackTracker.ShouldBeSameAs(context.CallbackTracker);
    }

    [Fact]
    public void Clone_ShouldCopyActivity()
    {
        using Activity activity = new("test");
        ProducerPipelineContext context = CreateContext();
        context.Activity = activity;

        ProducerPipelineContext clonedContext = context.Clone(Substitute.For<IOutboundEnvelope>());

        clonedContext.Activity.ShouldBeSameAs(activity);
    }

    [Fact]
    public void Clone_ShouldCopyActivityWithCallbacks()
    {
        using Activity activity = new("test");
        ProducerPipelineContext<int> context = CreateContextWithCallbacks();
        context.Activity = activity;

        ProducerPipelineContext clonedContext = context.Clone(Substitute.For<IOutboundEnvelope>());

        clonedContext.Activity.ShouldBeSameAs(activity);
    }

    [Fact]
    public void TryDeferActivityStop_ShouldReturnFalse_WhenContextHasNoCallbacks()
    {
        using Activity activity = new("test");
        ProducerPipelineContext context = CreateContext();

        bool isDeferred = context.TryDeferActivityStop(activity);

        isDeferred.ShouldBeFalse();
    }

    [Fact]
    public void TryDeferActivityStop_ShouldReturnFalse_WhenCallbackTrackerIsNotSet()
    {
        using Activity activity = new("test");
        ProducerPipelineContext<int> context = new(
            Substitute.For<IOutboundEnvelope>(),
            Substitute.For<IProducer>(),
            [],
            (_, _) => ValueTask.CompletedTask,
            Substitute.For<IServiceProvider>());

        bool isDeferred = context.TryDeferActivityStop(activity);

        isDeferred.ShouldBeFalse();
        context.CallbackTracker.ShouldBeNull();
    }

    [Fact]
    public void TryDeferActivityStop_ShouldHandActivityToCallbackTracker_WhenCallbackTrackerIsSet()
    {
        using Activity activity = new("test");
        ProducerPipelineContext<int> context = CreateContextWithCallbacks();

        bool isDeferred = context.TryDeferActivityStop(activity);

        isDeferred.ShouldBeTrue();
        context.CallbackTracker.ShouldNotBeNull().Activity.ShouldBeSameAs(activity);
    }

    private static ProducerPipelineContext CreateContext() => new(
        Substitute.For<IOutboundEnvelope>(),
        Substitute.For<IProducer>(),
        [],
        (_, _) => ValueTask.CompletedTask,
        Substitute.For<IServiceProvider>());

    private static ProducerPipelineContext<int> CreateContextWithCallbacks()
    {
        ProducerPipelineContext<int> context = new(
            Substitute.For<IOutboundEnvelope>(),
            Substitute.For<IProducer>(),
            [],
            (_, _) => ValueTask.CompletedTask,
            Substitute.For<IServiceProvider>());

        context.CallbackTracker = new ProduceCallbackTracker<int>(
            context,
            (_, _) =>
            {
            },
            (_, _) =>
            {
            },
            42);

        return context;
    }
}
