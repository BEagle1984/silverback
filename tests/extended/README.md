# Extended tests

Open **Silverback.Tests.Extended.slnx** on Windows to build the interactive testbench, benchmarks and real-broker integration tests together. Project directories sit directly beside the solution, matching its flat structure. The solution includes all source projects from the main solution under **Src**. **Solution Items** exposes shared configuration, documentation and scripts directly in the IDE.

## Projects

| Project | Purpose |
| --- | --- |
| Silverback.Tests.Extended.TestBench | Interactive WPF testbench |
| Silverback.Tests.Extended.TestBench.Consumer | Containerized testbench consumer |
| Silverback.Tests.Extended.TestBench.Shared | Testbench topic definitions and logging configuration |
| Silverback.Tests.Extended.Integration | xUnit tests against real brokers |
| Silverback.Tests.Extended.Integration.Worker | Containerized application managed by the integration tests |
| Silverback.Tests.Extended.Shared | Messages and subscriber workloads shared by the testbench and integration worker |
| Silverback.Tests.Extended.Coyote | Concurrency tests of the broker client lifecycle, which explore the interleavings with Coyote |
| Silverback.Tests.Extended.Benchmarks | General implementation and pipeline benchmarks |
| Silverback.Tests.Extended.Benchmarks.VersionComparison.Scenarios | Version comparison scenarios, shared by the version projects |
| Silverback.Tests.Extended.Benchmarks.VersionComparison.Current | Version comparison against the current repository sources |
| Silverback.Tests.Extended.Benchmarks.VersionComparison.V5_10_2 | Version comparison against Silverback 5.10.2 |
| Silverback.Tests.Extended.Benchmarks.VersionComparison.V4_6_2 | Standalone benchmarks against Silverback 4.6.2, predating the shared scenarios |

Current-version projects reference the repository sources; no C# sources are linked. The historical version comparison projects intentionally use pinned NuGet packages. The general benchmark project is a friend assembly of `Silverback.Core`, `Silverback.Integration` and `Silverback.Integration.Kafka`. Run it with `dotnet run -c Release --project tests/extended/Silverback.Tests.Extended.Benchmarks -- --filter "*PublisherBenchmark*"`; the additional `--smoke` argument runs each selected benchmark once, just to prove that it runs.

## Build and CI

Run commands from the repository root:

```shell
dotnet build tests/extended/Silverback.Tests.Extended.slnx -c Release
```

The WPF application requires Windows. The integration runner and worker also run on Linux. The `other-projects` GitHub workflow builds the extended solution on the pushes to main and on the pull requests, to verify that it compiles. The `extended-integration-tests` workflow runs the integration project tests on a Linux runner every night and on demand, with an optional test filter, and publishes the TRX results and the evidence. It isn't a required check.

The deterministic Kafka ownership tests remain in the main solution and do not require Docker. Extended tests are separate from the default main-suite run.

## Interactive testbench

Start the root Docker Compose infrastructure, then launch **Silverback.Tests.Extended.TestBench** from the extended solution. Its consumer image is built from the current checkout.

Options:

- `--clear-logs`, `-c`: purge testbench log files.
- `--build`, `-b`: rebuild the consumer image.
- `--topics`, `-t`: delete and recreate the testbench topics.

## Integration tests

Docker with Linux containers and the .NET 10 SDK are required. The Kafka tests start the root Kafka services (Kafka 4.x), which publish ports 19092 and 29092. The schema registry tests also start the Confluent schema registry, which publishes port 8081. The MQTT tests start EMQX and HAProxy; HAProxy also starts the Kafka services and publishes ports 1883, 8083, 18083 and 9092. They also start a separate single-node EMQX with durable sessions, which publishes port 1884. These ports must be free, unless the containers of the `silverback` Compose project already hold them.

The Compose images are pinned, so that local and CI runs use the same broker versions. The fixtures reuse the existing Compose containers as they are (`--no-recreate`), so after `docker-compose.yaml` changes (images or service settings), recreate the containers once by running `docker compose up -d kafka-1 kafka-2 schema-registry emqx1 emqx2 emqx-durable haproxy` from the repository root. Kafka containers created from a 3.x image fail the consumer-protocol cases. To remove the shared infrastructure, run `docker compose down -v` from the repository root: without `-v`, the volumes of its containers are left behind.

```shell
dotnet test --project tests/extended/Silverback.Tests.Extended.Integration/Silverback.Tests.Extended.Integration.csproj --report-trx --results-directory tests/extended/TestResults
```

Traits describe the dependency, broker and purpose independently:

| Trait | Coverage |
| --- | --- |
| `Type=Integration` | All real-broker cases, including stress workloads and diagnostic controls |
| `Type=Unit` | Receipt-verifier tests that run without Docker |
| `Category=Stress` | Continuous consumption under repeated rebalances and finite reconciliation workloads |
| `Category=Diagnostics` | Deliberately blocked polling used to verify stall detection and diagnostic capture |
| `Dependency=Docker` | Tests requiring the root Compose infrastructure |
| `Broker=Kafka` / `Broker=MQTT` | Broker-specific tests; Kafka also includes the local receipt-verifier tests |

Use `--filter "Type=Integration&Category!=Stress&Category!=Diagnostics"` for the functional broker cases, `--filter "Category=Stress"` for load/rebalance workloads, or `--filter "Type=Unit"` for the local verifier. Combine traits, for example `--filter "Type=Integration&Broker=MQTT"`. Omitting the filter runs every case, including the diagnostic control.

Filter `FullyQualifiedName~StaticAssignmentTests` for explicit partition assignment and offset-commit diagnostics or `FullyQualifiedName~RebalanceTests` for finite reconciliation cases. The scheduled CI run executes the complete project, including its local verifier tests.

The xUnit project follows the E2E layout: broker-specific cases in `Kafka/` and `Mqtt/`, reusable container support in `TestHost/`, and infrastructure in `TestHost/Kafka/` and `TestHost/Mqtt/`.

`DockerTestsFixture` starts the required broker services from the root `docker-compose.yaml` using the `silverback` Compose project and `silverback_default` network. It leaves this shared infrastructure running. `ContainerTestRun` uses Testcontainers to manage worker containers, which its resource reaper removes even when the test process is killed. Compose startup and image builds use bounded Docker CLI calls from C#.

The tests that run Silverback in the test process derive from `BrokerHarnessTests<THarness>` and build the host through its `Harness`, an `MqttTestHarness` or a `KafkaTestHarness` (both based on `BrokerTestHarness`) in `TestHost/`. xUnit creates a harness for each test case and disposes it after the test, so that a teardown failure, for example a client that doesn't stop, fails the test and is reported together with the failure of the test rather than in its place. A harness creates the unique prefix, builds the host with a log collector, offers the clients and helpers of its broker, and on dispose stops everything, deletes the MQTT sessions and writes the collected logs and the teardown failures to the test output. It also hides the waits that the clustered brokers need before a test can rely on them:

- The EMQX nodes replicate the subscriptions asynchronously, and HAProxy spreads the connections across the nodes, so a message published right after a subscription is acknowledged can be dropped when the publisher is connected to the other node. The `MqttTestHarness` methods that connect the Silverback clients (`ConnectAsync`, `StartHostAsync`, `ReconnectAsync`, `WaitUntilSubscribedAsync`) and `TestMqttClient.SubscribeAsync` return only once every node routes the subscribed topics. Publish only after they return, and don't wait on the `Subscribed` event or subscribe through the native MQTTnet client.
- `CreateTopics` can return before both Kafka brokers know the new topic, and a consumer joining a group in the meantime can receive an empty assignment that is never repaired. `KafkaTestHarness.CreateTopicsAsync` returns only once every broker knows the topics.

The scenario itself (the gates, when to disconnect or shut down, the assertions) stays in the test, which uses the harness helpers for the disconnection and the reconnection and keeps access to the host, the clients and the native MQTTnet client for what the harness doesn't cover.

Each case uses a unique `stress-` prefix for topics, client/group IDs and containers. Kafka topics are retained for investigation; worker containers are removed after evidence capture. The Kafka fixture builds the worker from the current checkout. `INTEGRATION_SDK_IMAGE` overrides the default `mcr.microsoft.com/dotnet/sdk:10.0` build image.

### Coverage

Reconciliation cases produce a finite manifest and repeatedly join and remove consumers. Durable processing receipts are written to partition-aligned Kafka journals before acknowledging input. The verifier checks all produced records, committed end offsets, strictly increasing offsets within each processing channel, first-processing order across channel replacements, and assignment/revocation boundaries. It also rejects processing from a retired channel and successful commit observations that cross records not yet present in the receipt journal. Commit callbacks are observations, not a continuous audit of the broker: deterministic main-suite tests separately check every store/commit boundary in forced interleavings.

A test-only pipeline behavior stamps each envelope with its assignment epoch and a processing-channel ID derived from sequence-store object identity. Sequence stores are replaced with their channel buffers, so an ID changes at a real processing-lifetime boundary, not merely because an offset repeats. A shared channel can be replaced during cooperative partial revocation without another Kafka assignment callback for retained partitions. Replay across that boundary is allowed; duplicate or backward offsets within the same channel still fail. The receipt journal records each channel's first observed offset and the report counts same-assignment replays.

The matrix covers the classic protocol with default eager and cooperative-sticky assignment and the KIP-848 consumer protocol (`GROUP_PROTOCOL=Consumer`, where the broker assigns the partitions incrementally), independent and shared channels, manual and automatic commits, and partial batches. Cooperative/shared cases exercise both single messages and batches with both commit modes. Assignment/channel identity is captured before batching and remains attached to each envelope during delayed processing.

Group-membership cases stop a worker gracefully while records are produced continuously, and follow the assignment of each member through its rebalance callbacks. The classic protocol uses a 30-second session timeout (`SESSION_TIMEOUT_MS`, 6 seconds by default). A dynamic member must leave the group, so that the remaining member is assigned its partitions well before the session timeout: with the classic protocol and the range or cooperative-sticky assignment, the latter with both commit modes, and with the KIP-848 consumer protocol. A static member (`GROUP_INSTANCE_ID`, classic protocol, range and cooperative-sticky assignment) must keep its membership instead: the remaining member isn't assigned its partitions, and a worker restarted with the same group instance ID within the session timeout gets the same partitions back without rebalancing the remaining member. Filter `FullyQualifiedName~GroupMembershipTests` to run them.

Static-assignment cases run a Silverback host in the test process against the root Kafka cluster. They compare automatic commits, commits after each message and disabled commits, with a group ID in every case. Each mode runs with an isolated group and with a subscribed native consumer sharing the group ID on a different topic. Assertions check callback errors and actual broker offsets before and after shutdown, plus error logging and continued processing. With the shared group, both automatic and manual commits fail while consumption continues. The cases verify that failures are logged without entering message error handling or replaying the subscriber, with both the default policy and a configured retry policy. These commit rejections are expected reproduction results.

Topic-pattern cases also run a Silverback host in the test process and subscribe a `^` regular expression, once with each group protocol: with the classic protocol librdkafka matches the topics on the client, while with the KIP-848 consumer protocol the broker matches them and requires the pattern to match the entire topic name. They verify that only the matching topics are assigned and consumed, that a matching topic created while consuming is picked up at the next client metadata refresh (classic protocol) or when the broker resolves the pattern again (consumer protocol), and that an endpoint subscribing the topic name takes precedence over a matching pattern. A pattern without the trailing `$` shows the different match semantics of the two protocols. Filter `FullyQualifiedName~TopicPatternSubscriptionTests` to run them.

Schema registry cases run a Silverback host in the test process against the root Kafka cluster and Confluent schema registry. Their fixture doesn't build the worker image. They produce and consume Avro, JSON and Protobuf messages with automatic schema registration and check the subject registered for the topic value and the schema ID in each message. With automatic registration disabled, they verify that the producer uses a schema registered in advance, and that producing fails while no schema is registered. Two Avro cases check the interoperability with the Confluent serializers: Silverback consumes the messages produced by the Confluent serializer, and a Confluent generic-record deserializer reads the messages produced by Silverback. The registered subjects are retained along with the topics. Filter `FullyQualifiedName~SchemaRegistryTests` to run them.

Continuous cases reuse the testbench subscriber and simulated failures across singles, batches and streams, with six partitions, two processing slots and capacity-one buffers. The mixed workload also runs with the KIP-848 consumer protocol (`GROUP_PROTOCOL=Consumer`), and each case waits until every joining member was assigned partitions. The slow-handler control verifies that the diagnostic detector fires before `max.poll.interval.ms` and captures a stack. A stall candidate alone does not prove a deadlock.

MQTT reconnect cases use the real MQTTnet client and root EMQX cluster through HAProxy. They block a subscriber while another delivery is buffered, disconnect and reconnect, then verify fresh-message progress and ordered replay for persistent QoS 1/2 sessions. QoS 0 and clean sessions explicitly expect unread deliveries to be discarded. The ordinary persistent-session cases use the parameterless API and verify session resumption. A full-buffer case retains an explicit finite expiry, holds a native receive callback waiting for space and verifies bounded disconnect and broker replay. Test sessions are deleted during cleanup. The MQTT application runs in the test process; it does not use the Kafka worker image.

MQTT connection-loss cases cut the client's TCP connection through a test proxy while input buffers are full. They verify cleanup before reconnecting, ordered persistent-session replay at QoS 1/2, and continued consumption. Shared-client variants also publish from the interrupted subscriber and verify that the retry policy and broker replay recover without a circular wait.

MQTT shutdown cases exercise actual hosted shutdown while an in-flight subscriber publishes through the same native MQTT client. An independent client observes the reply. The cases cover QoS 1/2 replies, with and without full input buffers, and hold shutdown open across two observed keep-alive responses before publishing. The main E2E suite also checks single-message and batch subscribers publishing between all Kafka/MQTT source and destination combinations, including separate MQTT clients.

MQTT topic-filter cases run a Silverback host in the test process against the root EMQX cluster. They verify that a multi-level wildcard also matches its parent level, that a single-level wildcard matches exactly one level, including an empty one, and that two clients sharing a subscription consume each message once. Each message must be routed to the endpoint of its actual topic, without the `$share` prefix. Filter `FullyQualifiedName~MqttTopicFilterTests` to run them.

MQTT batch-processing and chunking cases run a Silverback host in the test process against the root EMQX cluster, with a persistent session, and record the deliveries and acknowledgments on the wire. The batch cases cover QoS 1/2 batches, concurrent batches completed in the reverse order with parallel processing, whose deliveries must still be acknowledged in the order they were received, a pending batch replayed in order by the broker after a disconnect or a connection loss, and a batch whose connection is lost while its deliveries are being acknowledged, whose unacknowledged deliveries the broker replays in order before the later messages. With the retry and skip error policies, each delivery must be acknowledged exactly once: the retried batch is replayed from memory, and the skipped one isn't replayed. They also cover a receive maximum equal to the batch size multiplied by the degree of parallelism, and a batch larger than the EMQX in-flight limit (`max_inflight`), which completes by its max wait time: the configuration rejects a client receive maximum below the batch capacity. The chunking cases produce chunked messages while the consumer is disconnected and verify their reassembly with and without parallel processing (chunking can't be combined with batch processing with MQTT), and the chunk user properties observed by an independent client. At the end, each case resumes the session with a native client (`MqttTestHarness.ResumeAndEndSessionAsync`) and verifies that the broker replays no unacknowledged delivery. Filter `FullyQualifiedName~Mqtt.BatchProcessingTests|FullyQualifiedName~Mqtt.ChunkingTests` to run them.

The MQTT acknowledgment-order case runs against the single-node EMQX with durable sessions, which ignores the acknowledgments sent out of order and then stops delivering, unlike the in-memory sessions of the cluster. It processes later messages while the first one is held, then verifies that nothing is acknowledged before it, that more messages than the in-flight window are consumed afterward, and that the broker replays none of them. Pass `MqttTestBroker.DurableSessions` to the `MqttTestHarness` to run a test against that broker. Filter `FullyQualifiedName~Mqtt.AcknowledgmentOrderTests` to run it.

### Worker and evidence

Run the xUnit tests to manage the worker. Its `Kafka/ReconciliationConsumer` records processing and ownership events, `Kafka/MixedWorkload` runs shared subscriber workloads, and `Diagnostics/ProgressProbe` records recent activity and flags polling stalls. The fixture supplies the required `PREFIX` environment variable. The image includes dotnet-stack and dotnet-dump.

Evidence is written under `tests/extended/artifacts/<stress-prefix>/`: settings, logs, container inspection, manifests, receipts, committed offsets and reconciliation reports. Failure cleanup attempts bounded stack and mini-dump capture before stopping live workers. TRX output includes the evidence directory.

Ad hoc investigation reports follow [docs/investigation-reports.md](../../docs/investigation-reports.md) and reference their retained evidence under `tests/extended/artifacts/` and `tests/extended/TestResults/`.

## Concurrency tests

The tests of **Silverback.Tests.Extended.Coyote** run the lifecycle of the `BrokerClient` (connect, disconnect, reconnect and dispose, called concurrently) with [Microsoft Coyote](https://microsoft.github.io/coyote/). It rewrites the assemblies to control the scheduling of the tasks, executes each test thousands of times with a different interleaving, and detects the deadlocks. They need neither Docker nor a broker, and run only on demand: run them after changing the `BrokerClient`.

```powershell
./tests/extended/RunCoyoteTests.ps1 -Iterations 5000
```

The script restores the Coyote tool, builds and rewrites the assemblies, and runs all the tests, in less than a minute. A failure reports the exploration seed: pass it with `-Seed` to repeat the run. The trace of the failing interleaving is written to the `Output` folder beside the rewritten assemblies.

- The `Incomplete (UncontrolledInvocations)` verdict is expected: Coyote doesn't control `ExecutionContext.SuppressFlow`, which doesn't affect the scheduling.
- Coyote 1.8.0 doesn't support `ConfigureAwaitOptions.SuppressThrowing`: a `NullReferenceException` in `AwaitUnsafeOnCompleted` at the first iteration means that the tested code uses it. Await `Task.WhenAny` instead.
- It reports false deadlocks on the channels, so the tests cover only the `BrokerClient`, with a test implementation that doesn't use them, and not the Kafka and MQTT clients.
- The tests can't wait for a timer, such as the delay before repeating a failed reconnection.

## Benchmarks

The version comparison benchmarks run the same scenarios against different Silverback versions, so that `site/performance.md` can compare each release with the previous one using the same benchmark code every time.

- **Silverback.Tests.Extended.Benchmarks.VersionComparison.Scenarios** holds all the scenarios and the runner. It doesn't reference Silverback: the scenarios describe the setup they need with a `ScenarioSettings` and call Silverback only through `ISilverbackVersion` and `ISilverbackApi`.
- Each version project (`Current`, against the repository sources, and `V<major>_<minor>_<patch>`, against the NuGet packages of that version) contains only its `Program.cs` and its `SilverbackVersion.cs`, which implements these interfaces against the public API of its version. That file is the only code that differs between the versions.
- The 4.6.2 project predates the shared scenarios. It holds the `MediatorBenchmark` and `KafkaProducerBenchmark` behind the published v5.0.0 vs. v4.6.2 numbers, and its `Program.cs` runs only the producer one, which needs the root Kafka services.

### Scenarios

All the scenarios run in process. By default, the broker scenarios run against the mocked brokers and need no Docker. With `--real-brokers`, they run against a single-node Kafka broker (`apache/kafka-native`) and a single-node EMQX broker instead, in Docker (see [Real brokers](#real-brokers)).

| Benchmark | Scenario |
| --- | --- |
| `MediatorBenchmark` | `Publish` and `PublishAsync` to a single sync or async subscriber, to three of them, and to one of each |
| `MediatorBehaviorsBenchmark` | `PublishAsync` through 5 behaviors that only call the next handler, with and without a new service scope per message (as the consumer does for every message) |
| `KafkaProduceBenchmark` | Producing a ~200 B JSON message, awaiting each message in turn, with and without trace baggage (only without, and 1,000 messages per iteration, against the real broker) |
| `KafkaProduceBatchBenchmark` | Producing a batch of 30,000 messages enumerated from an `IEnumerable` or an `IAsyncEnumerable` |
| `KafkaProduceLargeMessageBenchmark` | Producing a ~64 KB message, awaiting each message in turn, which shows the copies of the message |
| `KafkaConsumeBenchmark` | Consuming one message at a time, with and without trace baggage |
| `KafkaConsumeBatchBenchmark` | Consuming batches of 100 messages |
| `KafkaConsumeStreamBenchmark` | Consuming an unbounded stream (`IAsyncEnumerable`) |
| `KafkaOutboxBenchmark` | Storing the messages in the in-memory outbox, then running the outbox worker to produce them |
| `MqttProduceBenchmark` | Producing a ~200 B JSON message with QoS 1, awaiting each message in turn |
| `MqttConsumeBenchmark` | Consuming with QoS 1 |

The message bus benchmarks use a single host. The broker benchmarks start a new host for each iteration (25 warmup and 15 measured iterations, or 5 warmup iterations against the real brokers), so that the mocked topics don't grow across iterations. Against the real brokers, each host uses its own topic (created on the Kafka broker before the host starts and deleted after it stops), Kafka consumer group and MQTT client IDs. Each iteration produces or consumes a fixed number of messages (`OperationsPerInvoke`), so the mean and the allocations are per message and the `Op/s` column shows the messages per second. The consume benchmarks produce the messages as a batch while the consumer is stopped (with Kafka, its partition is paused too, so that the client doesn't fetch them in the meantime), then measure starting it and consuming them all.

### Running

Run a version project in Release configuration from the repository root, selecting the scenarios with `--filter`:

```shell
dotnet run -c Release --project tests/extended/Silverback.Tests.Extended.Benchmarks.VersionComparison.Current -- --filter "*"
dotnet run -c Release --project tests/extended/Silverback.Tests.Extended.Benchmarks.VersionComparison.V5_10_2 -- --filter "*Kafka*"
```

The scenarios must be selected with `--filter` (`--filter "*"` for all of them). Each selected benchmark class runs in its own process, since the JIT, heap and thread pool state left by the previous scenarios would skew the times of the next ones (by up to about 30 % for the message bus). `--list` only prints the names of the selected scenarios, and `--help` the supported arguments. The other BenchmarkDotNet options aren't supported, since many of them would change what the scenarios measure. The additional `--smoke` argument runs each selected scenario once, just to prove that it runs, and the process exits with a non-zero code if a scenario failed. The results are written to `BenchmarkDotNet.Artifacts/<version>/results` (e.g. `BenchmarkDotNet.Artifacts/V5_10_2/results`) under the working directory, since all the versions run the same benchmark types. Pass `--artifacts <path>` to keep the results of each pass apart: the version folder is created below it. A whole pass takes about 10 minutes.

### Real brokers

The additional `--real-brokers` argument runs the broker scenarios against real brokers, so that the results include the client libraries (Confluent.Kafka with librdkafka, and MQTTnet) and the round trip to the broker:

```shell
dotnet run -c Release --project tests/extended/Silverback.Tests.Extended.Benchmarks.VersionComparison.Current -- --real-brokers --filter "*"
```

- It needs a running Docker. The process starts the brokers on a Docker network of their own, then runs itself again in a container on that network (from the `mcr.microsoft.com/dotnet/sdk:10.0` image, with the build output mounted), which runs the scenarios and forwards its output. Testcontainers removes the containers and the network at the end. The benchmark process doesn't connect from the host, since the port forwarding of Docker Desktop adds about 40 ms to every round trip.
- The scenarios therefore run on Linux, in the Docker virtual machine on Windows and macOS: compare the results only with other real-broker results.
- The message bus scenarios, which connect to no broker, are left out.
- The results are written to `BenchmarkDotNet.Artifacts/RealBrokers/<version>/results`, apart from the mocked ones. A whole pass takes about 16 minutes. The container runs as root, so on a Linux Docker engine (unlike Docker Desktop) the results are owned by root.
- The clients run with their default settings, as an application would. Awaiting each produced Kafka message takes about 5 ms, mostly the time the producer lingers before sending (`linger.ms`), so that scenario produces only 1,000 messages per iteration, without trace baggage.

### Methodology

- Run the previous release and the current version in the same session on the same machine, alternating the passes in a balanced order (A/B/B/A), with nothing else running, and average the two passes of each version. The order matters: in back-to-back passes of the outbox scenario on identical code, the second pass of each pair was up to about 10 % slower, whichever version ran second. Never reuse published numbers, which were measured in another session. The "multiple sync" and "multiple async" message bus rows published up to v5.10.0 also measured something else: the 5.x versions invoked a single subscriber, while the current scenarios invoke three.
- The scenarios call Silverback through `ISilverbackApi`, which adds a few nanoseconds per call compared with calling `IPublisher` directly. Every version pays the same cost, so the comparison holds, but the message bus times are not comparable with numbers measured by other benchmark code.
- The allocations repeat to within a few bytes. The message bus times vary by up to about 9 % between the passes, while the mocked broker scenario times vary much more, even within a pass (the standard deviation of the consume batch and stream scenarios reaches about 35 %). The real broker scenario times are steadier: their medians vary by up to about 3 % between the passes of the same version, with a standard deviation of up to about 7 % within a pass. Lead with the allocations per message for the broker scenarios, and show the times only where the difference is clearly above the noise. Some broker scenario iterations take about twice as long as the others (e.g. because of a garbage collection), which inflates the mean: compare the medians of the broker scenarios.
- The mocked brokers stand in for the Confluent and MQTTnet clients, but their own cost is included in the broker scenarios and can change between the versions (e.g. the 5.10.0 mocked Kafka delayed each delivery report by 10 ms, which 5.10.1 removed). Before comparing, check what changed between the two versions in the testing packages and in the way the broker packages call the client, which decides the path through the mock. Keep a caveat in the docs when the mocks changed, or measure the mock on its own.
- The real brokers measure what the applications pay, including the client libraries, whose versions come from the dependencies of each Silverback version: a Confluent.Kafka or MQTTnet upgrade shows in these results, and only here. The brokers run on the same machine and compete for its CPU, and the allocations count only the managed memory of the benchmark process (not the native memory of librdkafka). The Kafka produce scenarios that await each message measure mostly the linger of the producer, which hides the overhead of Silverback: compare that overhead in the mocked mode.
- The outbox scenario pauses the scheduled processing of the outbox worker, so that storing and producing don't overlap and the interval of the worker isn't measured. It stores the messages in chunks of 1,000 and runs the worker after each chunk. The batch size of the worker is explicitly set to the same 1,000 messages in all the versions, so each chunk is a single batch (a change of the default batch size doesn't show in the results). The worker reads and produces the messages of the batch, and awaits the delivery reports of each batch before removing its messages from the outbox. The in-memory outbox keeps the messages in a list and removes each one with a linear search and a shift of the following ones: with all the messages stored at once, the cost per message would grow with their number. This cost is part of the measurement, so a change to the in-memory outbox shows in the results.

### Adding a version

The comparison of a release uses the previous release as its baseline (e.g. 6.0.0 against 5.10.2):

1. Scaffold the project of the new baseline with `./tests/extended/UpdateOlderVersions.ps1 -Versions <version>`, preferably right after its release, while the `Current` project still matches its API. The script accepts stable package versions and refuses to overwrite an existing project. It copies the `Current` project, replacing the references to the repository sources with the packages of that version.
2. Port the generated `SilverbackVersion.cs` to the API of that version, if it changed since: the scenarios stay untouched.
3. Add the project to `Silverback.Tests.Extended.slnx`, build the solution with `-c Release -warnaserror` and run `--smoke --filter "*"`, then `--real-brokers --smoke --filter "*"`, to check that every scenario completes in both modes. A scenario fails when the ported file leaves a message without any subscriber or producer endpoint, stores nothing in the outbox, or lets the consumer receive messages before the measurement. Other porting mistakes (e.g. missing behaviors, or only some of the subscribers) go unnoticed: before trusting the results, check that the allocations are plausible compared with the other version.
4. Remove the version projects that are no longer compared. The code behind a published comparison stays available at the release tag of its newer version (e.g. `v5.10.0` for the v5.10.0 vs. v5.9.0 numbers): when publishing new numbers, point the source code link of `site/performance.md` to the release tag of the newer version.

When the Silverback API changes, only `Current/SilverbackVersion.cs` is updated. A scenario changed or added in the shared project applies to all the versions, so rerun both sides of the comparison. A scenario needing a new Silverback call extends `ScenarioSettings`, `ISilverbackVersion` or `ISilverbackApi`, and every version project implements it.
