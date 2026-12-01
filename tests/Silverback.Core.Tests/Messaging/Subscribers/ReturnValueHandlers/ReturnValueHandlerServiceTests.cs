// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Publishing;
using Silverback.Messaging.Subscribers.ReturnValueHandlers;
using Silverback.Tests.Logging;
using Xunit;

namespace Silverback.Tests.Core.Messaging.Subscribers.ReturnValueHandlers;

public class ReturnValueHandlerServiceTests
{
    [Fact]
    public async Task HandleReturnValuesAsync_ShouldReturnNull_WhenReturnValueIsNull()
    {
        IReturnValueHandler handler = Substitute.For<IReturnValueHandler>();
        handler.CanHandle(Arg.Any<object>()).Returns(true);
        ReturnValueHandlerService service = new([handler]);

        IReadOnlyCollection<object?>? results = await service.HandleReturnValuesAsync(
            CreatePublisher(),
            null,
            typeof(object),
            ExecutionFlow.Async);

        results.ShouldBeNull();
        handler.DidNotReceiveWithAnyArgs().CanHandle(null!);
    }

    [Fact]
    public async Task HandleReturnValuesAsync_ShouldReturnNull_WhenReturnValueIsResultOfNonGenericTask()
    {
        IReturnValueHandler handler = Substitute.For<IReturnValueHandler>();
        handler.CanHandle(Arg.Any<object>()).Returns(true);
        ReturnValueHandlerService service = new([handler]);
        object voidTaskResult = Activator.CreateInstance(
            typeof(Task).Assembly.GetType("System.Threading.Tasks.VoidTaskResult", true)!)!;

        IReadOnlyCollection<object?>? results = await service.HandleReturnValuesAsync(
            CreatePublisher(),
            voidTaskResult,
            typeof(object),
            ExecutionFlow.Async);

        results.ShouldBeNull();
        handler.DidNotReceiveWithAnyArgs().CanHandle(null!);
    }

    [Fact]
    public async Task HandleReturnValuesAsync_ShouldThrow_WhenExecutionFlowIsInvalid()
    {
        IReturnValueHandler handler = Substitute.For<IReturnValueHandler>();
        handler.CanHandle(Arg.Any<object>()).Returns(true);
        ReturnValueHandlerService service = new([handler]);

        Func<Task> act = () => service.HandleReturnValuesAsync(CreatePublisher(), new object(), null, (ExecutionFlow)42).AsTask();

        await act.ShouldThrowAsync<ArgumentOutOfRangeException>();
    }

    private static Publisher CreatePublisher() =>
        (Publisher)ServiceProviderHelper
            .GetServiceProvider(services => services
                .AddFakeLogger()
                .AddSilverback())
            .GetRequiredService<IPublisher>();
}
