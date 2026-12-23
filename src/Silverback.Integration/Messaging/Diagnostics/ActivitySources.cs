// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Silverback.Messaging.Messages;

namespace Silverback.Messaging.Diagnostics;

internal static class ActivitySources
{
    private const string ProduceActivityName = "Silverback.Integration.Produce";

    private const string ConsumeActivityName = "Silverback.Integration.Consume";

    private static readonly ActivitySource ProduceActivitySource = new(ProduceActivityName);

    private static readonly ActivitySource ConsumeActivitySource = new(ConsumeActivityName);

    // Returns the ambient produce activity (started by the outbox worker when producing outside the pipeline), ignoring any other activity
    // (e.g. the caller's own one). The operation name is checked, since the activity forcibly started when no one is listening doesn't
    // belong to the source.
    public static Activity? GetCurrentProduceActivity() =>
        Activity.Current is { OperationName: ProduceActivityName } activity ? activity : null;

    // Activity.Stop sets the current activity of the calling thread to the one that was current when the activity was started, which
    // pollutes the thread when the activity isn't the current one (e.g. when it's stopped from the thread delivering the broker
    // acknowledgment, or from the caller of a synchronous produce acknowledged before the produce returned)
    public static void StopPreservingCurrent(this Activity activity)
    {
        // Stopped in the flow where it's current (e.g. by the outbox worker, when the message is acknowledged before the produce returns):
        // the activity that was current before it was started is current again, as for any stopped activity, instead of the stopped one
        if (Activity.Current == activity)
        {
            activity.Stop();
            return;
        }

        CurrentActivitySnapshot snapshot = CurrentActivitySnapshot.Capture();

        activity.Stop();

        snapshot.Restore();
    }

    public static Activity StartProduceActivity(IOutboundEnvelope envelope) =>
        StartProduceActivity(envelope.Headers, envelope.EndpointConfiguration.RawName);

    public static Activity StartProduceActivity(MessageHeaderCollection headers, string endpointName)
    {
        // The headers already contain the trace context when producing a message stored in the outbox
        string? traceIdFromHeader = headers.GetValue(DefaultMessageHeaders.TraceId);
        string? traceState = headers.GetValue(DefaultMessageHeaders.TraceState);

        Activity activity = ProduceActivitySource.ForceStartActivity(
            ProduceActivityName,
            ActivityKind.Producer,
            traceIdFromHeader,
            traceState);

        if (traceIdFromHeader != null)
            activity.AddBaggageFromHeaders(headers);

        activity.SetEndpointName(endpointName);
        activity.SetMessageHeaders(headers);

        return activity;
    }

    public static Activity StartConsumeActivity(IInboundEnvelope envelope)
    {
        MessageHeaderCollection headers = envelope.Headers;
        string? traceIdFromHeader = headers.GetValue(DefaultMessageHeaders.TraceId);
        string? traceState = headers.GetValue(DefaultMessageHeaders.TraceState);

        Activity activity = ConsumeActivitySource.ForceStartActivity(
            ConsumeActivityName,
            ActivityKind.Consumer,
            traceIdFromHeader,
            traceState);

        activity.SetEndpointName(envelope.Endpoint.RawName);
        activity.AddBaggageFromHeaders(headers);

        return activity;
    }

    // Starts the activity of a message assembled from its chunks, as a child of the current one, which carries the tracing information
    // from the headers (including the baggage)
    public static Activity StartAssembledMessageConsumeActivity(IInboundEnvelope envelope)
    {
        Activity activity = ConsumeActivitySource.ForceStartActivity(ConsumeActivityName, ActivityKind.Consumer, null, null);
        activity.SetEndpointName(envelope.Endpoint.RawName);

        return activity;
    }

    public static void UpdateConsumeActivity(IInboundEnvelope envelope)
    {
        Activity? currentActivity = Activity.Current;

        if (currentActivity == null)
            return;

        using Activity activity = StartConsumeActivity(envelope);

        SetPrivateField(currentActivity, "_traceState", activity.TraceStateString);
        SetPrivateField(currentActivity, "_id", activity.Id);
        SetPrivateField(currentActivity, "_rootId", activity.RootId);
        SetPrivateField(currentActivity, "_parentId", activity.ParentId);
        SetPrivateField(currentActivity, "_parentSpanId", activity.ParentSpanId.ToString());
        SetPrivateField(currentActivity, "_traceId", activity.TraceId.ToString());
        SetPrivateField(currentActivity, "_spanId", activity.SpanId.ToString());
        SetProperty(currentActivity, nameof(Activity.HasRemoteParent), activity.HasRemoteParent);

        currentActivity.SetEndpointName(envelope.Endpoint.RawName);
        currentActivity.ClearBaggage();
        currentActivity.AddBaggageFromHeaders(envelope.Headers);
    }

    private static Activity ForceStartActivity(
        this ActivitySource activitySource,
        string activityName,
        ActivityKind kind,
        string? traceIdFromHeader,
        string? traceState)
    {
        Activity? activity = activitySource.StartWithTraceId(activityName, kind, traceIdFromHeader, traceState);

        if (activity == null)
        {
            // No one is listening, but we still force the activity to be started (the activity information might be logged)
            activity = new Activity(activityName);

            if (traceIdFromHeader != null)
                activity.SetTraceIdAndState(traceIdFromHeader, traceState);

            activity.Start();
        }

        return activity;
    }

    [SuppressMessage("Major Code Smell", "S3011:Reflection should not be used to increase accessibility of classes, methods, or fields", Justification = "The private fields of Activity are the only way to make the ambient activity continue the one created from the message headers")]
    [ExcludeFromCodeCoverage(Justification = "The field is missing (and skipped) only if a future runtime changes the Activity implementation")]
    private static void SetPrivateField(Activity activity, string fieldName, object? value) =>
        typeof(Activity).GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Instance)?.SetValue(activity, value);

    [ExcludeFromCodeCoverage(Justification = "The property is missing (and skipped) only if a future runtime changes the Activity implementation")]
    private static void SetProperty(Activity activity, string propertyName, object? value) =>
        typeof(Activity).GetProperty(propertyName)?.SetValue(activity, value);

    private static void AddBaggageFromHeaders(this Activity activity, MessageHeaderCollection headers)
    {
        string? baggage = headers.GetValue(DefaultMessageHeaders.TraceBaggage);

        if (baggage == null)
            return;

        activity.AddBaggageRange(ActivityBaggageSerializer.Deserialize(baggage));
    }
}
