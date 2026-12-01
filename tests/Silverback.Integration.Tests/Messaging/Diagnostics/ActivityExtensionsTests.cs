// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics;
using Shouldly;
using Silverback.Messaging.Diagnostics;
using Silverback.Messaging.Messages;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Diagnostics;

public class ActivityExtensionsTests
{
    public ActivityExtensionsTests()
    {
        Activity.DefaultIdFormat = ActivityIdFormat.W3C;
    }

    [Fact]
    public void AddBaggageRange_ShouldAppendItems()
    {
        Activity activity = new("test");
        IList<KeyValuePair<string, string>> itemsToAdd =
        [
            new("key1", "value1"),
            new("key2", "value2"),
            new("key3", "value3")
        ];

        activity.AddBaggage("key0", "value0");

        activity.AddBaggageRange(itemsToAdd);

        activity.Baggage.ShouldBe(
            [
                new KeyValuePair<string, string?>("key0", "value0"),
                new KeyValuePair<string, string?>("key1", "value1"),
                new KeyValuePair<string, string?>("key2", "value2"),
                new KeyValuePair<string, string?>("key3", "value3")
            ],
            true);
    }

    [Fact]
    public void ClearBaggage_ShouldRemoveAllItems()
    {
        Activity activity = new("test");
        activity.AddBaggage("key1", "value1");
        activity.AddBaggage("key2", "value2");

        activity.ClearBaggage();

        activity.Baggage.ShouldBeEmpty();
    }

    [Fact]
    public void SetMessageHeaders_ShouldSetTraceIdHeader()
    {
        MessageHeaderCollection headers = [];

        Activity activity = new("test");
        activity.Start();
        activity.SetMessageHeaders(headers);

        headers.ShouldContain(new MessageHeader(DefaultMessageHeaders.TraceId, activity.Id));
    }

    [Fact]
    public void SetMessageHeaders_ShouldReplaceExistingTraceHeaders()
    {
        MessageHeaderCollection headers = new()
        {
            { DefaultMessageHeaders.TraceId, "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01" },
            { DefaultMessageHeaders.TraceState, "old-state" },
            { DefaultMessageHeaders.TraceBaggage, "key1=old" }
        };

        Activity activity = new("test");
        activity.Start();
        activity.TraceStateString = "new-state";
        activity.AddBaggage("key1", "new");
        activity.SetMessageHeaders(headers);

        headers.ShouldBe(
            [
                new MessageHeader(DefaultMessageHeaders.TraceId, activity.Id),
                new MessageHeader(DefaultMessageHeaders.TraceState, "new-state"),
                new MessageHeader(DefaultMessageHeaders.TraceBaggage, "key1=new")
            ],
            true);
    }

    [Fact]
    public void SetMessageHeaders_ShouldSetTraceStateHeader()
    {
        MessageHeaderCollection headers = [];

        Activity activity = new("test");
        activity.Start();
        activity.TraceStateString = "Test";
        activity.SetMessageHeaders(headers);

        headers.ShouldContain(new MessageHeader(DefaultMessageHeaders.TraceState, "Test"));
    }

    [Fact]
    public void SetMessageHeaders_ShouldNotSetTraceStateHeader_WhenTraceStateNotSet()
    {
        MessageHeaderCollection headers = [];

        Activity activity = new("test");
        activity.Start();
        activity.SetMessageHeaders(headers);

        headers.ShouldNotContain(header => header.Name == DefaultMessageHeaders.TraceState);
    }

    [Fact]
    public void SetMessageHeaders_ShouldSetBaggageHeader()
    {
        MessageHeaderCollection headers = [];

        Activity activity = new("test");
        activity.Start();
        activity.AddBaggage("key1", "value1");
        activity.SetMessageHeaders(headers);

        headers.ShouldContain(new MessageHeader(DefaultMessageHeaders.TraceBaggage, "key1=value1"));
    }

    [Fact]
    public void SetMessageHeaders_ShouldNotSetBaggageHeader_WhenBaggageNotSet()
    {
        MessageHeaderCollection headers = [];

        Activity activity = new("test");
        activity.Start();
        activity.SetMessageHeaders(headers);

        headers.ShouldNotContain(header => header.Name == DefaultMessageHeaders.TraceBaggage);
    }

    [Fact]
    public void SetMessageHeaders_ShouldThrow_WhenActivityNotStarted()
    {
        MessageHeaderCollection headers = [];
        Activity activity = new("test");

        Action act = () => activity.SetMessageHeaders(headers);

        act.ShouldThrow<InvalidOperationException>();
        headers.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void SetTraceIdAndState_ShouldNotSetParentIdOrState_WhenTraceIdIsNullOrEmpty(string? traceId)
    {
        Activity activity = new("test");
        activity.SetTraceIdAndState(traceId, "state=1");
        activity.Start();

        activity.ParentId.ShouldBeNull();
        activity.TraceStateString.ShouldBeNull();
    }

    [Fact]
    public void StartWithTraceId_ShouldReturnNull_WhenSourceHasNoListeners()
    {
        using ActivitySource activitySource = new($"{nameof(ActivityExtensionsTests)}.{Guid.NewGuid():N}");

        Activity? activity = activitySource.StartWithTraceId(
            "test",
            ActivityKind.Consumer,
            "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01",
            null);

        activity.ShouldBeNull();
    }

    [Fact]
    public void StartWithTraceId_ShouldContinueTrace_WhenTraceIdIsValid()
    {
        using ActivitySource activitySource = new($"{nameof(ActivityExtensionsTests)}.{Guid.NewGuid():N}");
        using ActivityListener listener = CreateListener(activitySource);

        using Activity? activity = activitySource.StartWithTraceId(
            "test",
            ActivityKind.Consumer,
            "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01",
            "state=1");

        activity.ShouldNotBeNull();
        activity.TraceId.ToString().ShouldBe("0af7651916cd43dd8448eb211c80319c");
        activity.ParentSpanId.ToString().ShouldBe("b7ad6b7169203331");
        activity.TraceStateString.ShouldBe("state=1");
        activity.HasRemoteParent.ShouldBeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("invalid")]
    public void StartWithTraceId_ShouldStartNewTrace_WhenTraceIdIsNullOrInvalid(string? traceId)
    {
        using ActivitySource activitySource = new($"{nameof(ActivityExtensionsTests)}.{Guid.NewGuid():N}");
        using ActivityListener listener = CreateListener(activitySource);

        using Activity? activity = activitySource.StartWithTraceId("test", ActivityKind.Consumer, traceId, "state=1");

        activity.ShouldNotBeNull();
        activity.OperationName.ShouldBe("test");
        activity.Kind.ShouldBe(ActivityKind.Consumer);
        activity.ParentSpanId.ShouldBe(default);
        activity.HasRemoteParent.ShouldBeFalse();
        activity.TraceStateString.ShouldBeNull();
    }

    [Fact]
    public void SetTraceIdAndState_ShouldSetActivityParentId()
    {
        Activity activity = new("test");
        activity.SetTraceIdAndState("00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01", "state=1");
        activity.Start();

        activity.ParentId.ShouldBe("00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01");
        activity.TraceId.ToString().ShouldBe("0af7651916cd43dd8448eb211c80319c");
        activity.Id.ShouldStartWith("00-0af7651916cd43dd8448eb211c80319c");
        activity.TraceStateString.ShouldBe("state=1");
    }

    [Fact]
    public void SetEndpointName_ShouldAddDestinationTag()
    {
        Activity activity = new("test");
        activity.SetEndpointName("MyEndpoint");

        activity.Tags.ShouldContain(pair => pair.Key == ActivityTagNames.MessageDestination && pair.Value == "MyEndpoint");
    }

    private static ActivityListener CreateListener(ActivitySource activitySource)
    {
        ActivityListener listener = new()
        {
            ShouldListenTo = source => source == activitySource,
            Sample = (ref _) => ActivitySamplingResult.AllDataAndRecorded
        };

        ActivitySource.AddActivityListener(listener);

        return listener;
    }
}
