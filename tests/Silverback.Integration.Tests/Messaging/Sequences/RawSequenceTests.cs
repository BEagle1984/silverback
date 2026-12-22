// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Sequences;
using Silverback.Messaging.Sequences.Chunking;
using Silverback.Tests.Logging;
using Silverback.Tests.Types;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Sequences;

public class RawSequenceTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(null, 30)]
    [InlineData(5, 5)]
    public async Task AddAsync_ShouldEnforceOwnTimeout_WhenEndpointHasChunkTimeout(int? timeoutMinutes, int expectedTimeoutMinutes)
    {
        ObservableFakeTimeProvider timeProvider = new();
        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services => services
            .AddSingleton<TimeProvider>(timeProvider)
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker());
        TestConsumerEndpointConfiguration endpointConfiguration = new("test")
        {
            Chunk = new ConsumerChunkSettings { Timeout = TimeSpan.FromMinutes(1) }
        };
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(
            serviceProvider: serviceProvider,
            endpoint: endpointConfiguration.GetDefaultEndpoint());
        using TestRawSequence sequence = new(context, timeoutMinutes == null ? null : TimeSpan.FromMinutes(timeoutMinutes.Value));
        await sequence.AddAsync(context.Envelope, null, false).WaitAsync(Timeout);
        await timeProvider.WaitForStartedTimersAsync(1);

        // The timer waits for the last millisecond only if it found the timeout not elapsed yet
        timeProvider.Advance(TimeSpan.FromMinutes(expectedTimeoutMinutes) - TimeSpan.FromMilliseconds(1));
        await timeProvider.WaitForStartedTimersAsync(2);
        timeProvider.StartedTimers[1].ShouldBe(TimeSpan.FromMilliseconds(1));
        sequence.IsPending.ShouldBeTrue();

        timeProvider.Advance(TimeSpan.FromMilliseconds(1));
        await AsyncTestingUtil.WaitAsync(() => sequence.IsAborted);
        sequence.IsAborted.ShouldBeTrue();
        sequence.AbortReason.ShouldBe(SequenceAbortReason.IncompleteSequence);
    }

    private sealed class TestRawSequence : RawSequence
    {
        public TestRawSequence(ConsumerPipelineContext context, TimeSpan? timeout)
            : base("test-sequence", context, timeout: timeout)
        {
        }
    }
}
