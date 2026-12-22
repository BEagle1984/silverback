<#
.SYNOPSIS
    Builds and tests the working tree, and prints only the failures and the totals.

.DESCRIPTION
    Builds in Release and stops if the build fails, so that the tests never run on the binaries of an earlier build. The warnings don't
    stop it, but they fail CI. Then it runs the tests, whose projects dotnet test runs in parallel, once or repeatedly. The working tree
    is built once: don't build it in Release again while the repetitions run.

    Only one run at a time is supported in the same working tree, since a new run deletes the results of the previous one.

    A run is stopped and reported as a hang when no test finishes within the hang timeout. The exit code is 1 if the build or any run
    failed, or if no test matched the filter.

.EXAMPLE
    ./tools/scripts/test.ps1

    Runs all the tests of the main solution. The ones that need PostgreSQL need a running Docker.

.EXAMPLE
    ./tools/scripts/test.ps1 -Project Silverback.Integration.Tests.E2E -Filter "FullyQualifiedName~.ChunkingTests." -Repeat 20

    Runs the chunking E2E tests 20 times.
#>
[CmdletBinding()]
param(
    # The test filter, as dotnet test --filter takes it. All the tests if not set.
    [string] $Filter,

    # The test project: the path of its folder or file, or its name in tests/. The whole solution if not set.
    [string] $Project,

    # How many times to run the tests
    [ValidateRange(1, 1000)]
    [int] $Repeat = 1,

    # Stop a run when no test finishes within this time (e.g. 90s, 5m)
    [string] $HangTimeout = "5m"
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

Import-Module (Join-Path $PSScriptRoot "Repository.psm1") -Force

$repositoryPath = Get-RepositoryPath
$projectPath = if ($Project) { Resolve-TestProject $Project } else { "" }
$resultsPath = Join-Path $repositoryPath "TestResults" "test"
if (Test-Path -LiteralPath $resultsPath) {
    # Fails if a result is still open in another program: it would be counted in the new run
    Remove-Item -LiteralPath $resultsPath -Recurse -Force
}

$failedRuns = 0
for ($i = 1; $i -le $Repeat; $i++) {
    $run = Invoke-TestRun -SourcePath $repositoryPath -Label "run$i" -Filter $Filter -Project $projectPath -HangTimeout $HangTimeout `
        -ResultsPath $resultsPath -Configuration Release -NoBuild:($i -gt 1)

    if ($run.BuildFailed) {
        exit 1
    }

    foreach ($test in $run.Tests | Where-Object Outcome -In "Failed", "Hang") {
        Write-Host "  $($test.Outcome): $($test.Name): $($test.Message)" -ForegroundColor Red
    }

    $counts = $run.Tests | Group-Object Outcome | ForEach-Object { "$($_.Count) $($_.Name.ToLowerInvariant())" }
    $summary = if ($counts) { $counts -join ", " } else { "no test ran" }
    if ($run.Hang) {
        $summary += ", HANG (stopped after $HangTimeout without a test finishing)"
    }

    Write-Host "  $summary, exit code $($run.ExitCode)"

    if ($run.ExitCode -ne 0 -or $run.Tests.Count -eq 0) {
        $failedRuns++
        Write-Host "  Log: $($run.Log)"
    }
}

if ($failedRuns -gt 0) {
    Write-Host "$failedRuns of $Repeat runs failed." -ForegroundColor Red
    exit 1
}

Write-Host "$Repeat of $Repeat runs passed." -ForegroundColor Green
