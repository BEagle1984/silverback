// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Diagnostics;
using Silverback.Messaging.Messages;
using Silverback.Tests.Types;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Diagnostics;

public class ActivitySourcesTests
{
    [Fact]
    public void StartProduceActivity_ShouldContinueTraceFromHeaders()
    {
        MessageHeaderCollection headers = new()
        {
            { DefaultMessageHeaders.TraceId, "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01" },
            { DefaultMessageHeaders.TraceState, "my-state" }
        };

        IOutboundEnvelope envelope = CreateOutboundEnvelope(headers);
        using Activity activity = ActivitySources.StartProduceActivity(envelope);

        activity.TraceId.ToString().ShouldBe("0af7651916cd43dd8448eb211c80319c");
        activity.ParentSpanId.ToString().ShouldBe("b7ad6b7169203331");
        activity.TraceStateString.ShouldBe("my-state");
        envelope.Headers.Where(header => header.Name == DefaultMessageHeaders.TraceId)
            .ShouldBe([new MessageHeader(DefaultMessageHeaders.TraceId, activity.Id)]);
        envelope.Headers.Where(header => header.Name == DefaultMessageHeaders.TraceState)
            .ShouldBe([new MessageHeader(DefaultMessageHeaders.TraceState, "my-state")]);
    }

    [Fact]
    public void StartProduceActivity_ShouldRestoreBaggageFromHeaders()
    {
        MessageHeaderCollection headers = new()
        {
            { DefaultMessageHeaders.TraceId, "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01" },
            { DefaultMessageHeaders.TraceBaggage, "key1=value1" }
        };

        IOutboundEnvelope envelope = CreateOutboundEnvelope(headers);
        using Activity activity = ActivitySources.StartProduceActivity(envelope);

        activity.Baggage.ShouldContain(new KeyValuePair<string, string?>("key1", "value1"));
        envelope.Headers.Where(header => header.Name == DefaultMessageHeaders.TraceBaggage)
            .ShouldBe([new MessageHeader(DefaultMessageHeaders.TraceBaggage, "key1=value1")]);
    }

    [Fact]
    public void StartProduceActivity_ShouldStartNewTrace_WhenHeadersNotSet()
    {
        IOutboundEnvelope envelope = CreateOutboundEnvelope([]);

        using Activity activity = ActivitySources.StartProduceActivity(envelope);

        activity.ParentSpanId.ShouldBe(default);
        activity.Baggage.ShouldBeEmpty();
        envelope.Headers.ShouldContain(new MessageHeader(DefaultMessageHeaders.TraceId, activity.Id));
    }

    [Fact]
    public void StartConsumeActivity_ShouldStartActivity()
    {
        MessageHeaderCollection headers = new()
        {
            { DefaultMessageHeaders.TraceId, "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01" }
        };

        IInboundEnvelope envelope = CreateInboundEnvelope(headers);
        using Activity activity = ActivitySources.StartConsumeActivity(envelope);

        Activity.Current.ShouldNotBeNull();
        Activity.Current.ShouldBeSameAs(activity);
        Activity.Current.TraceId.ToString().ShouldBe("0af7651916cd43dd8448eb211c80319c");
        Activity.Current.TraceStateString.ShouldBe(null);
    }

    [Fact]
    public void StartConsumeActivity_ShouldSetTraceIdAndState()
    {
        MessageHeaderCollection headers = new()
        {
            { DefaultMessageHeaders.TraceId, "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01" },
            { DefaultMessageHeaders.TraceState, "my-state" }
        };

        IInboundEnvelope envelope = CreateInboundEnvelope(headers);
        using Activity activity = ActivitySources.StartConsumeActivity(envelope);

        Activity.Current.ShouldNotBeNull();
        Activity.Current.TraceId.ToString().ShouldBe("0af7651916cd43dd8448eb211c80319c");
        Activity.Current.TraceStateString.ShouldBe("my-state");
    }

    [Fact]
    public void StartConsumeActivity_ShouldStartActivity_WhenHeadersNotSet()
    {
        IInboundEnvelope envelope = CreateInboundEnvelope([]);

        using Activity activity = ActivitySources.StartConsumeActivity(envelope);

        Activity.Current.ShouldNotBeNull();
        Activity.Current.TraceId.ToString().ShouldNotBeNullOrEmpty();
        Activity.Current.TraceStateString.ShouldBeNull();
        Activity.Current.Baggage.ShouldBeEmpty();
    }

    [Fact]
    public void StartConsumeActivity_ShouldAddBaggage()
    {
        MessageHeaderCollection headers = new()
        {
            { DefaultMessageHeaders.TraceId, "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01" },
            { DefaultMessageHeaders.TraceBaggage, "key1=value1" }
        };

        IInboundEnvelope envelope = CreateInboundEnvelope(headers);
        using Activity activity = ActivitySources.StartConsumeActivity(envelope);

        Activity.Current.ShouldNotBeNull();
        Activity.Current.Baggage.ShouldContain(new KeyValuePair<string, string?>("key1", "value1"));
    }

    [Fact]
    public void StartConsumeActivity_ShouldSetMessageDestinationTag()
    {
        IInboundEnvelope envelope = CreateInboundEnvelope([]);
        using Activity activity = ActivitySources.StartConsumeActivity(envelope);

        Activity.Current.ShouldNotBeNull();
        Activity.Current.Tags.ShouldContain(new KeyValuePair<string, string?>(ActivityTagNames.MessageDestination, "Endpoint"));
    }

    [Fact]
    public void StartAssembledMessageConsumeActivity_ShouldStartChildOfCurrentActivity()
    {
        IInboundEnvelope envelope = CreateInboundEnvelope([]);
        using Activity chunkActivity = ActivitySources.StartConsumeActivity(envelope);
        chunkActivity.AddBaggage("key1", "value1");

        using Activity activity = ActivitySources.StartAssembledMessageConsumeActivity(envelope);

        activity.ShouldNotBeSameAs(chunkActivity);
        Activity.Current.ShouldBeSameAs(activity);
        activity.ParentSpanId.ShouldBe(chunkActivity.SpanId);
        activity.OperationName.ShouldBe(chunkActivity.OperationName);
        activity.GetBaggageItem("key1").ShouldBe("value1");
        activity.Tags.ShouldContain(new KeyValuePair<string, string?>(ActivityTagNames.MessageDestination, "Endpoint"));
    }

    [Fact]
    public void StartConsumeActivity_ShouldStartsActivityThroughSource_WhenListenerIsSetup()
    {
        using TestActivityListener listener = new();

        IInboundEnvelope envelope = CreateInboundEnvelope([]);
        using Activity activity = ActivitySources.StartConsumeActivity(envelope);

        listener.Activities.ShouldContain(activity);
        Activity.Current.ShouldNotBeNull();
        Activity.Current.ShouldBeSameAs(activity);
    }

    [Fact]
    public void StartAssembledMessageConsumeActivity_ShouldStartConsumerActivityThroughSource_WhenListenerIsSetup()
    {
        using TestActivityListener listener = new();

        using Activity activity = ActivitySources.StartAssembledMessageConsumeActivity(CreateInboundEnvelope([]));

        listener.Activities.ShouldContain(activity);
        activity.Kind.ShouldBe(ActivityKind.Consumer);
    }

    [Fact]
    public void StartConsumeActivity_ShouldSetRemoteParent_WhenListenerIsSetup()
    {
        using TestActivityListener listener = new();

        MessageHeaderCollection headers = new()
        {
            { DefaultMessageHeaders.TraceId, "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01" }
        };

        IInboundEnvelope envelope = CreateInboundEnvelope(headers);
        using Activity activity = ActivitySources.StartConsumeActivity(envelope);

        listener.Activities.ShouldContain(activity);
        activity.HasRemoteParent.ShouldBeTrue();
        activity.ParentSpanId.ToString().ShouldBe("b7ad6b7169203331");
    }

    [Fact]
    public void UpdateConsumeActivity_ShouldSetTraceIdOnCurrentActivity()
    {
        using Activity activity = new("activity");
        activity.Start();

        MessageHeaderCollection headers = new()
        {
            { DefaultMessageHeaders.TraceId, "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01" }
        };

        IInboundEnvelope envelope = CreateInboundEnvelope(headers);
        ActivitySources.UpdateConsumeActivity(envelope);

        Activity.Current.ShouldNotBeNull();
        Activity.Current.TraceId.ToString().ShouldBe("0af7651916cd43dd8448eb211c80319c");
        Activity.Current.TraceStateString.ShouldBe(null);
    }

    [Fact]
    public void UpdateConsumeActivity_ShouldSetTraceIdAndStateOnCurrentActivity()
    {
        using Activity activity = new("activity");
        activity.Start();

        MessageHeaderCollection headers = new()
        {
            { DefaultMessageHeaders.TraceId, "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01" },
            { DefaultMessageHeaders.TraceState, "my-state" }
        };

        IInboundEnvelope envelope = CreateInboundEnvelope(headers);
        ActivitySources.UpdateConsumeActivity(envelope);

        Activity.Current.ShouldNotBeNull();
        Activity.Current.TraceId.ToString().ShouldBe("0af7651916cd43dd8448eb211c80319c");
        Activity.Current.TraceStateString.ShouldBe("my-state");
    }

    [Fact]
    public void UpdateConsumeActivity_ShouldSetRemoteParentOnCurrentActivity()
    {
        using TestActivityListener listener = new();
        using Activity activity = new("activity");
        activity.Start();

        MessageHeaderCollection headers = new()
        {
            { DefaultMessageHeaders.TraceId, "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01" }
        };

        IInboundEnvelope envelope = CreateInboundEnvelope(headers);
        ActivitySources.UpdateConsumeActivity(envelope);

        Activity.Current.ShouldBeSameAs(activity);
        activity.HasRemoteParent.ShouldBeTrue();
        activity.ParentSpanId.ToString().ShouldBe("b7ad6b7169203331");
    }

    [Fact]
    public void UpdateConsumeActivity_ShouldNotModifyCurrentActivity_WhenHeadersNotSet()
    {
        using Activity activity = new("activity");
        activity.Start();
        string traceId = activity.TraceId.ToString();

        IInboundEnvelope envelope = CreateInboundEnvelope([]);
        ActivitySources.UpdateConsumeActivity(envelope);

        Activity.Current.ShouldNotBeNull();
        Activity.Current.TraceId.ToString().ShouldBe(traceId);
        Activity.Current.TraceStateString.ShouldBeNull();
        Activity.Current.Baggage.ShouldBeEmpty();
    }

    [Fact]
    public void UpdateConsumeActivity_ShouldReplaceBaggageOnCurrentActivity()
    {
        using Activity activity = new("activity");
        activity.AddBaggage("another-key", "another-value");
        activity.Start();

        MessageHeaderCollection headers = new()
        {
            { DefaultMessageHeaders.TraceId, "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01" },
            { DefaultMessageHeaders.TraceBaggage, "key1=value1" }
        };

        IInboundEnvelope envelope = CreateInboundEnvelope(headers);
        ActivitySources.UpdateConsumeActivity(envelope);

        Activity.Current.ShouldNotBeNull();
        Activity.Current.Baggage.Count().ShouldBe(1);
        Activity.Current.Baggage.ShouldContain(new KeyValuePair<string, string?>("key1", "value1"));
    }

    [Fact]
    public void UpdateConsumeActivity_ShouldSetMessageDestinationTag()
    {
        using Activity activity = new("activity");
        activity.Start();

        IInboundEnvelope envelope = CreateInboundEnvelope([]);
        ActivitySources.UpdateConsumeActivity(envelope);

        Activity.Current.ShouldNotBeNull();
        Activity.Current.Tags.ShouldContain(new KeyValuePair<string, string?>(ActivityTagNames.MessageDestination, "Endpoint"));
    }

    [Fact]
    public void UpdateConsumeActivity_ShouldDoNothing_WhenNoActivityIsRunning()
    {
        MessageHeaderCollection headers = new()
        {
            { DefaultMessageHeaders.TraceId, "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01" }
        };

        IInboundEnvelope envelope = CreateInboundEnvelope(headers);
        ActivitySources.UpdateConsumeActivity(envelope);

        Activity.Current.ShouldBeNull();
    }

    [Fact]
    public void GetCurrentProduceActivity_ShouldReturnCurrentProduceActivity()
    {
        using Activity activity = ActivitySources.StartProduceActivity(CreateOutboundEnvelope([]));

        Activity? currentProduceActivity = ActivitySources.GetCurrentProduceActivity();

        currentProduceActivity.ShouldBeSameAs(activity);
    }

    [Fact]
    public void GetCurrentProduceActivity_ShouldReturnNull_WhenCurrentActivityIsNotProduceActivity()
    {
        using Activity activity = new Activity("Other").Start();

        Activity? currentProduceActivity = ActivitySources.GetCurrentProduceActivity();

        currentProduceActivity.ShouldBeNull();
    }

    [Fact]
    public void GetCurrentProduceActivity_ShouldReturnNull_WhenNoActivityIsRunning()
    {
        Activity? currentProduceActivity = ActivitySources.GetCurrentProduceActivity();

        currentProduceActivity.ShouldBeNull();
    }

    [Fact]
    public void StopPreservingCurrent_ShouldKeepCurrentActivity()
    {
        using Activity parentActivity = new Activity("Parent").Start();
        using Activity activity = new Activity("Produce").Start();
        using Activity otherActivity = new Activity("Other").Start();

        activity.StopPreservingCurrent();

        activity.IsStopped.ShouldBeTrue();
        Activity.Current.ShouldBe(otherActivity);
    }

    [Fact]
    public async Task StopPreservingCurrent_ShouldKeepCurrentActivity_WhenCurrentActivityIsStopped()
    {
        // The current activity of a flow whose activity was stopped in another flow (e.g. the subscriber of a streamed sequence)
        Activity staleActivity = new Activity("Stale").Start();
        await Task.Run(staleActivity.Stop);
        Activity activity = await Task.Run(
            () =>
            {
                // Started without a previous activity, which Activity.Stop would otherwise set as current
                Activity.Current = null;
                return new Activity("Produce").Start();
            });

        activity.StopPreservingCurrent();

        activity.IsStopped.ShouldBeTrue();
        Activity.Current.ShouldBeSameAs(staleActivity);
    }

    [Fact]
    public void StopPreservingCurrent_ShouldRestorePreviouslyCurrentActivity_WhenStoppingCurrentActivity()
    {
        using Activity parentActivity = new Activity("Parent").Start();
        using Activity activity = new Activity("Produce").Start();

        activity.StopPreservingCurrent();

        activity.IsStopped.ShouldBeTrue();
        Activity.Current.ShouldBe(parentActivity);
    }

    private static IOutboundEnvelope CreateOutboundEnvelope(MessageHeaderCollection headers) =>
        new OutboundEnvelope(null, headers, TestProducerEndpointConfiguration.GetDefault(), Substitute.For<IProducer>());

    private static IInboundEnvelope CreateInboundEnvelope(MessageHeaderCollection headers) =>
        new InboundEnvelope(
            Stream.Null,
            headers,
            new TestConsumerEndpointConfiguration("Endpoint").GetDefaultEndpoint(),
            Substitute.For<IConsumer>(),
            new TestOffset("key", "7"));

    private sealed class TestActivityListener : IDisposable
    {
        private readonly ActivityListener _listener;

        private readonly ConcurrentQueue<Activity> _activities = new();

        public TestActivityListener()
        {
            _listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == "Silverback.Integration.Consume",
                ActivityStarted = _activities.Enqueue,
                Sample = (ref _) => ActivitySamplingResult.AllDataAndRecorded
            };
            ActivitySource.AddActivityListener(_listener);
        }

        public IEnumerable<Activity> Activities => [.. _activities];

        public void Dispose() => _listener.Dispose();
    }
}
