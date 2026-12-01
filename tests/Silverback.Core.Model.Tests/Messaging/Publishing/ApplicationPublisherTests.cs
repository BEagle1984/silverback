// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using NSubstitute;
using Shouldly;
using Silverback.Messaging.Publishing;
using Xunit;

namespace Silverback.Tests.Core.Model.Messaging.Publishing;

public partial class ApplicationPublisherTests
{
    [Fact]
    public void Context_ShouldReturnPublisherContext()
    {
        ISilverbackContext context = Substitute.For<ISilverbackContext>();
        IPublisher publisher = Substitute.For<IPublisher>();
        publisher.Context.Returns(context);
        ApplicationPublisher applicationPublisher = new(publisher);

        applicationPublisher.Context.ShouldBeSameAs(context);
    }
}
