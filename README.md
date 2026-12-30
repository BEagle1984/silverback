# Silverback

**Simplicity at its core. Flexibility at its peak. Effortless messaging for .NET.**

Silverback is a message bus and broker integration library to build event-driven architectures with first-class support for **Apache Kafka**
and **MQTT**.

[![NuGet version](https://img.shields.io/nuget/v/Silverback.Core?label=NuGet&color=2f6fb3)](https://www.nuget.org/packages/Silverback.Core)
[![NuGet downloads](https://img.shields.io/nuget/dt/Silverback.Core?label=downloads&color=2f6fb3)](https://www.nuget.org/packages/Silverback.Core)
[![License: MIT](https://img.shields.io/github/license/BEagle1984/silverback?color=2f6fb3)](https://github.com/BEagle1984/silverback/blob/main/LICENSE)

Documentation, guides, and samples are available at **https://silverback-messaging.net**.

## Produce and Consume in a Few Lines

Configure the broker connection, the producer and consumer endpoints, and a subscriber. Silverback takes care of serialization, headers,
error handling and delivery.

```csharp
services.AddSilverback()
    .WithConnectionToMessageBroker(options => options.AddKafka())
    .AddKafkaClients(clients => clients
        .WithBootstrapServers("PLAINTEXT://localhost:9092")
        .AddProducer(producer => producer
            .Produce<OrderCreated>(endpoint => endpoint
                .ProduceTo("orders")))
        .AddConsumer(consumer => consumer
            .WithGroupId("billing")
            .Consume<OrderCreated>(endpoint => endpoint
                .ConsumeFrom("orders")
                .OnError(policy => policy.Retry(3).ThenSkip()))))
    .AddSingletonSubscriber<OrderCreatedHandler>();
```

```csharp
// Publish: the message is routed to the "orders" topic
await publisher.PublishAsync(new OrderCreated(orderId));

// Consume: the subscriber is invoked for each consumed message
public class OrderCreatedHandler
{
    public Task HandleAsync(OrderCreated message) => ...;
}
```

Follow the [Quickstart](https://silverback-messaging.net/guides/quickstart.html) for a complete, runnable walkthrough.

## Why Silverback

- **Kafka-first, not Kafka-only** – a consistent, fluent API for Kafka and MQTT that still surfaces partitions, keys, tombstones and
  transactions.
- **Reliable by design** – transactional outbox, error policies (retry, skip, move) and storage-backed offsets and locks.
- **Built for throughput** – partition-based parallelism, batch processing, streaming and chunking of large payloads.
- **Cross-cutting features** – serialization, Schema Registry (JSON, Avro, Protobuf), headers, validation and end-to-end encryption.
- **Observable** – structured logging, distributed tracing via `System.Diagnostics` and health checks.
- **Testable** – in-memory Kafka and MQTT brokers and testing helpers for fast and reliable end-to-end tests.

## Packages

Silverback is modular – reference only what you need.

Core:

- **[Silverback.Core](https://www.nuget.org/packages/Silverback.Core/)** – message bus and core messaging components.
- **[Silverback.Core.Model](https://www.nuget.org/packages/Silverback.Core.Model/)** – message semantics for event-driven/CQRS scenarios.

Broker integration:

- **[Silverback.Integration.Kafka](https://www.nuget.org/packages/Silverback.Integration.Kafka/)** – Kafka support.
- **[Silverback.Integration.MQTT](https://www.nuget.org/packages/Silverback.Integration.MQTT/)** – MQTT support.

Optional features:

- **[Silverback.Core.Rx](https://www.nuget.org/packages/Silverback.Core.Rx/)** – Rx.NET integration.
- **[Silverback.Integration.Newtonsoft](https://www.nuget.org/packages/Silverback.Integration.Newtonsoft/)** – Newtonsoft.Json
  serialization.
- **[Silverback.Integration.Kafka.SchemaRegistry](https://www.nuget.org/packages/Silverback.Integration.Kafka.SchemaRegistry/)** – Confluent
  Schema Registry integration (Avro, Protobuf and JSON).
- **[Silverback.Integration.HealthChecks](https://www.nuget.org/packages/Silverback.Integration.HealthChecks/)** – health checks for the
  consumers and the outbox.

Storage (for outbox, client-side offsets, distributed locks):

- **[Silverback.Storage.PostgreSql](https://www.nuget.org/packages/Silverback.Storage.PostgreSql/)**
- **[Silverback.Storage.Sqlite](https://www.nuget.org/packages/Silverback.Storage.Sqlite/)**
- **[Silverback.Storage.EntityFramework](https://www.nuget.org/packages/Silverback.Storage.EntityFramework/)**
- **[Silverback.Storage.Memory](https://www.nuget.org/packages/Silverback.Storage.Memory/)**

Testing:

- **[Silverback.Integration.Testing](https://www.nuget.org/packages/Silverback.Integration.Testing/)** – broker-independent testing helpers.
- **[Silverback.Integration.Kafka.Testing](https://www.nuget.org/packages/Silverback.Integration.Kafka.Testing/)** – in-memory Kafka broker.
- **[Silverback.Integration.MQTT.Testing](https://www.nuget.org/packages/Silverback.Integration.MQTT.Testing/)** – in-memory MQTT broker.

## Supported .NET Versions

Starting with v5, Silverback targets the **latest .NET LTS** (Long-Term Support) version only. It can run on newer compatible .NET versions
(including STS releases), but older frameworks are no longer targeted or supported.

## Documentation

- [Quickstart](https://silverback-messaging.net/guides/quickstart.html) – produce and consume via Kafka in five minutes.
- [Guides](https://silverback-messaging.net/guides/setup.html) – setup, message bus, producing, consuming and more.
- [Samples](https://silverback-messaging.net/samples/intro.html) – runnable Kafka and MQTT examples.
- [Migrating from v4](https://silverback-messaging.net/guides/migration-v5.html) – step-by-step upgrade guide to Silverback 5.
- [FAQ and Troubleshooting](https://silverback-messaging.net/guides/faq.html) – answers to the most common questions.
- [API Reference](https://silverback-messaging.net/api/Silverback.html) – the complete public API.

The v4 documentation is still available at [silverback-messaging.net/v4](https://silverback-messaging.net/v4/).

## AI Coding Agents

The [Silverback skill](https://silverback-messaging.net/guides/ai-agents.html) teaches GitHub Copilot, Codex, Claude Code and other AI coding
agents how to use Silverback. It is included in the Kafka and MQTT packages, and can also be installed from this repository:

```bash
gh skill install BEagle1984/silverback silverback --agent github-copilot
```

## Project Status

### Build Pipelines

[![Continuous Build Status](https://github.com/BEagle1984/silverback/actions/workflows/continuous.yml/badge.svg?branch=main)](https://github.com/BEagle1984/silverback/actions/workflows/continuous.yml?query=branch%3Amain)
[![Sonar Build Status](https://github.com/BEagle1984/silverback/actions/workflows/sonar.yml/badge.svg?branch=main)](https://github.com/BEagle1984/silverback/actions/workflows/sonar.yml?query=branch%3Amain)
[![Extended Integration Tests Status](https://github.com/BEagle1984/silverback/actions/workflows/extended-integration-tests.yml/badge.svg?branch=main)](https://github.com/BEagle1984/silverback/actions/workflows/extended-integration-tests.yml?query=branch%3Amain)

### Quality Metrics

[![Quality Gate Status](https://sonarcloud.io/api/project_badges/measure?project=silverback&metric=alert_status)](https://sonarcloud.io/dashboard?id=silverback)
[![Maintainability Rating](https://sonarcloud.io/api/project_badges/measure?project=silverback&metric=sqale_rating)](https://sonarcloud.io/dashboard?id=silverback)
[![Reliability Rating](https://sonarcloud.io/api/project_badges/measure?project=silverback&metric=reliability_rating)](https://sonarcloud.io/dashboard?id=silverback)
[![Security Rating](https://sonarcloud.io/api/project_badges/measure?project=silverback&metric=security_rating)](https://sonarcloud.io/dashboard?id=silverback)

[![Lines of Code](https://sonarcloud.io/api/project_badges/measure?project=silverback&metric=ncloc)](https://sonarcloud.io/dashboard?id=silverback)
[![Coverage](https://sonarcloud.io/api/project_badges/measure?project=silverback&metric=coverage)](https://sonarcloud.io/dashboard?id=silverback)
[![Duplicated Lines (%)](https://sonarcloud.io/api/project_badges/measure?project=silverback&metric=duplicated_lines_density)](https://sonarcloud.io/dashboard?id=silverback)

[![Bugs](https://sonarcloud.io/api/project_badges/measure?project=silverback&metric=bugs)](https://sonarcloud.io/dashboard?id=silverback)
[![Code Smells](https://sonarcloud.io/api/project_badges/measure?project=silverback&metric=code_smells)](https://sonarcloud.io/dashboard?id=silverback)
[![Vulnerabilities](https://sonarcloud.io/api/project_badges/measure?project=silverback&metric=vulnerabilities)](https://sonarcloud.io/dashboard?id=silverback)
[![Technical Debt](https://sonarcloud.io/api/project_badges/measure?project=silverback&metric=sqale_index)](https://sonarcloud.io/dashboard?id=silverback)

### Activity

[![GitHub bugs](https://img.shields.io/github/issues/beagle1984/silverback/bug?label=bugs)](https://github.com/BEagle1984/silverback/issues?q=is%3Aopen+is%3Aissue+label%3Abug)
[![GitHub issues](https://img.shields.io/github/issues/beagle1984/silverback)](https://github.com/BEagle1984/silverback/issues?q=is%3Aopen+is)
[![GitHub pull requests](https://img.shields.io/github/issues-pr/beagle1984/silverback)](https://github.com/BEagle1984/silverback/pulls)
[![GitHub last commit](https://img.shields.io/github/last-commit/beagle1984/silverback)](https://github.com/BEagle1984/silverback/commits)

## Repository Solutions and Tools

### Solutions

| Solution                                                                        | Contents                                                                                                                                            |
|---------------------------------------------------------------------------------|-----------------------------------------------------------------------------------------------------------------------------------------------------|
| [Silverback.slnx](Silverback.slnx)                                              | Library source projects, unit and E2E tests, and code/documentation generators                                                                      |
| [Silverback.Samples.slnx](samples/Silverback.Samples.slnx)                      | Runnable usage examples; see the [samples guide](samples/README.md)                                                                                 |
| [Silverback.Tests.Extended.slnx](tests/extended/Silverback.Tests.Extended.slnx) | Interactive testbench, real-broker integration and stress tests, general benchmarks and version comparisons, with references to the library sources |

### Testing and Development Tools

| Tool                                                                    | Purpose                                                                                             |
|-------------------------------------------------------------------------|-----------------------------------------------------------------------------------------------------|
| [Interactive testbench](tests/extended/README.md#interactive-testbench) | Windows WPF application for producing messages and managing Docker consumers                        |
| [Integration tests](tests/extended/README.md#integration-tests)         | xUnit tests against real Kafka and MQTT brokers, including stress workloads and diagnostic controls |
| [Benchmarks](tests/extended/README.md#benchmarks)                       | General performance benchmarks and current-versus-historical Silverback comparisons                 |
| [UpdateOlderVersions.ps1](tests/extended/UpdateOlderVersions.ps1)       | Scaffold another historical benchmark project                                                       |
| [coverage.ps1](coverage.ps1)                                            | Build and test the main solution with coverage, then generate and open an HTML report (`-UnitOnly`) |
| [docker-compose.yaml](docker-compose.yaml)                              | Local Kafka, Schema Registry, MQTT and PostgreSQL infrastructure, with administration UIs           |
| [nuget/pack.ps1](nuget/pack.ps1)                                        | Build local Silverback packages for package-based development and samples                           |
| [.NET tool manifest](.config/dotnet-tools.json)                         | Repository-local ReportGenerator installation used by the coverage script                           |

### Code and Documentation Generators

The generator applications are included in the main solution. The configuration proxy generators write to standard output, while the
documentation generators write Markdown files to the directory passed as argument and are run by `site/build.ps1`. Shared generator support
lives in [Silverback.Tools.Generators.Common](tools/Silverback.Tools.Generators.Common).

| Tool                                                                       | Purpose                                                                                         |
|----------------------------------------------------------------------------|-------------------------------------------------------------------------------------------------|
| [KafkaConfigProxies](tools/Silverback.Tools.Generators.KafkaConfigProxies) | Generate Kafka configuration wrappers and builders; also supports Schema Registry configuration |
| [MqttConfigProxies](tools/Silverback.Tools.Generators.MqttConfigProxies)   | Generate MQTT configuration wrappers and builders                                               |
| [Docs.Headers](tools/Silverback.Tools.Generators.Docs.Headers)             | Generate message-header reference tables                                                        |
| [Docs.LogEvents](tools/Silverback.Tools.Generators.Docs.LogEvents)         | Generate log-event reference tables                                                             |
| [Docs.Contributors](tools/Silverback.Tools.Generators.Docs.Contributors)   | Generate the contributors grid from the GitHub API                                              |
| [site/build.ps1](site/build.ps1)                                           | Build and serve the DocFX documentation locally; run from the site directory; supports -NoServe |

Build automation is defined in [the main workflow](.github/workflows/continuous.yml), [the Sonar workflow](.github/workflows/sonar.yml),
[the samples and extended tests build workflow](.github/workflows/other-projects.yml),
[the extended integration tests workflow](.github/workflows/extended-integration-tests.yml), started on `main` and on the next
major's line by [the nightly workflow](.github/workflows/nightly.yml), [the release workflow](.github/workflows/release.yml) and
[the documentation workflow](.github/workflows/docs.yml).

### Releasing

Each major version is a release line: `main`, or a `release/<major>.x` branch (e.g. `release/6.x` while the next major is
developed alongside the current one on `main`, or `release/5.x` once `main` moved to the next major).

1. Run [release.ps1](release.ps1) on the release line's branch. It reads the version from `BaseVersion` and `BaseVersionSuffix` in
   [Directory.Build.props](Directory.Build.props), checks that the branch is clean and in sync with `origin` and that the release
   notes in `site/changelog` contain the version's section, with the heading
   `## [1.2.3-beta.1](https://github.com/BEagle1984/silverback/releases/tag/v1.2.3-beta.1)` (a prerelease section is renamed
   for each prerelease, up to the final version, except on the next major's line, which keeps one section per prerelease).
   After confirmation, it tags the commit (e.g. `v1.2.3`) and pushes the tag.
2. The [release workflow](.github/workflows/release.yml) checks the version, the release line, the release notes, nuget.org and
   the GitHub release, waits for or runs the continuous and extended integration tests on the tagged commit, then packs the
   packages and builds the documentation with the release date.
3. Approve the `nuget` environment deployment in the workflow run: the workflow pushes the packages to nuget.org (via trusted
   publishing), publishes the documentation and the GitHub release, and opens a pull request with the release date against the
   release line's branch. Only the highest stable version publishes the documentation and becomes the latest GitHub release,
   checked again after the approval: the prereleases and the releases of an older line don't.
4. Merge the release date pull request, before renaming or adding the release notes section for the next prerelease. It is
   opened by the workflow, so the `continuous` workflow doesn't run on it and merging it needs the ruleset bypass.

A failed release is resumed with "Re-run failed jobs" (if the tests failed, re-run the failed test workflow first). The release
date is the day (UTC) the release is prepared, before the approval. Use the [documentation workflow](.github/workflows/docs.yml)
on `main` to republish the documentation between releases, or on the latest release tag while the latest stable major isn't on
`main`. A tag predates its release date pull request, so the documentation built from it lacks that release's date and the later
documentation fixes until the next release or the swap.

## Community

- [Issues](https://github.com/BEagle1984/silverback/issues) – report bugs or suggest improvements.
- [Discussions](https://github.com/BEagle1984/silverback/discussions) – ask questions and share ideas.
- [CONTRIBUTING.md](CONTRIBUTING.md) – how to contribute.
- [CODE_OF_CONDUCT.md](CODE_OF_CONDUCT.md) – the code of conduct for everyone taking part.

## License

Silverback is open source, licensed under the MIT License and maintained by Sergio Aquilini.
See [LICENSE](https://github.com/BEagle1984/silverback/blob/main/LICENSE).
