<#
.SYNOPSIS
    Runs the same tests on the base and on the working tree, each in its own copy, and prints both results side by side.

.DESCRIPTION
    Extracts the base (a commit) and a snapshot of the working tree (staged, unstaged and untracked files included, the ignored ones
    excluded) into separate folders under the temporary directory, builds each one and runs the tests matching the filter in it. The
    working tree itself is never touched, so other work can go on while the comparison runs. Only the main solution's sources are
    copied: the website, the samples and the extended solution are left out.

    A run is stopped and reported as a hang when no test finishes within the hang timeout.

    -Extra copies throwaway files (e.g. a test written to reproduce a scenario) into both copies: a file inside the repository keeps
    its relative path, a file outside it or ignored by Git goes to the folder of the test project.

.EXAMPLE
    ./tools/scripts/compare-with-base.ps1 -Base origin/main -Project Silverback.Integration.Tests.E2E -Filter "FullyQualifiedName~Batch"

.EXAMPLE
    ./tools/scripts/compare-with-base.ps1 -Base origin/main -Project Silverback.Integration.Tests.E2E `
        -Filter "FullyQualifiedName~ReproTests" -Extra $env:TEMP/ReproTests.cs
#>
[CmdletBinding()]
param(
    # The commit to compare with, e.g. origin/main or the merge base of the change
    [Parameter(Mandatory)]
    [string] $Base,

    # The test filter, as dotnet test --filter takes it
    [Parameter(Mandatory)]
    [string] $Filter,

    # The test project: the path of its folder or file, or its name in tests/. The whole solution if not set.
    [string] $Project,

    # The files to add to both copies
    [string[]] $Extra = @(),

    # Stop a run when no test finishes within this time (e.g. 90s, 5m)
    [string] $HangTimeout = "5m",

    # Keep the copies (with their build output) instead of deleting them at the end
    [switch] $Keep
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

Import-Module (Join-Path $PSScriptRoot "Repository.psm1") -Force

$repositoryPath = Get-RepositoryPath
$projectPath = if ($Project) { Resolve-TestProject $Project } else { "" }

function Copy-ExtraFile {
    param([string] $SourcePath)

    foreach ($file in $Extra) {
        $fullPath = (Resolve-Path -LiteralPath $file).Path
        $relativePath = [IO.Path]::GetRelativePath($repositoryPath, $fullPath)

        # An ignored file (e.g. in temp/) would be left out of the build, like a file outside the repository
        $isOutside = $relativePath.StartsWith("..") -or [IO.Path]::IsPathRooted($relativePath)
        if (-not $isOutside) {
            & git -C $repositoryPath check-ignore --quiet --no-index -- $relativePath
            $isOutside = $LASTEXITCODE -eq 0
        }

        if ($isOutside) {
            if (-not $projectPath) {
                throw "-Extra '$file' is outside the repository, so -Project must say where it goes."
            }

            $relativePath = Join-Path (Split-Path $projectPath -Parent) (Split-Path $fullPath -Leaf)
        }

        $destination = Join-Path $SourcePath $relativePath
        New-Item -ItemType Directory -Path (Split-Path $destination -Parent) -Force | Out-Null
        Copy-Item -LiteralPath $fullPath -Destination $destination -Force
    }
}

function Get-RunSummary {
    param([pscustomobject] $Run)

    if ($Run.BuildFailed) {
        return "build failed"
    }

    $counts = $Run.Tests | Group-Object Outcome | ForEach-Object { "$($_.Count) $($_.Name.ToLowerInvariant())" }
    $summary = if ($counts) { $counts -join ", " } else { "no test ran" }
    if ($Run.Hang) {
        $summary += ", HANG (stopped after $HangTimeout without a test finishing)"
    }

    return "$summary, exit code $($Run.ExitCode)"
}

function Write-Comparison {
    param([pscustomobject] $BaseRun, [pscustomobject] $ChangeRun)

    Write-Host ""
    Write-Host "base:   $(Get-RunSummary $BaseRun)"
    Write-Host "change: $(Get-RunSummary $ChangeRun)"

    $names = @($BaseRun.Tests + $ChangeRun.Tests | ForEach-Object Name | Sort-Object -Unique)
    $rows = foreach ($name in $names) {
        $baseTest = $BaseRun.Tests | Where-Object Name -EQ $name | Select-Object -First 1
        $changeTest = $ChangeRun.Tests | Where-Object Name -EQ $name | Select-Object -First 1
        [pscustomobject] @{
            Test = $name
            Base = if ($baseTest) { $baseTest.Outcome } else { "-" }
            Change = if ($changeTest) { $changeTest.Outcome } else { "-" }
            Message = if ($changeTest -and $changeTest.Message) { $changeTest.Message } elseif ($baseTest) { $baseTest.Message } else { "" }
        }
    }

    $interesting = @($rows | Where-Object { $_.Base -ne $_.Change -or $_.Base -ne "Passed" })
    if ($interesting.Count -gt 0) {
        Write-Host ""
        Write-Host "Tests that differ or didn't pass on both:"
        $interesting | Format-Table -AutoSize -Wrap Test, Base, Change, Message | Out-String -Width 200 | Write-Host
    }
    elseif ($names.Count -gt 0) {
        Write-Host ""
        Write-Host "All $($names.Count) tests passed on both." -ForegroundColor Green
    }

    Write-Host "Logs: $($BaseRun.Log), $($ChangeRun.Log)"
}

Write-Host "Filter: $Filter$(if ($projectPath) { " in $projectPath" })"

$comparison = $null
try {
    $comparison = New-ComparisonCopy -Base $Base -Name "compare"
    $runs = foreach ($copy in $comparison.Copies) {
        Copy-ExtraFile $copy.Path
        Invoke-TestRun -SourcePath $copy.Path -Label $copy.Label -Filter $Filter -Project $projectPath -HangTimeout $HangTimeout `
            -ResultsPath (Join-Path $comparison.WorkPath "results")
    }

    Write-Comparison @runs
}
finally {
    Remove-ComparisonCopy $comparison -Keep:$Keep
}
