// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using Shouldly;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Serialization;
using Silverback.Tests.Types;
using Silverback.Tests.Types.Domain;
using Silverback.Util;
using Xunit;

namespace Silverback.Tests.Integration.Newtonsoft.Messaging.Serialization;

public class NewtonsoftJsonMessageSerializerTests
{
    [Fact]
    public async Task SerializeAsync_ShouldSerialize()
    {
        TestEventOne message = new() { Content = "the message" };
        MessageHeaderCollection headers = [];

        NewtonsoftJsonMessageSerializer serializer = new();

        Stream? serialized = await serializer.SerializeAsync(message, headers, TestProducerEndpoint.GetDefault());

        byte[] expected = "{\"Content\":\"the message\"}"u8.ToArray();
        serialized.ReadAll().ShouldBe(expected);
    }

    [Fact]
    public async Task SerializeAsync_ShouldResetStreamPosition()
    {
        TestEventOne message = new() { Content = "the message" };
        NewtonsoftJsonMessageSerializer serializer = new();

        Stream? serialized = await serializer.SerializeAsync(message, [], TestProducerEndpoint.GetDefault());

        serialized.ShouldNotBeNull();
        serialized.Position.ShouldBe(0);
    }

    [Theory]
    [InlineData(MessageEncoding.Default)]
    [InlineData(MessageEncoding.ASCII)]
    [InlineData(MessageEncoding.UTF8)]
    [InlineData(MessageEncoding.UTF32)]
    [InlineData(MessageEncoding.Unicode)]
    public async Task SerializeAsync_ShouldUseConfiguredEncodingWithoutPreamble(MessageEncoding encoding)
    {
        TestEventOne message = new() { Content = "the message" };
        NewtonsoftJsonMessageSerializer serializer = new(encoding: encoding);

        Stream? serialized = await serializer.SerializeAsync(message, [], TestProducerEndpoint.GetDefault());

        byte[] expected = encoding.ToEncoding().GetBytes("{\"Content\":\"the message\"}");
        serialized.ReadAll().ShouldBe(expected);
    }

    [Fact]
    public async Task SerializeAsync_ShouldAddTypeHeader()
    {
        TestEventOne message = new() { Content = "the message" };
        MessageHeaderCollection headers = [];

        NewtonsoftJsonMessageSerializer serializer = new();

        await serializer.SerializeAsync(message, headers, TestProducerEndpoint.GetDefault());

        headers.GetValue("x-message-type").ShouldBe(typeof(TestEventOne).AssemblyQualifiedName);
    }

    [Fact]
    public async Task SerializeAsync_ShouldNotAddTypeHeader_WhenDisabled()
    {
        TestEventOne message = new() { Content = "the message" };
        MessageHeaderCollection headers = [];

        NewtonsoftJsonMessageSerializer serializer = new(mustSetTypeHeader: false);

        await serializer.SerializeAsync(message, headers, TestProducerEndpoint.GetDefault());

        headers.GetValue("x-message-type").ShouldBeNull();
    }

    [Fact]
    public async Task SerializeAsync_ByteArray_ReturnedUnmodified()
    {
        byte[] messageBytes = "test"u8.ToArray();

        NewtonsoftJsonMessageSerializer serializer = new();

        Stream? serialized = await serializer.SerializeAsync(
            messageBytes,
            [],
            TestProducerEndpoint.GetDefault());

        serialized.ReadAll().ShouldBe(messageBytes);
    }

    [Fact]
    public async Task SerializeAsync_Stream_ReturnedUnmodified()
    {
        MemoryStream stream = new("test"u8.ToArray());

        NewtonsoftJsonMessageSerializer serializer = new();

        Stream? serialized = await serializer.SerializeAsync(
            stream,
            [],
            TestProducerEndpoint.GetDefault());

        serialized.ShouldBeSameAs(stream);
    }

    [Fact]
    public async Task SerializeAsync_NullMessage_NullReturned()
    {
        NewtonsoftJsonMessageSerializer serializer = new();

        Stream? serialized = await serializer
            .SerializeAsync(null, [], TestProducerEndpoint.GetDefault());

        serialized.ShouldBeNull();
    }

    [Fact]
    public void Equals_SameInstance_TrueReturned()
    {
        NewtonsoftJsonMessageSerializer serializer1 = new();
        NewtonsoftJsonMessageSerializer serializer2 = serializer1;

        serializer1.Equals(serializer2).ShouldBeTrue();
        serializer1.Equals((object)serializer2).ShouldBeTrue();
    }

    [Fact]
    public void Equals_SameSettings_TrueReturned()
    {
        NewtonsoftJsonMessageSerializer serializer1 = new(
            new JsonSerializerSettings
            {
                MaxDepth = 42,
                NullValueHandling = NullValueHandling.Ignore
            });

        NewtonsoftJsonMessageSerializer serializer2 = new(
            new JsonSerializerSettings
            {
                MaxDepth = 42,
                NullValueHandling = NullValueHandling.Ignore
            });

        bool result = Equals(serializer1, serializer2);

        result.ShouldBeTrue();
    }

    [Fact]
    public void Equals_DefaultSettings_TrueReturned()
    {
        NewtonsoftJsonMessageSerializer serializer1 = new();
        NewtonsoftJsonMessageSerializer serializer2 = new();

        bool result = Equals(serializer1, serializer2);

        result.ShouldBeTrue();
    }

    [Fact]
    public void Equals_DifferentSettings_FalseReturned()
    {
        NewtonsoftJsonMessageSerializer serializer1 = new(
            new JsonSerializerSettings
            {
                MaxDepth = 42,
                NullValueHandling = NullValueHandling.Ignore
            });

        NewtonsoftJsonMessageSerializer serializer2 = new(
            new JsonSerializerSettings
            {
                NullValueHandling = NullValueHandling.Include
            });

        bool result = Equals(serializer1, serializer2);

        result.ShouldBeFalse();
    }

    [Fact]
    public void Equals_ShouldReturnFalse_WhenDifferentContractResolver()
    {
        NewtonsoftJsonMessageSerializer serializer1 = new(
            new JsonSerializerSettings
            {
                ContractResolver = new CamelCasePropertyNamesContractResolver()
            });

        NewtonsoftJsonMessageSerializer serializer2 = new(
            new JsonSerializerSettings
            {
                ContractResolver = new DefaultContractResolver()
            });

        bool result = Equals(serializer1, serializer2);

        result.ShouldBeFalse();
    }

    [Fact]
    public void Equals_ShouldReturnFalse_WhenDifferentEncoding()
    {
        NewtonsoftJsonMessageSerializer serializer1 = new(encoding: MessageEncoding.UTF8);
        NewtonsoftJsonMessageSerializer serializer2 = new(encoding: MessageEncoding.Unicode);

        bool result = Equals(serializer1, serializer2);

        result.ShouldBeFalse();
    }

    [Fact]
    public void Equals_ShouldReturnFalse_WhenDifferentTypeHeaderSetting()
    {
        NewtonsoftJsonMessageSerializer serializer1 = new(mustSetTypeHeader: true);
        NewtonsoftJsonMessageSerializer serializer2 = new(mustSetTypeHeader: false);

        bool result = Equals(serializer1, serializer2);

        result.ShouldBeFalse();
    }

    [Fact]
    [SuppressMessage("ReSharper", "SuspiciousTypeConversion.Global", Justification = "Test code")]
    public void Equals_ShouldReturnFalse_WhenDifferentType()
    {
        NewtonsoftJsonMessageSerializer serializer1 = new();
        JsonMessageSerializer serializer2 = new();

        bool result = Equals(serializer1, serializer2);

        result.ShouldBeFalse();
    }

    [Fact]
    [SuppressMessage("Maintainability", "CA1508:Avoid dead conditional code", Justification = "Test code")]
    public void Equals_ShouldReturnFalse_WhenOtherIsNull()
    {
        NewtonsoftJsonMessageSerializer serializer = new();

        serializer.Equals(null).ShouldBeFalse();
        serializer.Equals((object?)null).ShouldBeFalse();
    }

    [Fact]
    public void GetHashCode_ShouldReturnSameValue_WhenEqual()
    {
        NewtonsoftJsonMessageSerializer serializer1 = new();
        NewtonsoftJsonMessageSerializer serializer2 = new();

        serializer1.GetHashCode().ShouldBe(serializer2.GetHashCode());
    }
}
