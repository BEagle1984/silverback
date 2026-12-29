# Scripts

The development and release scripts of the repository, in PowerShell 7 (`pwsh`). They can run from any folder and find the
repository from their own location. All but `pack.ps1` and `release.ps1` describe their parameters in their help:
`Get-Help <script> -Detailed`.

| Script                                         | Purpose                                                                           |
|------------------------------------------------|-----------------------------------------------------------------------------------|
| [test.ps1](test.ps1)                           | Build and test the working tree, once or repeatedly, and print only the failures  |
| [coverage.ps1](coverage.ps1)                   | Test with coverage and open the report, or list the uncovered changed lines       |
| [inspect.ps1](inspect.ps1)                     | Report Rider's inspection warnings and errors, which the build doesn't report     |
| [line-length.ps1](line-length.ps1)             | List the C# lines over the 140-character guideline                                |
| [compare-with-base.ps1](compare-with-base.ps1) | Run the same tests on a base commit and on the working tree, each in its own copy |
| [stress-compare.ps1](stress-compare.ps1)       | Run the message-loss stress test on a base commit and on the working tree         |
| [pack.ps1](pack.ps1)                           | Build the packages into `nuget/`, the local package source                        |
| [release.ps1](release.ps1)                     | Tag a release line's commit with its version, which starts the release workflow   |

[Repository.psm1](Repository.psm1) holds the helpers they share. The scripts that serve a single part of the repository stay next to
it: the documentation site's in `site/`, the workflows' own in `.github/scripts/` and the benchmark scaffolding in
`tests/extended/`.

`-Changed` (`inspect.ps1`, `line-length.ps1`) and `-ChangedSince <ref>` (`coverage.ps1`) look at the working tree's changes
(committed, staged, unstaged and untracked) since its merge base with the base. `-Base` defaults to the release line the branch was cut
from (`origin/main` or `origin/release/<major>.x`), while `-ChangedSince` takes the ref explicitly.

## Usage

```powershell
# Tests: all of them (needs Docker), or some of them repeatedly
./tools/scripts/test.ps1
./tools/scripts/test.ps1 -Project Silverback.Integration.Tests.E2E -Filter "FullyQualifiedName~.ChunkingTests." -Repeat 20

# Coverage: unit and E2E tests (needs Docker), the unit tests alone, or the changed src lines the unit tests don't cover
./tools/scripts/coverage.ps1
./tools/scripts/coverage.ps1 -UnitOnly
./tools/scripts/coverage.ps1 -ChangedSince origin/main

# Inspections, failing on any finding (as the nightly run does), or only on the ones in the changed files (as the pull requests do)
./tools/scripts/inspect.ps1
./tools/scripts/inspect.ps1 -Changed

# Long lines among the changed ones (CI lists them as warnings on pull requests), or in all the C# files
./tools/scripts/line-length.ps1 -Changed
./tools/scripts/line-length.ps1

# The same tests on the base and on the working tree, optionally with a throwaway test added to both
./tools/scripts/compare-with-base.ps1 -Base origin/main -Project Silverback.Integration.Tests.E2E -Filter "FullyQualifiedName~Batch"
./tools/scripts/compare-with-base.ps1 -Base origin/main -Project Silverback.Integration.Tests.E2E `
    -Filter "FullyQualifiedName~ReproTests" -Extra $env:TEMP/ReproTests.cs

# The randomized message-loss stress test, for the changes to the consume path or the client lifecycle
./tools/scripts/stress-compare.ps1 -Base origin/main -Rounds 500 -Seed 0 -Broker both

# Packages and releases
./tools/scripts/pack.ps1
./tools/scripts/release.ps1
```

`stress-compare.ps1` runs [stress/MessageLossStress.cs](stress/MessageLossStress.cs), added to the E2E project of both copies. It uses
only the API that the current major and the next one share, so that it runs on both release lines. The same seeds run the same
scenarios on both versions, up to the timing: a few differences between them are noise, a trend isn't.

`release.ps1` runs on the release line's branch, clean and in sync with `origin`: see the Releasing section of the
[README](../../README.md#releasing).
