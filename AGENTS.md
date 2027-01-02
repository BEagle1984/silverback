# Repository guidance

Silverback is a .NET message bus with Kafka and MQTT integration, shipped as a set of NuGet packages. It targets only the latest .NET LTS
(`net10.0`, set in `Directory.Build.props`).

## Commands

```shell
dotnet build Silverback.slnx
./tools/scripts/test.ps1
```

- CI builds with `-c Release -warnaserror`. Analyzers run with `AnalysisMode=All`, StyleCop and `EnforceCodeStyleInBuild`, so any analyzer
  or style warning fails CI.
- The development scripts are in `tools/scripts` (PowerShell 7, catalog in its `README.md`). CI runs `inspect.ps1`, `line-length.ps1`
  and `pack.ps1` from there:
  - `test.ps1`: builds and tests the working tree, once or repeatedly (`-Repeat`), and stops if the build fails.
  - `inspect.ps1 -Changed`: Rider's inspection warnings, which the build doesn't report. CI fails a pull request on any finding in its
    changed C# files and only lists the ones in the other files, which the change can cause too: tell the user about them. The nightly
    run fails on any finding in the whole solution.
  - `line-length.ps1 -Changed`: the changed lines over the 140-character guideline. CI only lists them as warnings, and
    comments them on the pull request together with the result of `inspect.ps1` (except on the ones from forks).
  - `coverage.ps1`: tests with coverage and opens an HTML report. `-UnitOnly` leaves out the E2E tests, `-ChangedSince <ref>` lists the
    changed src lines and branches the unit tests don't cover.
  - `compare-with-base.ps1 -Base <ref> -Filter <expr>`: runs the same tests on the base and on the working tree, each in its own copy, to
    tell a new behavior from an old one. `-Extra` adds a throwaway test to both.
  - `stress-compare.ps1 -Base <ref>`: the randomized message-loss stress test, with the same seeds on the base and the working tree, for
    the changes to the consume path or the client lifecycle.
- The coverlet options of `coverage.ps1` must match the sonar workflow's (they leave out the test assemblies, migrations,
  `GeneratedCodeAttribute` members and auto-properties). Hand-written code is excluded from the coverage only with
  `[ExcludeFromCodeCoverage(Justification = "...")]`, which the proxy generators also emit on the generated members. Paths are excluded
  only for the scripts (`**/*.ps1`), the generator tools (`tools/**`) and the generated `LoggerMessage.g.cs` files (under `obj`, which
  Sonar skips).
- `site/build.ps1`, run from `site/`, builds and serves the DocFX site. It first runs the generators that produce the header and log-event
  reference tables.
- Local .NET tools (`dotnet tool restore`) are `jb` (ReSharper CLI for inspections and cleanup), `docfx`, `reportgenerator` and
  `coyote` (explores the interleavings of the client lifecycle, see `tests/extended/README.md`).

## Running tests

- "Run the tests" means the main solution: `tools/scripts/test.ps1` without a filter. CI (the continuous and sonar workflows) runs all the
  unit and E2E tests in a single pass, with no filter, including the tests tagged `Dependency=Docker` (PostgreSQL). Those tests start their
  own PostgreSQL containers, so they need only a running Docker. Without Docker, leave them out locally with
  `-Filter "Dependency!=Docker"`.
- The tests use xUnit v3 on Microsoft Testing Platform (`global.json` sets the runner), so `dotnet test` takes `--solution` or `--project` and
  the MTP options (e.g. `--report-trx`, `--coverlet`, `--hangdump`). xUnit accepts the usual `--filter` expressions. A project that has no
  test matching the filter fails with exit code 8, so a solution-wide filtered run needs `--ignore-exit-code 8`, as in CI. Example for a
  single class: `dotnet test --project tests/Silverback.Integration.Kafka.Tests --filter "FullyQualifiedName~KafkaConsumerEndpointsCacheTests"`.
- The extended solution (`tests/extended/Silverback.Tests.Extended.slnx`) holds real-broker integration tests, benchmarks, the
  Coyote tests of the client lifecycle and a WPF testbench. See `tests/extended/README.md`.
- Do not run the extended integration tests (`tests/extended`) unless the user asks for them. Offer them when a change affects broker client
  behavior, such as consumer or producer logic, rebalancing, or a Confluent.Kafka or MQTTnet upgrade. A run takes over 12 minutes and builds
  Docker images from the working tree, so do not edit files while it runs.
- The extended tests build with the locally cached `mcr.microsoft.com/dotnet/sdk:10.0` image. If the build fails with "A compatible .NET SDK
  was not found", run `docker pull mcr.microsoft.com/dotnet/sdk:10.0` to satisfy the `global.json` minimum.

## Repository mechanics

- Package versions are managed centrally in `Directory.Packages.props`, so `PackageReference` elements carry no `Version`.
- Renovate updates the dependencies (`.github/renovate.json5`). Before changing or reviewing a package, SDK or .NET version, or the
  Renovate configuration, read [the dependency updates](docs/release-lines.md#dependency-updates): the versions held back, and the skills
  that an update needs.
- Work on the next major happens only in worktrees cut from its line (e.g. `origin/release/6.x`), and its PRs target that branch. Before
  working on or reviewing a change for the next major, changing code on `main` that the next major is refactoring, releasing,
  forward-porting from `main`, or creating, rebasing or renaming a `release/<major>.x` branch, read
  [docs/release-lines.md](docs/release-lines.md): how the lines are developed, forward-ported and swapped at GA.
- Each `.cs` file starts with the two-line copyright header from `stylecop.json`, which StyleCop enforces. Public and protected members in
  `src` need XML docs. `tests/.editorconfig` relaxes many rules for test code.
- Test projects can use internal types, because the `src` csproj files declare `InternalsVisibleTo` for them.
- `_autogenerated.cs` files hold the Kafka, Schema Registry and MQTT configuration proxies, which wrap the Confluent.Kafka and MQTTnet
  settings. They are generated by `tools/Silverback.Tools.Generators.KafkaConfigProxies` and `MqttConfigProxies`, so do not edit them by
  hand. The `update-confluent-kafka` and `update-mqttnet` skills (in `.claude/skills`) regenerate the Kafka and the MQTT ones, and the
  `start-release` skill bumps `BaseVersion` and opens the changelog chapter.
- Logging uses source generation. Declare a log event once, as a `[LoggerMessage]` partial method in the package's
  `Diagnostics/*LoggerExtensions.cs` or `*TraceExtensions.cs`. The in-repo Roslyn generator
  `tools/Silverback.Tools.Generators.LogEvents` then generates the public `*LogEvents` properties and their docs from these declarations.
  Each package has its own event ID range: Core below 100, Integration 1000s, Kafka 2000s, MQTT 4000s, storage 6000s.
- The user documentation is the DocFX site in `site/`: the guides in `site/guides` and the release notes in
  `site/changelog/<major>00.md`, for example `500.md` for 5.x. `docs/` holds the maintainer documentation (see `docs/README.md`).
- Describe the user-visible changes in the release notes. Before writing or reviewing an entry, read
  [docs/release-notes.md](docs/release-notes.md): what an entry says and leaves out, its length, links and position.

## Code conventions

- Name the domain concepts with the terms defined in `GLOSSARY.md`, in the code, docs and issues alike, instead of the synonyms it lists
  under _Avoid_.
- Follow the applicable `.editorconfig` and the surrounding code, including the existing main-solution style when adding extended tests.
  Formatting tools are a first pass; review logical grouping manually afterward.
- Use blank lines to separate logical steps. Normally leave a blank line before an `if`, loop, `lock`, `try`, or final `return` when it
  follows other statements, and after a guard clause before continuing the method. Do not insert blank lines immediately inside braces or
  between a condition and its body.
- Keep closely related declarations and operations together, but separate setup, execution, synchronization and assertions in tests.
  Separate independent mock/callback registrations. Do not compress unrelated statements into one uninterrupted block or add a blank line
  after every statement mechanically.
- Expand dense configuration initializers, long argument lists and fluent configuration chains over multiple lines. Use one property or
  configuration step per line when a block contains several settings; short, obvious initializers can remain inline.
- Use braces for loops, following the repository's Rider settings. Keep simple single-statement guards compact where the surrounding code
  does so.
- Keep formatting and readability changes behavior-preserving; do not combine them with unrelated refactoring or bug fixes.
- Do not add a trailing period to simple, single-sentence code comments.
- Give every variable and parameter a meaningful name, including the lambda parameters: a lambda is no different from any other method.
  Write `properties.OrderBy(property => property.Name)`, not `properties.OrderBy(p => p.Name)`. Single letters are acceptable only where
  they are the conventional name, as they would be in a `for` loop or a formula: `i` for an index, `n` for a number or count, `x` and `y`
  for the two sides of a comparison, and the `_` discard for an unused parameter. Any other short name needs a specific reason.
- Use primary constructors (positional parameters) for records, but never for classes or structs: declare a regular constructor, assigning
  the dependencies to `private readonly` fields.
- Name internal implementation methods with the `Core` suffix, before `Async` when applicable: `Stop` -> `StopCore`,
  `StopAsync` -> `StopCoreAsync`.
- Synchronize shared state with `lock`, `SemaphoreSlim`, `Interlocked` or tasks. Do not use `volatile` or `Volatile.Read`/`Volatile.Write`
  "just in case" or for weakly ordered CPUs: use them only where the code relies on the order of reads or writes of different fields
  without a lock, or on a loop without calls seeing a new value, and name that order in a comment.
- Document with `<exception cref="...">` the exceptions that a caller of the public and protected API can expect and act on: the
  configuration errors of `Build()` and `Validate()`, the produce and routing errors, the invalid-state and unsupported-operation errors,
  the timeouts of the testing helpers, and Silverback's own exceptions that surface from a public member (e.g. `UnhandledMessageException`
  or `OutboxProcessingException`). Write the tag text as the condition, without "Thrown if":
  `<exception cref="TimeoutException">The timeout elapsed before the outbox was emptied.</exception>`. Put the tag on the interface or
  abstract member, which the implementations inherit through `<inheritdoc />`, and add tags to a concrete type only for what it throws in
  addition.
- Do not document `ArgumentNullException`, which the nullable annotations already express, `ObjectDisposedException`, the
  `OperationCanceledException` of a passed `CancellationToken` (except for the testing helpers that wait), the exceptions that only
  propagate from user code, Confluent.Kafka or MQTTnet, or the failures of internal invariants. State the allowed values in the `<param>`
  text instead of an `<exception>` tag (e.g. "Must be greater than zero.").
- Keep the lines within 140 characters where it reads well. It's a guideline, not a rule: wrap a longer line when wrapping makes it
  easier to read, and leave it otherwise.
- The CI `inspect` job is the check for Rider's inspections: running `inspect.ps1` locally is optional. Fix its findings, or suppress
  false positives with `[SuppressMessage("ReSharper", "<InspectionId>", Justification = "...")]`, as the surrounding code does.

## Concurrency

- Treat as concurrency-sensitive any code that reads state another thread can change, and any code that changes or relies on the
  execution context (`Activity.Current`, `SilverbackContext` or other `AsyncLocal` values, `ExecutionContext` capture, restore and flow
  suppression). For each read followed by a dependent action (check-then-act), consider another thread changing the state in between.
- Recurring hazards in this codebase:
  - Broker callbacks (delivery reports, rebalance, connection events) run on other threads, and can run synchronously on the caller's
    thread when the broker (or the mock) acknowledges before the call returns.
  - The consumer pipeline stops a message's consume activity while the subscribers of a streamed sequence may still keep it as current.
  - `Activity.Current` silently refuses a stopped activity, while `Activity.Stop` sets the previously current one back unconditionally,
    even on another thread.
  - Synchronous code that changes `Activity.Current` or another `AsyncLocal` value leaks the change to its caller, unlike an async method.
  - A long-running loop or background task started with `Task.Run` or a client library inherits the starter's execution context unless
    it's started inside `ExecutionContext.SuppressFlow()`.
  - Some existing waits run user code: the consumer stop awaits the callbacks registered on the subscribers' `CancellationToken`
    (`CancelAsync`) while it holds the start/stop semaphore, and the worker that connects and disconnects a client waits for the handlers
    of its `Initializing`, `Disconnecting` and `Disconnected` events. A feature that relies on these waits is checked against them too, not
    only against the waits it adds.
- A review of such code tries to reproduce the suspected interleavings with an experiment, instead of checking only the listed scenarios.
- Check a lifecycle fix on its sibling paths too: stop and reconnect, the client calls and the consumer's requests
  (`TriggerReconnectAsync`, error policies), Kafka and MQTT, user call and host shutdown.

## Unlikely cases

- Prefer the design that is correct by construction over one that needs special cases, or that is only correct most of the time. This
  section limits the extra code for special cases, it doesn't excuse a race.
- Beyond that, don't add code for a case that takes several independent rare events, a time window so short that production would hardly
  ever hit it, or unusual user code. A short window on a hot path, or events that share a cause, aren't rare.
- These are never unlikely cases: a single stop, reconnection, rebalance, lost partition, failed commit or slow subscriber, user code that
  throws or ignores its cancellation token, a case that the requirements name, a failure that a test showed without forcing it, and a
  security hole. In doubt, the case is ordinary.
- Report an unlikely case with its likelihood, its outcome and the cost of a fix, suggest whether to fix it, document it or drop it, and
  ask before fixing it. List the ones left unfixed in the PR description. Ask too before removing existing code or tests for such a case.
- If its outcome is severe, investigate it before suggesting anything other than a fix: reproduce it, find the cause and look for the
  smallest fix. Severe here means a message lost, skipped or corrupted, an offset or acknowledgment past an unprocessed message, a permanent
  hang, a crash, a consumer or producer that stays stopped until someone restarts it, or a failure or wrong status that nobody notices. In
  doubt, it's severe.

## Test organization

- Unit tests have one test class per production type, named `<ProductionType>Tests`, in the corresponding unit test project. Mirror the
  production type's relative folder and namespace beneath the test project's root namespace. Omit generic arity from the test class name,
  following the existing convention.
- Add coverage to the existing test class instead of introducing a separate feature- or scenario-named class. Only split unusually large
  classes into partial files when needed; retain the same class and namespace, using filenames such as `<ProductionType>Tests.Feature.cs`.
- E2E and extended integration tests may be organized by feature or use case. This exception does not apply to unit test projects,
  including unit tests that exercise several collaborating components.

## Test coverage

- The unit tests are expected to cover all the production code: new and changed code normally reaches 100% line and branch coverage.
  `tools/scripts/coverage.ps1 -ChangedSince <ref>` lists the changed lines the unit tests don't cover. Sonar reports the coverage of
  each pull request's new code, E2E tests included, except for the pull requests from forks.
- Add E2E tests where the behavior emerges from several components working together, such as the consumer pipeline, the sequences or
  the mocked brokers. The tests against a real database are E2E tests tagged `Dependency=Docker`. Add extended tests (`tests/extended`)
  only where the feedback of the real broker or client library is critical, such as rebalancing or a Confluent.Kafka or MQTTnet upgrade.
- Exclude from the coverage, with `[ExcludeFromCodeCoverage(Justification = "...")]`, only the code that no meaningful test can reach:
  e.g. a defensive catch of an exception that can't be provoked, a fallback for a future runtime change, or a race that can't be
  interleaved deterministically. Generated code is already excluded (see [Commands](#commands)).
- When covering a path would take a test that is disproportionately expensive or complex, or that would only restate the
  implementation, don't force it: point out the gap and discuss it. Never add test hooks, seams or wider visibility to the production
  code only to reach the coverage.

## Design decisions

- Record design decisions and their rationale in the GitHub issue that tracks the work, and summarize the ones that matter to readers of
  the code in the PR description.
- ADRs (`docs/adr/`) are reserved for foundational decisions that span features and are hard to reverse, surprising without context and
  the result of a real trade-off. Always ask the user before writing one.

## Git

- Write short Conventional Commits subjects, without articles or filler words: `chore: migrate solutions to slnx`, not
  `chore: migrate the solutions to the slnx format`.
- When a commit resolves a GitHub issue, end the message with a `Fixes #123` line in the body, so that the issue is linked and closed when
  the commit reaches `main`. Use `Refs #123` for a commit that only partially addresses the issue.
- Do not commit or push without the user's explicit approval, unless the user asked you to. An approval covers only the change it was
  given for, not later commits.

## Investigations and temporary files

- Prefer inline commands or the operating system's temporary directory for one-off helpers; delete any repository-local scratch files
  before finishing the task.
- Do not discard an unexplained failure merely because a retry passes.
- Investigation reports go in the git-ignored `temp/` directory. Before writing or updating one, or deciding which logs and evidence of an
  investigation to keep, read [docs/investigation-reports.md](docs/investigation-reports.md): their content, naming, evidence and cleanup.

## Architecture

The packages, their pipelines and the testing packages the E2E tests run against are described in
[docs/architecture.md](docs/architecture.md).
