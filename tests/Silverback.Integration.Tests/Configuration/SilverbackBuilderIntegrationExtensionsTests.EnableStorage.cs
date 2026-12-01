// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Silverback.Configuration;
using Silverback.Storage;
using Silverback.Util;
using Xunit;

namespace Silverback.Tests.Integration.Configuration;

public partial class SilverbackBuilderIntegrationExtensionsTests
{
    [Fact]
    public void EnableStorage_ShouldRegisterStorageInitializer()
    {
        SilverbackBuilder builder = new ServiceCollection().AddSilverback();

        SilverbackBuilder result = builder.EnableStorage();

        result.ShouldBeSameAs(builder);
        builder.Services.GetAll<SilverbackStorageInitializer>().Count.ShouldBe(1);
    }

    [Fact]
    public void EnableStorage_ShouldRegisterStorageInitializerOnce_WhenCalledTwice()
    {
        SilverbackBuilder builder = new ServiceCollection().AddSilverback();

        builder.EnableStorage().EnableStorage();

        builder.Services.GetAll<SilverbackStorageInitializer>().Count.ShouldBe(1);
    }
}
