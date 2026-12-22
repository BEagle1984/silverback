# Release Lines and Dependency Updates

How the major versions are developed side by side, and how their dependencies are kept up to date.

## Release lines

- Each major version is a release line. `main` holds the current major and keeps shipping its fixes, small features and client
  upgrades until the next major's GA. The next major is developed in parallel on a `release/<major>.x` branch (e.g. `release/6.x`
  while `main` is on 5.x), cut from a release tag of `main` and never rewritten: no force-push and no rebase onto `main`.
- At the next major's GA the branches are swapped by renaming them on GitHub (e.g. `main` to `release/5.x` and `release/6.x` to
  `main`), then the new `main` is made the default branch, since a renamed default branch stays the default: the schedules,
  Renovate's `$default` and new PRs follow it. The previous line is frozen, which includes excluding it from Renovate's
  `baseBranchPatterns`. The swap waits until no release is in progress, since a release opens its release date PR against the branch
  it found when it started.
- `release-date/<version>` branches are the release workflow's release date PRs, not release lines.
- A review compares the change with the merge base of the PR's target line, e.g. `git merge-base HEAD origin/release/6.x` for the
  next major.

## Forward-ports

- Changes to `main` reach the next major's line as forward-ports: `git cherry-pick -x` batches, at each release of `main` (stable or
  prerelease), or earlier when a change touches code being refactored on the next major.
- The forward-port PR lists the skipped commits with the reason.
- Renovate commits are never forward-ported, since Renovate opens its own PRs on each line.

## Release notes of the next major

The next major's release notes (e.g. `site/changelog/600.md`) live only on its line, with one section per prerelease (e.g.
`## [6.0.0-alpha.2]`, what changed since the previous one), consolidated into a single section with the breaking changes and the
migration notes at GA. How to write the entries is in [release-notes.md](release-notes.md).

## Dependency updates

Renovate opens the update PRs, configured in `.github/renovate.json5`.

- The runtime-aligned packages (Microsoft.Extensions.*, EF Core, System.Text.Json and so on, plus Serilog.Extensions.*) and the
  SDK-aligned ones (the SDK in `global.json`, NetAnalyzers, SourceLink) are held on .NET 10. The next runtime jump goes straight to
  the next LTS, with no STS in between, and lifts these holds in the same change: run the `upgrade-dotnet` skill (in
  `.claude/skills`).
- A Confluent or MQTTnet PR needs the `update-confluent-kafka` or `update-mqttnet` skill run on top of it. A Confluent or MQTTnet
  upgrade gets its skill run on each line, with each line's own changelog entry.
- Renovate reads its configuration only from the default branch, for all the release lines: a hold lifted on another line takes effect
  only once that line becomes the default, unless the default branch's configuration changes too.
