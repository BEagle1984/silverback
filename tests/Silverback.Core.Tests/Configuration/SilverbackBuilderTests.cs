// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Silverback.Configuration;
using Xunit;

namespace Silverback.Tests.Core.Configuration;

public partial class SilverbackBuilderTests
{
    [Fact]
    public void BusOptions_ShouldThrow_WhenAddSilverbackWasNotCalled()
    {
        SilverbackBuilder builder = new(new ServiceCollection());

        Action act = () => _ = builder.BusOptions;

        act.ShouldThrow<InvalidOperationException>().Message.ShouldBe("BusOptions not found, AddSilverback has not been called.");
    }
}
