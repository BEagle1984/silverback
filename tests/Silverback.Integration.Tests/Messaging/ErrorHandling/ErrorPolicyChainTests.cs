// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Consuming.ErrorHandling;
using Silverback.Messaging.Messages;
using Silverback.Tests.Integration.TestTypes;
using Silverback.Tests.Logging;
using Silverback.Tests.Types;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.ErrorHandling;

public class ErrorPolicyChainTests
{
    private readonly IServiceProvider _serviceProvider;

    public ErrorPolicyChainTests()
    {
        ServiceCollection services = [];

        services
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker();

        _serviceProvider = services.BuildServiceProvider();
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(0, false)]
    public void Validate_ShouldValidateEachPolicy(int maxFailedAttempts, bool isValid)
    {
        ErrorPolicyChain chain = new(
            new RetryErrorPolicy { MaxFailedAttempts = 1 },
            new TestErrorPolicy { MaxFailedAttempts = maxFailedAttempts });

        Action act = chain.Validate;

        if (isValid)
        {
            act.ShouldNotThrow();
        }
        else
        {
            act.ShouldThrow<BrokerConfigurationException>().Message
                .ShouldBe("TestErrorPolicy.MaxFailedAttempts must be greater than or equal to 1.");
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Validate_ShouldThrow_WhenChainWithInvalidMaxFailedAttemptsIsAlreadyBuilt(int maxFailedAttempts)
    {
        ErrorPolicyChain chain = new(
            new RetryErrorPolicy { MaxFailedAttempts = 3 },
            new TestErrorPolicy { MaxFailedAttempts = maxFailedAttempts });
        chain.Build(_serviceProvider);

        Action act = chain.Validate;

        act.ShouldThrow<BrokerConfigurationException>().Message
            .ShouldBe("TestErrorPolicy.MaxFailedAttempts must be greater than or equal to 1.");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(130)]
    public void CanHandle_ShouldReturnTrueRegardlessOfFailedAttempts(int failedAttempts)
    {
        MemoryStream rawMessage = new();
        MessageHeader[] headers =
        [
            new(DefaultMessageHeaders.FailedAttempts, failedAttempts.ToString(CultureInfo.InvariantCulture))
        ];

        TestErrorPolicy testPolicy = new();

        IErrorPolicyImplementation chain = new ErrorPolicyChain(
                new RetryErrorPolicy
                {
                    MaxFailedAttempts = 3
                },
                testPolicy)
            .Build(_serviceProvider);

        bool result = chain.CanHandle(
            ConsumerPipelineContextHelper.CreateSubstitute(
                new InboundEnvelope(
                    rawMessage,
                    headers,
                    TestConsumerEndpoint.GetDefault(),
                    Substitute.For<IConsumer>(),
                    new TestOffset())),
            new InvalidOperationException("test"));

        result.ShouldBeTrue();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task HandleErrorAsync_ShouldApplyPoliciesAccordingToMaxFailedAttempts(int failedAttempts)
    {
        MemoryStream rawMessage = new();
        MessageHeader[] headers =
        [
            new(DefaultMessageHeaders.FailedAttempts, failedAttempts.ToString(CultureInfo.InvariantCulture))
        ];

        TestErrorPolicy testPolicy = new();

        IErrorPolicyImplementation chain = new ErrorPolicyChain(
                new RetryErrorPolicy
                {
                    MaxFailedAttempts = 3
                },
                testPolicy)
            .Build(_serviceProvider);

        await chain.HandleErrorAsync(
            ConsumerPipelineContextHelper.CreateSubstitute(
                new InboundEnvelope(
                    rawMessage,
                    headers,
                    TestConsumerEndpoint.GetDefault(),
                    Substitute.For<IConsumer>(),
                    new TestOffset())),
            new InvalidOperationException("test"));

        testPolicy.Applied.ShouldBe(failedAttempts > 3);
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(2, 0)]
    [InlineData(3, 1)]
    [InlineData(4, 1)]
    [InlineData(5, 2)]
    public async Task HandleErrorAsync_ShouldApplyCorrectPolicyAccordingToMaxFailedAttempts(int failedAttempts, int expectedAppliedPolicy)
    {
        MemoryStream rawMessage = new();
        MessageHeader[] headers =
        [
            new(DefaultMessageHeaders.FailedAttempts, failedAttempts.ToString(CultureInfo.InvariantCulture))
        ];

        ErrorPolicyBase[] policies =
        [
            new TestErrorPolicy { MaxFailedAttempts = 2 },
            new TestErrorPolicy { MaxFailedAttempts = 2 },
            new TestErrorPolicy { MaxFailedAttempts = 2 }
        ];

        IErrorPolicyImplementation chain = new ErrorPolicyChain(policies).Build(_serviceProvider);

        await chain.HandleErrorAsync(
            ConsumerPipelineContextHelper.CreateSubstitute(
                new InboundEnvelope(
                    rawMessage,
                    headers,
                    TestConsumerEndpoint.GetDefault(),
                    Substitute.For<IConsumer>(),
                    new TestOffset())),
            new InvalidOperationException("test"));

        for (int i = 0; i < policies.Length; i++)
        {
            TestErrorPolicy testErrorPolicy = policies[i].ShouldBeOfType<TestErrorPolicy>();
            testErrorPolicy.Applied.ShouldBe(i == expectedAppliedPolicy);
        }
    }

    [Fact]
    public async Task HandleErrorAsync_ShouldApplyCorrectPolicyIgnoringFailedAttemptsWhenMaxFailedAttemptsIsNotSet()
    {
        MemoryStream rawMessage = new();
        MessageHeader[] headers =
        [
            new(DefaultMessageHeaders.FailedAttempts, 42)
        ];

        ErrorPolicyBase[] policies =
        [
            new TestErrorPolicy { MaxFailedAttempts = 2 },
            new TestErrorPolicy(),
            new TestErrorPolicy { MaxFailedAttempts = 2 }
        ];

        IErrorPolicyImplementation chain = new ErrorPolicyChain(policies).Build(_serviceProvider);

        await chain.HandleErrorAsync(
            ConsumerPipelineContextHelper.CreateSubstitute(
                new InboundEnvelope(
                    rawMessage,
                    headers,
                    TestConsumerEndpoint.GetDefault(),
                    Substitute.For<IConsumer>(),
                    new TestOffset())),
            new InvalidOperationException("test"));

        TestErrorPolicy testErrorPolicy = policies[1].ShouldBeOfType<TestErrorPolicy>();
        testErrorPolicy.Applied.ShouldBeTrue();
    }

    [Fact]
    public void Build_ShouldCapStackedMaxFailedAttempts_WhenSumOverflows()
    {
        ErrorPolicyBase[] policies =
        [
            new RetryErrorPolicy { MaxFailedAttempts = 2 },
            new RetryErrorPolicy { MaxFailedAttempts = int.MaxValue },
            new SkipMessageErrorPolicy { MaxFailedAttempts = 1 }
        ];
        ErrorPolicyChain errorPolicyChain = new(policies);

        errorPolicyChain.Build(_serviceProvider);

        policies.Select(policy => policy.MaxFailedAttempts).ShouldBe([2, int.MaxValue, int.MaxValue]);

        // The same chain is validated again when it's shared with another host
        Action act = errorPolicyChain.Validate;
        act.ShouldNotThrow();
    }

    [Fact]
    public async Task Build_ShouldStackMaxFailedAttemptsOnlyOnce_WhenCalledMultipleTimes()
    {
        ErrorPolicyBase[] policies =
        [
            new RetryErrorPolicy { MaxFailedAttempts = 2 },
            new SkipMessageErrorPolicy { MaxFailedAttempts = 2 }
        ];
        ErrorPolicyChain errorPolicyChain = new(policies);

        // The chain is built for each failed message
        errorPolicyChain.Build(_serviceProvider);
        IErrorPolicyImplementation chain = errorPolicyChain.Build(_serviceProvider);

        policies.Select(policy => policy.MaxFailedAttempts).ShouldBe([2, 4]);

        bool result = await chain.HandleErrorAsync(
            ConsumerPipelineContextHelper.CreateSubstitute(
                new InboundEnvelope(
                    new MemoryStream(),
                    [new MessageHeader(DefaultMessageHeaders.FailedAttempts, 5)],
                    TestConsumerEndpoint.GetDefault(),
                    Substitute.For<IConsumer>(),
                    new TestOffset()),
                _serviceProvider),
            new InvalidOperationException("test"));

        // No policy handles the 5th failed attempt: the retry policy handles up to 2 and the skip policy up to 4
        result.ShouldBeFalse();
    }
}
