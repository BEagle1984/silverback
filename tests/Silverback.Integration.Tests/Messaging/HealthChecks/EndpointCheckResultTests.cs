// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using Shouldly;
using Silverback.Messaging.HealthChecks;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.HealthChecks;

public class EndpointCheckResultTests
{
    [Fact]
    public void Constructor_ShouldSetProperties()
    {
        EndpointCheckResult result = new("topic1", false, "error");

        result.EndpointName.ShouldBe("topic1");
        result.IsSuccessful.ShouldBeFalse();
        result.ErrorMessage.ShouldBe("error");
    }

    [Fact]
    public void Constructor_ShouldSetNullErrorMessage_WhenNotSpecified()
    {
        EndpointCheckResult result = new("topic1", true);

        result.EndpointName.ShouldBe("topic1");
        result.IsSuccessful.ShouldBeTrue();
        result.ErrorMessage.ShouldBeNull();
    }
}
