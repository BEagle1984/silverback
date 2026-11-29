// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Confluent.Kafka;
using Confluent.SchemaRegistry;
using Shouldly;
using Silverback.Messaging.Serialization;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Testing.Messaging.Serialization;

[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "Nothing to dispose")]
public class MockedConfluentSchemaRegistryClientTests
{
    private const string AvroSchema =
        "{\"type\":\"record\",\"name\":\"AvroMessage\",\"namespace\":\"Silverback.Tests.Integration.E2E.TestTypes.Messages\"," +
        "\"fields\":[{\"name\":\"number\",\"type\":\"string\"}]}";

    private const string OtherAvroSchema =
        "{\"type\":\"record\",\"name\":\"AvroMessage2\",\"namespace\":\"Silverback.Tests.Integration.E2E.TestTypes.Messages\"," +
        "\"fields\":[{\"name\":\"number\",\"type\":\"string\"}]}";

    private const string UnsortedJsonSchema = "{ \"type\": \"object\", \"title\": \"TestEvent\", \"properties\": { \"b\": { \"type\": \"string\" }, \"a\": { \"type\": \"string\" } } }";

    private const string SortedJsonSchema = "{\"properties\":{\"a\":{\"type\":\"string\"},\"b\":{\"type\":\"string\"}},\"title\":\"TestEvent\",\"type\":\"object\"}";

    private readonly MockedConfluentSchemaRegistryClient _client = new();

    [Fact]
    public async Task RegisterSchemaAsync_ShouldRegisterAvroSchema_WhenPassingSchemaAsString()
    {
        string schema =
            "{\"type\":\"record\",\"name\":\"AvroMessage\",\"namespace\":\"Silverback.Tests.Integration.E2E.TestTypes.Messages\"," +
            "\"fields\":[{\"name\":\"number\",\"type\":\"string\"}]}";

        int id = await _client.RegisterSchemaAsync("subject", schema);

        Schema registeredSchema = await _client.GetSchemaBySubjectAndIdAsync("subject", id);
        registeredSchema.ShouldNotBeNull();
        registeredSchema.SchemaString.ShouldBe(schema);
    }

    [Fact]
    public async Task RegisterSchemaAsync_ShouldRegisterAvroSchema()
    {
        string schema =
            "{\"type\":\"record\",\"name\":\"AvroMessage\",\"namespace\":\"Silverback.Tests.Integration.E2E.TestTypes.Messages\"," +
            "\"fields\":[{\"name\":\"number\",\"type\":\"string\"}]}";

        int id = await _client.RegisterSchemaAsync("subject", new Schema(schema, SchemaType.Avro));

        Schema registeredSchema = await _client.GetSchemaBySubjectAndIdAsync("subject", id);
        registeredSchema.ShouldNotBeNull();
        registeredSchema.SchemaString.ShouldBe(schema);
    }

    [Fact]
    public async Task RegisterSchemaAsync_ShouldRegisterJsonSchema()
    {
        string schema =
            "{\"$schema\":\"http://json-schema.org/draft-04/schema#\",\"additionalProperties\":false," +
            "\"properties\":{\"ContentEventOne\":{\"type\":[\"null\",\"string\"]}},\"title\":\"TestEventOne\",\"type\":\"object\"}";

        int id = await _client.RegisterSchemaAsync("subject", new Schema(schema, SchemaType.Json));

        Schema registeredSchema = await _client.GetSchemaBySubjectAndIdAsync("subject", id);
        registeredSchema.ShouldNotBeNull();
        registeredSchema.SchemaString.ShouldBe(schema);
    }

    [Fact]
    public async Task RegisterSchemaAsync_ShouldRegisterProtobufSchema()
    {
        string schema =
            """
            syntax = "proto3";

            package Silverback.Tests.Integration.E2E.TestTypes.Messages;

            message ProtobufMessage {
              string number = 1;
            }
            """;

        int id = await _client.RegisterSchemaAsync("subject", new Schema(schema, SchemaType.Protobuf));

        Schema registeredSchema = await _client.GetSchemaBySubjectAndIdAsync("subject", id);
        registeredSchema.ShouldNotBeNull();
        registeredSchema.SchemaString.ShouldBe(schema);
    }

    [Fact]
    public async Task RegisterSchemaAsync_ShouldReturnMatchingExistingSchema()
    {
        string schema =
            "{\"$schema\":\"http://json-schema.org/draft-04/schema#\",\"additionalProperties\":false," +
            "\"properties\":{\"ContentEventOne\":{\"type\":[\"null\",\"string\"]}},\"title\":\"TestEventOne\",\"type\":\"object\"}";
        int id1 = await _client.RegisterSchemaAsync("subject", new Schema(schema, SchemaType.Json));

        int id2 = await _client.RegisterSchemaAsync("subject", new Schema(schema, SchemaType.Json));

        id2.ShouldBe(id1);
    }

    [Fact]
    public async Task RegisterSchemaAsync_ShouldRegisterNewSchemaWhenNotMatching()
    {
        string schema1 =
            "{\"$schema\":\"http://json-schema.org/draft-04/schema#\",\"additionalProperties\":false," +
            "\"properties\":{\"ContentEventOne\":{\"type\":[\"null\",\"string\"]}},\"title\":\"TestEventOne\",\"type\":\"object\"}";
        string schema2 =
            "{\"$schema\":\"http://json-schema.org/draft-04/schema#\",\"additionalProperties\":false," +
            "\"properties\":{\"ContentEventOne\":{\"type\":[\"null\",\"int\"]}},\"title\":\"TestEventOne\",\"type\":\"object\"}";
        int id1 = await _client.RegisterSchemaAsync("subject", new Schema(schema1, SchemaType.Json));

        int id2 = await _client.RegisterSchemaAsync("subject", new Schema(schema2, SchemaType.Json));

        id2.ShouldNotBe(id1);
    }

    [Fact]
    public async Task GetSchemaIdAsync_ShouldReturnAvroSchemaId_WhenPassingSchemaAsString()
    {
        string schema =
            "{\"type\":\"record\",\"name\":\"AvroMessage\",\"namespace\":\"Silverback.Tests.Integration.E2E.TestTypes.Messages\"," +
            "\"fields\":[{\"name\":\"number\",\"type\":\"string\"}]}";
        int id = await _client.RegisterSchemaAsync("subject", schema);

        int returnedId = await _client.GetSchemaIdAsync("subject", schema);

        returnedId.ShouldBe(id);
    }

    [Fact]
    public async Task GetSchemaIdAsync_ShouldReturnAvroSchemaId()
    {
        string schema =
            "{\"type\":\"record\",\"name\":\"AvroMessage\",\"namespace\":\"Silverback.Tests.Integration.E2E.TestTypes.Messages\"," +
            "\"fields\":[{\"name\":\"number\",\"type\":\"string\"}]}";
        int id = await _client.RegisterSchemaAsync("subject", new Schema(schema, SchemaType.Avro));

        int returnedId = await _client.GetSchemaIdAsync("subject", new Schema(schema, SchemaType.Avro));

        returnedId.ShouldBe(id);
    }

    [Fact]
    public async Task GetSchemaIdAsync_ShouldReturnJsonSchemaId()
    {
        string schema =
            "{\"$schema\":\"http://json-schema.org/draft-04/schema#\",\"additionalProperties\":false," +
            "\"properties\":{\"ContentEventOne\":{\"type\":[\"null\",\"string\"]}},\"title\":\"TestEventOne\",\"type\":\"object\"}";
        int id = await _client.RegisterSchemaAsync("subject", new Schema(schema, SchemaType.Json));

        int returnedId = await _client.GetSchemaIdAsync("subject", new Schema(schema, SchemaType.Json));

        returnedId.ShouldBe(id);
    }

    [Fact]
    public async Task GetSchemaIdAsync_ShouldReturnProtobufSchemaId_WhenPassingDescriptor()
    {
        string schema =
            """
            syntax = "proto3";

            package Silverback.Tests.Integration.E2E.TestTypes.Messages;

            message ProtobufMessage {
              string number = 1;
            }
            """;
        string descriptor = "CghteS5wcm90bxIzU2lsdmVyYmFjay5UZXN0cy5JbnRlZ3JhdGlvbi5FMkUuVGVzdFR5cGVzLk1lc3NhZ2VzIiEKD1Byb3RvYnVmTWVzc2FnZRIOCgZudW1iZXIYASABKAliBnByb3RvMw==";
        int id = await _client.RegisterSchemaAsync("subject", new Schema(schema, SchemaType.Protobuf));

        int returnedId = await _client.GetSchemaIdAsync("subject", new Schema(descriptor, SchemaType.Protobuf));

        returnedId.ShouldBe(id);
    }

    [Fact]
    public async Task GetSchemaBySubjectAndIdAsync_ShouldReturnCorrectAvroSchema()
    {
        string schema1 =
            "{\"type\":\"record\",\"name\":\"AvroMessage\",\"namespace\":\"Silverback.Tests.Integration.E2E.TestTypes.Messages\"," +
            "\"fields\":[{\"name\":\"number\",\"type\":\"string\"}]}";
        string schema2 =
            "{\"type\":\"record\",\"name\":\"AvroMessage2\",\"namespace\":\"Silverback.Tests.Integration.E2E.TestTypes.Messages\"," +
            "\"fields\":[{\"name\":\"number\",\"type\":\"string\"}]}";
        int id1 = await _client.RegisterSchemaAsync("subject", new Schema(schema1, SchemaType.Avro));
        int id2 = await _client.RegisterSchemaAsync("subject", new Schema(schema2, SchemaType.Avro));

        Schema registeredSchema1 = await _client.GetSchemaBySubjectAndIdAsync("subject", id1);
        Schema registeredSchema2 = await _client.GetSchemaBySubjectAndIdAsync("subject", id2);

        registeredSchema1.ShouldNotBeNull();
        registeredSchema1.SchemaString.ShouldBe(schema1);
        registeredSchema2.ShouldNotBeNull();
        registeredSchema2.SchemaString.ShouldBe(schema2);
    }

    [Fact]
    public async Task GetSchemaBySubjectAndIdAsync_ShouldReturnCorrectJsonSchema()
    {
        string schema1 =
            "{\"$schema\":\"http://json-schema.org/draft-04/schema#\",\"additionalProperties\":false," +
            "\"properties\":{\"ContentEventOne\":{\"type\":[\"null\",\"string\"]}},\"title\":\"TestEventOne\",\"type\":\"object\"}";
        string schema2 =
            "{\"$schema\":\"http://json-schema.org/draft-04/schema#\",\"additionalProperties\":false," +
            "\"properties\":{\"ContentEventTwo\":{\"type\":[\"null\",\"string\"]}},\"title\":\"TestEventTwo\",\"type\":\"object\"}";
        int id1 = await _client.RegisterSchemaAsync("subject", new Schema(schema1, SchemaType.Json));
        int id2 = await _client.RegisterSchemaAsync("subject2", new Schema(schema2, SchemaType.Json));

        Schema registeredSchema1 = await _client.GetSchemaBySubjectAndIdAsync("subject", id1);
        Schema registeredSchema2 = await _client.GetSchemaBySubjectAndIdAsync("subject2", id2);

        registeredSchema1.ShouldNotBeNull();
        registeredSchema1.SchemaString.ShouldBe(schema1);
        registeredSchema2.ShouldNotBeNull();
        registeredSchema2.SchemaString.ShouldBe(schema2);
    }

    [Fact]
    public async Task GetSchemaBySubjectAndIdAsync_ShouldReturnCorrectProtobufSchema()
    {
        string schema1 =
            """
            syntax = "proto3";

            package Silverback.Tests.Integration.E2E.TestTypes.Messages;

            message ProtobufMessage {
              string number = 1;
            }
            """;
        string schema2 =
            """
            syntax = "proto3";

            package Silverback.Tests.Integration.E2E.TestTypes.Messages;

            message ProtobufMessage {
              string number = 1;
              int number2 = 2;
            }
            """;
        int id1 = await _client.RegisterSchemaAsync("subject", new Schema(schema1, SchemaType.Json));
        int id2 = await _client.RegisterSchemaAsync("subject2", new Schema(schema2, SchemaType.Json));

        Schema registeredSchema1 = await _client.GetSchemaBySubjectAndIdAsync("subject", id1);
        Schema registeredSchema2 = await _client.GetSchemaBySubjectAndIdAsync("subject2", id2);

        registeredSchema1.ShouldNotBeNull();
        registeredSchema1.SchemaString.ShouldBe(schema1);
        registeredSchema2.ShouldNotBeNull();
        registeredSchema2.SchemaString.ShouldBe(schema2);
    }

    [Fact]
    public async Task GetLatestSchemaAsync_ShouldReturnCorrectAvroSchema()
    {
        string schema1 =
            "{\"type\":\"record\",\"name\":\"AvroMessage\",\"namespace\":\"Silverback.Tests.Integration.E2E.TestTypes.Messages\"," +
            "\"fields\":[{\"name\":\"number\",\"type\":\"string\"}]}";
        string schema2 =
            "{\"type\":\"record\",\"name\":\"AvroMessage2\",\"namespace\":\"Silverback.Tests.Integration.E2E.TestTypes.Messages\"," +
            "\"fields\":[{\"name\":\"number\",\"type\":\"string\"}]}";
        await _client.RegisterSchemaAsync("subject", new Schema(schema1, SchemaType.Avro));
        await _client.RegisterSchemaAsync("subject", new Schema(schema2, SchemaType.Avro));

        Schema registeredSchema = await _client.GetLatestSchemaAsync("subject");

        registeredSchema.ShouldNotBeNull();
        registeredSchema.SchemaString.ShouldBe(schema2);
    }

    [Fact]
    public async Task GetLatestSchemaAsync_ShouldReturnCorrectJsonSchema()
    {
        string schema1 =
            "{\"$schema\":\"http://json-schema.org/draft-04/schema#\",\"additionalProperties\":false," +
            "\"properties\":{\"ContentEventOne\":{\"type\":[\"null\",\"string\"]}},\"title\":\"TestEventOne\",\"type\":\"object\"}";
        string schema2 =
            "{\"$schema\":\"http://json-schema.org/draft-04/schema#\",\"additionalProperties\":false," +
            "\"properties\":{\"ContentEventTwo\":{\"type\":[\"null\",\"string\"]}},\"title\":\"TestEventTwo\",\"type\":\"object\"}";
        await _client.RegisterSchemaAsync("subject", new Schema(schema1, SchemaType.Json));
        await _client.RegisterSchemaAsync("subject2", new Schema(schema2, SchemaType.Json));

        Schema registeredSchema = await _client.GetLatestSchemaAsync("subject2");

        registeredSchema.ShouldNotBeNull();
        registeredSchema.SchemaString.ShouldBe(schema2);
    }

    [Fact]
    public async Task GetLatestSchemaAsync_ShouldReturnCorrectProtobufSchema()
    {
        string schema1 =
            """
            syntax = "proto3";

            package Silverback.Tests.Integration.E2E.TestTypes.Messages;

            message ProtobufMessage {
              string number = 1;
            }
            """;
        string schema2 =
            """
            syntax = "proto3";

            package Silverback.Tests.Integration.E2E.TestTypes.Messages;

            message ProtobufMessage {
              string number = 1;
              int number2 = 2;
            }
            """;
        await _client.RegisterSchemaAsync("subject", new Schema(schema1, SchemaType.Json));
        await _client.RegisterSchemaAsync("subject2", new Schema(schema2, SchemaType.Json));

        Schema registeredSchema = await _client.GetLatestSchemaAsync("subject2");

        registeredSchema.ShouldNotBeNull();
        registeredSchema.SchemaString.ShouldBe(schema2);
    }

    [Fact]
    public async Task GetLatestSchemaAsync_ShouldThrow_WhenSubjectNotFound()
    {
        await _client.RegisterSchemaAsync("subject", new Schema(AvroSchema, SchemaType.Avro));

        SchemaRegistryException exception = await Should.ThrowAsync<SchemaRegistryException>(() => _client.GetLatestSchemaAsync("other-subject"));

        exception.Status.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task RegisterSchemaWithResponseAsync_ShouldReturnRegisteredSchema()
    {
        RegisteredSchema registeredSchema1 = await _client.RegisterSchemaWithResponseAsync("subject", new Schema(AvroSchema, SchemaType.Avro));
        RegisteredSchema registeredSchema2 = await _client.RegisterSchemaWithResponseAsync("subject", new Schema(OtherAvroSchema, SchemaType.Avro));

        registeredSchema1.Subject.ShouldBe("subject");
        registeredSchema1.Version.ShouldBe(1);
        registeredSchema1.SchemaString.ShouldBe(AvroSchema);
        registeredSchema1.SchemaType.ShouldBe(SchemaType.Avro);
        registeredSchema2.Subject.ShouldBe("subject");
        registeredSchema2.Version.ShouldBe(2);
        registeredSchema2.Id.ShouldNotBe(registeredSchema1.Id);
        registeredSchema2.SchemaString.ShouldBe(OtherAvroSchema);
    }

    [Fact]
    public async Task RegisterSchemaWithResponseAsync_ShouldReturnMatchingExistingSchema()
    {
        RegisteredSchema registeredSchema1 = await _client.RegisterSchemaWithResponseAsync("subject", new Schema(AvroSchema, SchemaType.Avro));

        RegisteredSchema registeredSchema2 = await _client.RegisterSchemaWithResponseAsync("subject", new Schema(AvroSchema, SchemaType.Avro));

        registeredSchema2.ShouldBeSameAs(registeredSchema1);
    }

    [Fact]
    public async Task RegisterSchemaAsync_ShouldStoreNormalizedSchema_WhenNormalizeIsTrue()
    {
        int id = await _client.RegisterSchemaAsync("subject", new Schema(UnsortedJsonSchema, SchemaType.Json), normalize: true);

        Schema registeredSchema = await _client.GetSchemaBySubjectAndIdAsync("subject", id);
        registeredSchema.SchemaString.ShouldBe(SortedJsonSchema);
    }

    [Fact]
    public async Task RegisterSchemaAsync_ShouldReturnMatchingExistingSchema_WhenNormalizedSchemasMatch()
    {
        int id1 = await _client.RegisterSchemaAsync("subject", new Schema(SortedJsonSchema, SchemaType.Json));

        int id2 = await _client.RegisterSchemaAsync("subject", new Schema(UnsortedJsonSchema, SchemaType.Json), normalize: true);

        id2.ShouldBe(id1);
    }

    [Fact]
    public async Task RegisterSchemaAsync_ShouldRegisterNewSchema_WhenNotNormalizedSchemaDiffers()
    {
        int id1 = await _client.RegisterSchemaAsync("subject", new Schema(SortedJsonSchema, SchemaType.Json));

        int id2 = await _client.RegisterSchemaAsync("subject", new Schema(UnsortedJsonSchema, SchemaType.Json));

        id2.ShouldNotBe(id1);
    }

    [Fact]
    public async Task RegisterSchemaAsync_ShouldRegisterNewSchema_WhenSchemaTypeDiffers()
    {
        int id1 = await _client.RegisterSchemaAsync("subject", new Schema(SortedJsonSchema, SchemaType.Json));

        int id2 = await _client.RegisterSchemaAsync("subject", new Schema(SortedJsonSchema, SchemaType.Avro));

        id2.ShouldNotBe(id1);
    }

    [Fact]
    public async Task GetSchemaIdAsync_ShouldReturnSchemaId_WhenNormalizedSchemasMatch()
    {
        int id = await _client.RegisterSchemaAsync("subject", new Schema(SortedJsonSchema, SchemaType.Json));

        int returnedId = await _client.GetSchemaIdAsync("subject", new Schema(UnsortedJsonSchema, SchemaType.Json), normalize: true);

        returnedId.ShouldBe(id);
    }

    [Fact]
    public async Task GetSchemaIdAsync_ShouldThrow_WhenNotNormalizedSchemaDiffers()
    {
        await _client.RegisterSchemaAsync("subject", new Schema(SortedJsonSchema, SchemaType.Json));

        SchemaRegistryException exception = await Should.ThrowAsync<SchemaRegistryException>(() =>
            _client.GetSchemaIdAsync("subject", new Schema(UnsortedJsonSchema, SchemaType.Json)));

        exception.Status.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task GetSchemaIdAsync_ShouldThrow_WhenSubjectNotFound()
    {
        await _client.RegisterSchemaAsync("subject", AvroSchema);

        SchemaRegistryException exception = await Should.ThrowAsync<SchemaRegistryException>(() => _client.GetSchemaIdAsync("other-subject", AvroSchema));

        exception.Status.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task GetSchemaIdAsync_ShouldThrow_WhenSchemaTypeDiffers()
    {
        await _client.RegisterSchemaAsync("subject", new Schema(SortedJsonSchema, SchemaType.Json));

        SchemaRegistryException exception = await Should.ThrowAsync<SchemaRegistryException>(() =>
            _client.GetSchemaIdAsync("subject", new Schema(SortedJsonSchema, SchemaType.Avro)));

        exception.Status.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task LookupSchemaAsync_ShouldReturnMatchingSchema()
    {
        RegisteredSchema registeredSchema = await _client.RegisterSchemaWithResponseAsync("subject", new Schema(SortedJsonSchema, SchemaType.Json));
        await _client.RegisterSchemaAsync("subject", new Schema(AvroSchema, SchemaType.Avro));

        RegisteredSchema foundSchema = await _client.LookupSchemaAsync("subject", new Schema(UnsortedJsonSchema, SchemaType.Json), true, true);

        foundSchema.ShouldBeSameAs(registeredSchema);
    }

    [Fact]
    public async Task LookupSchemaAsync_ShouldThrow_WhenNoMatchingSchema()
    {
        await _client.RegisterSchemaAsync("subject", new Schema(AvroSchema, SchemaType.Avro));

        SchemaRegistryException exception = await Should.ThrowAsync<SchemaRegistryException>(() =>
            _client.LookupSchemaAsync("subject", new Schema(OtherAvroSchema, SchemaType.Avro), true));

        exception.Status.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ClearCaches_ShouldKeepRegisteredSchemas()
    {
        int id = await _client.RegisterSchemaAsync("subject", AvroSchema);

        _client.ClearCaches();

        int returnedId = await _client.GetSchemaIdAsync("subject", AvroSchema);
        returnedId.ShouldBe(id);
    }

    [Fact]
    public async Task Dispose_ShouldKeepClientUsable()
    {
        int id = await _client.RegisterSchemaAsync("subject", AvroSchema);

        _client.Dispose();

        int returnedId = await _client.GetSchemaIdAsync("subject", AvroSchema);
        returnedId.ShouldBe(id);
    }

    [Fact]
    public void MaxCachedSchemas_ShouldReturnFixedValue() => _client.MaxCachedSchemas.ShouldBe(42);

    [Fact]
    public void ConstructSubjectName_ShouldAppendKeyOrValueSuffixToTopic()
    {
        _client.ConstructKeySubjectName("topic1").ShouldBe("topic1-key");
        _client.ConstructValueSubjectName("topic1", "Record").ShouldBe("topic1-value");
    }

    [Fact]
    public async Task NotSupportedMembers_ShouldThrow()
    {
        await Should.ThrowAsync<NotSupportedException>(() => _client.GetSchemaAsync(1));
        await Should.ThrowAsync<NotSupportedException>(() => _client.GetSchemaAsync("subject", 1));
        await Should.ThrowAsync<NotSupportedException>(() => _client.GetSchemaByGuidAsync("guid"));
        await Should.ThrowAsync<NotSupportedException>(() => _client.GetRegisteredSchemaAsync("subject", 1));
        await Should.ThrowAsync<NotSupportedException>(() => _client.GetLatestWithMetadataAsync("subject", new Dictionary<string, string>(), true));
        await Should.ThrowAsync<NotSupportedException>(_client.GetAllSubjectsAsync);
        await Should.ThrowAsync<NotSupportedException>(() => _client.GetSubjectVersionsAsync("subject"));
        await Should.ThrowAsync<NotSupportedException>(() => _client.IsCompatibleAsync("subject", AvroSchema));
        await Should.ThrowAsync<NotSupportedException>(() => _client.IsCompatibleAsync("subject", new Schema(AvroSchema, SchemaType.Avro)));
        await Should.ThrowAsync<NotSupportedException>(() => _client.GetCompatibilityAsync());
        await Should.ThrowAsync<NotSupportedException>(() => _client.UpdateCompatibilityAsync(Compatibility.Full));
        Should.Throw<NotSupportedException>(_client.ClearLatestCaches);
    }

    [Fact]
    public async Task CreateAssociationAsync_ShouldStoreAssociations()
    {
        await _client.CreateAssociationAsync(
            CreateAssociationRequest(
                "topic1",
                "topic1-id",
                CreateAssociationInfo("topic1-key-subject", "key"),
                CreateAssociationInfo("topic1-value-subject", "value", frozen: true)));

        List<Association> associations = await GetAssociationsAsync("topic1");

        associations.Count.ShouldBe(2);
        associations[0].Subject.ShouldBe("topic1-key-subject");
        associations[0].ResourceName.ShouldBe("topic1");
        associations[0].ResourceNamespace.ShouldBe("cluster1");
        associations[0].ResourceId.ShouldBe("topic1-id");
        associations[0].ResourceType.ShouldBe("topic");
        associations[0].AssociationType.ShouldBe("key");
        associations[0].Lifecycle.ShouldBe("STRONG");
        associations[0].Frozen.ShouldBeFalse();
        associations[0].Guid.ShouldNotBeNullOrEmpty();
        associations[1].Subject.ShouldBe("topic1-value-subject");
        associations[1].AssociationType.ShouldBe("value");
        associations[1].Frozen.ShouldBeTrue();
        associations[1].Guid.ShouldNotBe(associations[0].Guid);
    }

    [Fact]
    public async Task CreateAssociationAsync_ShouldReturnCreatedAssociations()
    {
        AssociationResponse response = await _client.CreateAssociationAsync(
            CreateAssociationRequest(
                "topic1",
                "topic1-id",
                CreateAssociationInfo("topic1-key-subject", "key"),
                CreateAssociationInfo("topic1-value-subject", "value", "WEAK")));

        response.ResourceName.ShouldBe("topic1");
        response.ResourceNamespace.ShouldBe("cluster1");
        response.ResourceType.ShouldBe("topic");
        response.Associations.Count.ShouldBe(2);
        response.Associations[0].AssociationType.ShouldBe("key");
        response.Associations[0].Lifecycle.ShouldBe("STRONG");
        response.Associations[1].AssociationType.ShouldBe("value");
        response.Associations[1].Lifecycle.ShouldBe("WEAK");
    }

    [Fact]
    public async Task CreateAssociationAsync_ShouldStoreNothing_WhenRequestContainsNoAssociations()
    {
        AssociationResponse response = await _client.CreateAssociationAsync(CreateAssociationRequest("topic1", "topic1-id"));

        response.ResourceName.ShouldBe("topic1");
        response.Associations.ShouldBeEmpty();
        List<Association> associations = await GetAssociationsAsync("topic1");
        associations.ShouldBeEmpty();
    }

    [Fact]
    public async Task CreateAssociationAsync_ShouldNotDuplicateIdenticalAssociation()
    {
        await _client.CreateAssociationAsync(CreateAssociationRequest("topic1", "topic1-id", CreateAssociationInfo("subject1", "value")));

        await _client.CreateAssociationAsync(CreateAssociationRequest("topic1", "topic1-id", CreateAssociationInfo("subject1", "value")));

        List<Association> associations = await GetAssociationsAsync("topic1");
        associations.Count.ShouldBe(1);
        associations[0].Subject.ShouldBe("subject1");
        associations[0].ResourceName.ShouldBe("topic1");
    }

    [Fact]
    public async Task CreateAssociationAsync_ShouldAddAssociation_WhenSubjectDiffers()
    {
        await _client.CreateAssociationAsync(CreateAssociationRequest("topic1", "topic1-id", CreateAssociationInfo("subject1", "value")));

        await _client.CreateAssociationAsync(CreateAssociationRequest("topic1", "topic1-id", CreateAssociationInfo("subject2", "value")));

        List<Association> associations = await GetAssociationsAsync("topic1");
        associations.Select(association => association.Subject).ShouldBe(["subject1", "subject2"]);
    }

    [Fact]
    public async Task GetAssociationsByResourceNameAsync_ShouldReturnOnlyMatchingResource()
    {
        await _client.CreateAssociationAsync(CreateAssociationRequest("topic1", "topic1-id", CreateAssociationInfo("subject1", "value")));
        await _client.CreateAssociationAsync(CreateAssociationRequest("topic2", "topic2-id", CreateAssociationInfo("subject2", "value")));
        await _client.CreateAssociationAsync(
            new AssociationCreateOrUpdateRequest
            {
                ResourceName = "topic1",
                ResourceNamespace = "cluster2",
                ResourceId = "topic1-cluster2-id",
                ResourceType = "topic",
                Associations = [CreateAssociationInfo("subject3", "value")]
            });
        await _client.CreateAssociationAsync(
            new AssociationCreateOrUpdateRequest
            {
                ResourceName = "topic1",
                ResourceNamespace = "cluster1",
                ResourceId = "topic1-other-id",
                ResourceType = "other",
                Associations = [CreateAssociationInfo("subject4", "value")]
            });
        await _client.CreateAssociationAsync(CreateAssociationRequest("topic1", "topic1-id", CreateAssociationInfo("subject5", "value", "WEAK")));

        List<Association> associations = await GetAssociationsAsync("topic1");

        associations.ShouldHaveSingleItem().Subject.ShouldBe("subject1");
    }

    [Fact]
    public async Task GetAssociationsByResourceNameAsync_ShouldFilterByAssociationType()
    {
        await _client.CreateAssociationAsync(
            CreateAssociationRequest(
                "topic1",
                "topic1-id",
                CreateAssociationInfo("subject1", "key"),
                CreateAssociationInfo("subject2", "value")));

        List<Association> associations = await _client.GetAssociationsByResourceNameAsync("topic1", "cluster1", "topic", ["value"], "STRONG", 0, -1);

        associations.ShouldHaveSingleItem().Subject.ShouldBe("subject2");
    }

    [Fact]
    public async Task GetAssociationsByResourceNameAsync_ShouldNotFilter_WhenOptionalFiltersAreNull()
    {
        await _client.CreateAssociationAsync(
            CreateAssociationRequest(
                "topic1",
                "topic1-id",
                CreateAssociationInfo("subject1", "key"),
                CreateAssociationInfo("subject2", "value", "WEAK")));
        await _client.CreateAssociationAsync(
            new AssociationCreateOrUpdateRequest
            {
                ResourceName = "topic1",
                ResourceNamespace = "cluster1",
                ResourceId = "topic1-other-id",
                ResourceType = "other",
                Associations = [CreateAssociationInfo("subject3", "value")]
            });

        List<Association> associations = await _client.GetAssociationsByResourceNameAsync("topic1", "cluster1", null, null, null, 0, -1);

        associations.Select(association => association.Subject).ShouldBe(["subject1", "subject2", "subject3"]);
    }

    [Fact]
    public async Task GetAssociationsByResourceNameAsync_ShouldMatchAnyNamespace_WhenNamespaceIsWildcard()
    {
        await _client.CreateAssociationAsync(CreateAssociationRequest("topic1", "topic1-id", CreateAssociationInfo("subject1", "value")));
        await _client.CreateAssociationAsync(
            new AssociationCreateOrUpdateRequest
            {
                ResourceName = "topic1",
                ResourceNamespace = "cluster2",
                ResourceId = "topic1-cluster2-id",
                ResourceType = "topic",
                Associations = [CreateAssociationInfo("subject2", "value")]
            });
        await _client.CreateAssociationAsync(CreateAssociationRequest("topic2", "topic2-id", CreateAssociationInfo("subject3", "value")));

        List<Association> associations = await _client.GetAssociationsByResourceNameAsync("topic1", "-", "topic", [], "STRONG", 0, -1);

        associations.Select(association => association.Subject).ShouldBe(["subject1", "subject2"]);
    }

    [Theory]
    [InlineData("STRONG")]
    [InlineData("WEAK")]
    [InlineData(null)]
    public async Task GetAssociationsByResourceNameAsync_ShouldResolveAssociatedSubjectName(string? lifecycle)
    {
        await _client.CreateAssociationAsync(
            CreateAssociationRequest(
                "topic1",
                "topic1-id",
                CreateAssociationInfo("custom-subject", "value", lifecycle)));
        AssociatedNameStrategy strategy = new(_client, []);

        string? subject = await strategy.GetSubjectNameAsync(new SerializationContext(MessageComponentType.Value, "topic1"), "MyRecord");

        subject.ShouldBe("custom-subject");
    }

    [Theory]
    [InlineData(0, -1, new[] { "subject1", "subject2", "subject3" })]
    [InlineData(0, 0, new[] { "subject1", "subject2", "subject3" })]
    [InlineData(1, -1, new[] { "subject2", "subject3" })]
    [InlineData(0, 2, new[] { "subject1", "subject2" })]
    [InlineData(1, 1, new[] { "subject2" })]
    [InlineData(3, -1, new string[0])]
    public async Task GetAssociationsByResourceNameAsync_ShouldApplyOffsetAndLimit(int offset, int limit, string[] expectedSubjects)
    {
        await _client.CreateAssociationAsync(
            CreateAssociationRequest(
                "topic1",
                "topic1-id",
                CreateAssociationInfo("subject1", "value"),
                CreateAssociationInfo("subject2", "value"),
                CreateAssociationInfo("subject3", "value")));

        List<Association> associations = await _client.GetAssociationsByResourceNameAsync(
            "topic1",
            "cluster1",
            "topic",
            [],
            "STRONG",
            offset,
            limit);

        associations.Select(association => association.Subject).ShouldBe(expectedSubjects);
    }

    [Fact]
    public async Task DeleteAssociationsAsync_ShouldDeleteAllAssociationsOfResource_WhenNoTypeSpecified()
    {
        await _client.CreateAssociationAsync(
            CreateAssociationRequest(
                "topic1",
                "topic1-id",
                CreateAssociationInfo("subject1", "key"),
                CreateAssociationInfo("subject2", "value")));
        await _client.CreateAssociationAsync(CreateAssociationRequest("topic2", "topic2-id", CreateAssociationInfo("subject3", "value")));

        await _client.DeleteAssociationsAsync("topic1-id", "topic", [], false);

        (await GetAssociationsAsync("topic1")).ShouldBeEmpty();
        (await GetAssociationsAsync("topic2")).ShouldHaveSingleItem().Subject.ShouldBe("subject3");
    }

    [Fact]
    public async Task DeleteAssociationsAsync_ShouldDeleteOnlySpecifiedTypes()
    {
        await _client.CreateAssociationAsync(
            CreateAssociationRequest(
                "topic1",
                "topic1-id",
                CreateAssociationInfo("subject1", "key"),
                CreateAssociationInfo("subject2", "value")));

        await _client.DeleteAssociationsAsync("topic1-id", "topic", ["key"], false);

        (await GetAssociationsAsync("topic1")).ShouldHaveSingleItem().Subject.ShouldBe("subject2");
    }

    [Fact]
    public async Task DeleteAssociationsAsync_ShouldDeleteAllAssociationsOfResource_WhenOptionalFiltersAreNull()
    {
        await _client.CreateAssociationAsync(
            CreateAssociationRequest(
                "topic1",
                "topic1-id",
                CreateAssociationInfo("subject1", "key"),
                CreateAssociationInfo("subject2", "value")));
        await _client.CreateAssociationAsync(CreateAssociationRequest("topic2", "topic2-id", CreateAssociationInfo("subject3", "value")));

        await _client.DeleteAssociationsAsync("topic1-id", null, null, false);

        (await GetAssociationsAsync("topic1")).ShouldBeEmpty();
        (await GetAssociationsAsync("topic2")).ShouldHaveSingleItem().Subject.ShouldBe("subject3");
    }

    [Fact]
    public async Task DeleteAssociationsAsync_ShouldNotDeleteAssociationsOfOtherResourceType()
    {
        await _client.CreateAssociationAsync(CreateAssociationRequest("topic1", "topic1-id", CreateAssociationInfo("subject1", "value")));

        await _client.DeleteAssociationsAsync("topic1-id", "other", [], false);

        (await GetAssociationsAsync("topic1")).ShouldHaveSingleItem().Subject.ShouldBe("subject1");
    }

    private static AssociationCreateOrUpdateRequest CreateAssociationRequest(
        string resourceName,
        string resourceId,
        params AssociationCreateOrUpdateInfo[] associations) =>
        new()
        {
            ResourceName = resourceName,
            ResourceNamespace = "cluster1",
            ResourceId = resourceId,
            ResourceType = "topic",
            Associations = [.. associations]
        };

    private static AssociationCreateOrUpdateInfo CreateAssociationInfo(
        string subject,
        string associationType,
        string? lifecycle = "STRONG",
        bool? frozen = null) =>
        new()
        {
            Subject = subject,
            AssociationType = associationType,
            Lifecycle = lifecycle,
            Frozen = frozen
        };

    private Task<List<Association>> GetAssociationsAsync(string resourceName) =>
        _client.GetAssociationsByResourceNameAsync(resourceName, "cluster1", "topic", [], "STRONG", 0, -1);
}
