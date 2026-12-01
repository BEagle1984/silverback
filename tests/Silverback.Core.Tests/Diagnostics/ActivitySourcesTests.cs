// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using Shouldly;
using Silverback.Diagnostics;
using Xunit;

namespace Silverback.Tests.Core.Diagnostics;

// The listeners are global: the tests listening to the subscriber activities must not run in parallel, since the sampling of a listener
// affects the activities started for the others
[Collection(ActivityListenersCollection)]
public class ActivitySourcesTests
{
    public const string ActivityListenersCollection = "ActivityListeners";

    [Fact]
    public void StartInvokeSubscriberActivity_ShouldAddTags_WhenAllDataIsRequested()
    {
        using ActivityListener listener = CreateListener(ActivitySamplingResult.AllData);
        MethodInfo methodInfo = typeof(TestSubscriber).GetMethod(nameof(TestSubscriber.Handle))!;

        using Activity? activity = ActivitySources.StartInvokeSubscriberActivity(methodInfo);

        activity.ShouldNotBeNull();
        activity.OperationName.ShouldBe("Silverback.Core.Subscribers.InvokeSubscriber");
        activity.GetTagItem("SubscriberType").ShouldBe(nameof(TestSubscriber));
        activity.GetTagItem("SubscriberMethod").ShouldBe(nameof(TestSubscriber.Handle));
    }

    [Fact]
    public void StartInvokeSubscriberActivity_ShouldTagGlobalSubscriberType_WhenMethodHasNoDeclaringType()
    {
        using ActivityListener listener = CreateListener(ActivitySamplingResult.AllData);
        DynamicMethod methodInfo = new("GlobalHandle", typeof(void), [typeof(object)]);

        using Activity? activity = ActivitySources.StartInvokeSubscriberActivity(methodInfo);

        activity.ShouldNotBeNull();
        activity.GetTagItem("SubscriberType").ShouldBe("global");
        activity.GetTagItem("SubscriberMethod").ShouldBe("GlobalHandle");
    }

    [Fact]
    public void StartInvokeSubscriberActivity_ShouldNotAddTags_WhenOnlyPropagationDataIsRequested()
    {
        using ActivityListener listener = CreateListener(ActivitySamplingResult.PropagationData);
        MethodInfo methodInfo = typeof(TestSubscriber).GetMethod(nameof(TestSubscriber.Handle))!;

        using Activity? activity = ActivitySources.StartInvokeSubscriberActivity(methodInfo);

        activity.ShouldNotBeNull();
        activity.IsAllDataRequested.ShouldBeFalse();
        activity.TagObjects.ShouldBeEmpty();
    }

    private static ActivityListener CreateListener(ActivitySamplingResult samplingResult)
    {
        ActivityListener listener = new()
        {
            ShouldListenTo = source => source.Name == "Silverback.Core.Subscribers",
            Sample = (ref _) => samplingResult
        };

        ActivitySource.AddActivityListener(listener);

        return listener;
    }

    private static class TestSubscriber
    {
        public static void Handle()
        {
            // Never invoked: only its metadata is used
        }
    }
}
