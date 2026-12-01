// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Messages;
using Xunit;

namespace Silverback.Tests.Core.Configuration;

public partial class SilverbackBuilderTests
{
    [Fact]
    [SuppressMessage("Usage", "CA2263:Prefer generic overload when type is known", Justification = "Testing the non-generic overload")]
    public void HandleMessageOfType_ShouldAddHandledType_WhenTypeIsSpecified()
    {
        SilverbackBuilder builder = new ServiceCollection()
            .AddSilverback()
            .HandleMessagesOfType(typeof(UnhandledMessage));

        builder.BusOptions.MessageTypes.ShouldBe(
        [
            typeof(IMessage),
            typeof(UnhandledMessage)
        ]);
    }

    [Fact]
    public void HandleMessageOfType_ShouldAddHandledType_WhenGenericArgumentIsSpecified()
    {
        SilverbackBuilder builder = new ServiceCollection()
            .AddSilverback()
            .HandleMessagesOfType<UnhandledMessage>();

        builder.BusOptions.MessageTypes.ShouldBe(
        [
            typeof(IMessage),
            typeof(UnhandledMessage)
        ]);
    }

    [Fact]
    [SuppressMessage("Usage", "CA2263:Prefer generic overload when type is known", Justification = "Testing the non-generic overload")]
    public void HandleMessageOfType_ShouldAddHandledTypeOnce_WhenCalledTwice()
    {
        SilverbackBuilder builder = new ServiceCollection()
            .AddSilverback()
            .HandleMessagesOfType<UnhandledMessage>()
            .HandleMessagesOfType(typeof(UnhandledMessage));

        builder.BusOptions.MessageTypes.ShouldBe(
        [
            typeof(IMessage),
            typeof(UnhandledMessage)
        ]);
    }

    private class UnhandledMessage;
}
