<#
.SYNOPSIS
    Builds and tests the main solution with coverage, then generates and opens an HTML report.

.DESCRIPTION
    The tests that need Docker (PostgreSQL) start their own containers, so Docker must be running, unless -UnitOnly or -ChangedSince
    leaves out the E2E tests.

    With -ChangedSince, no HTML report is generated: the script lists the src lines changed since the ref that the unit tests don't
    cover, and the changed lines with uncovered branches.

.EXAMPLE
    ./tools/scripts/coverage.ps1 -ChangedSince origin/main

    Lists the changed lines that the unit tests don't cover, comparing the working tree with its merge base with origin/main.
#>
[CmdletBinding()]
param(
    # Leave out the E2E tests, to show what the unit tests alone cover
    [switch] $UnitOnly,

    # Run the unit tests only and report the uncovered lines and branches among the src lines changed since the merge base of HEAD
    # and this ref (committed, staged, unstaged or untracked)
    [string] $ChangedSince
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

Import-Module (Join-Path $PSScriptRoot "Repository.psm1") -Force

$repositoryPath = Get-RepositoryPath
$resultsPath = Join-Path $repositoryPath "TestResults" "coverage"

# Keep the coverlet options in sync with .github/workflows/sonar.yml
$coverletOptions = @(
    "--coverlet",
    "--coverlet-output-format", "opencover",
    "--coverlet-exclude", "[xunit.*]*",
    "--coverlet-exclude", "[Silverback.Tests.*]*",
    "--coverlet-exclude", "[*]*.Migrations.*",
    "--coverlet-exclude-by-attribute", "GeneratedCodeAttribute",
    "--coverlet-skip-auto-props",
    "--coverlet-exclude-assemblies-without-sources", "MissingAll"
)

function Add-CoveragePoint {
    # A point is covered if any test project covers it: the same source file is in the report of each test project that runs it
    param(
        [hashtable] $Points,
        [string] $Key,
        [pscustomobject] $Point
    )

    if (-not $Points.ContainsKey($Key)) {
        $Points[$Key] = $Point
    }
    elseif ($Point.Covered) {
        $Points[$Key].Covered = $true
    }
}

function Add-ModuleCoverage {
    # Adds the files of a module of a coverage report, and the sequence points and the branches of its changed lines
    param(
        [pscustomobject] $Coverage,
        [Xml.XmlElement] $Module,
        [Collections.Generic.Dictionary[string, Collections.Generic.HashSet[int]]] $ChangedLines
    )

    $paths = @{}
    foreach ($file in $Module.SelectNodes("Files/File")) {
        $paths[$file.uid] = [IO.Path]::GetRelativePath($repositoryPath, $file.fullPath).Replace('\', '/')
        [void] $Coverage.Files.Add($paths[$file.uid])
    }

    foreach ($point in $Module.SelectNodes("Classes/Class/Methods/Method/SequencePoints/SequencePoint")) {
        $path = $paths[$point.fileid]
        if ($path -and $ChangedLines.ContainsKey($path)) {
            $key = "$path|$($point.sl)|$($point.sc)|$($point.el)|$($point.ec)"
            Add-CoveragePoint $Coverage.SequencePoints $key ([pscustomobject] @{
                Path = $path
                StartLine = [int]$point.sl
                EndLine = [int]$point.el
                Covered = [int]$point.vc -gt 0
            })
        }
    }

    foreach ($point in $Module.SelectNodes("Classes/Class/Methods/Method/BranchPoints/BranchPoint")) {
        $path = $paths[$point.fileid]
        if ($path -and $ChangedLines.ContainsKey($path) -and $ChangedLines[$path].Contains([int]$point.sl)) {
            $key = "$path|$($point.sl)|$($point.offset)|$($point.offsetend)|$($point.path)"
            Add-CoveragePoint $Coverage.Branches $key ([pscustomobject] @{
                Path = $path
                Line = [int]$point.sl
                Covered = [int]$point.vc -gt 0
            })
        }
    }
}

function Read-ChangedLinesCoverage {
    # Reads the sequence points and the branches of the changed lines from the coverage reports of all the test projects
    param([Collections.Generic.Dictionary[string, Collections.Generic.HashSet[int]]] $ChangedLines)

    $reportFiles = @(Get-ChildItem -Path $resultsPath -Filter "*.opencover.*.xml" -Recurse -File -ErrorAction SilentlyContinue)
    if ($reportFiles.Count -eq 0) {
        throw "No coverage report found in $resultsPath."
    }

    $coverage = [pscustomobject] @{ SequencePoints = @{}; Branches = @{}; Files = [Collections.Generic.HashSet[string]]::new() }
    foreach ($reportFile in $reportFiles) {
        [xml] $report = Get-Content -LiteralPath $reportFile.FullName -Raw
        foreach ($module in $report.SelectNodes("/CoverageSession/Modules/Module")) {
            Add-ModuleCoverage $coverage $module $ChangedLines
        }
    }

    return $coverage
}

function Write-ChangedLinesCoverage {
    param(
        [string] $Base,
        [Collections.Generic.Dictionary[string, Collections.Generic.HashSet[int]]] $ChangedLines
    )

    $coverage = Read-ChangedLinesCoverage $changedLines

    # A changed line is coverable if a sequence point spans it, and uncovered if any of those sequence points is
    $uncoveredByLine = @{}
    foreach ($point in $coverage.SequencePoints.Values) {
        foreach ($line in $point.StartLine..$point.EndLine | Where-Object { $changedLines[$point.Path].Contains($_) }) {
            $key = "$($point.Path)|$line"
            $uncoveredByLine[$key] = ($uncoveredByLine.ContainsKey($key) -and $uncoveredByLine[$key]) -or -not $point.Covered
        }
    }

    $issues = @(
        $uncoveredByLine.Keys | Where-Object { $uncoveredByLine[$_] } | ForEach-Object {
            $path, $line = $_.Split('|')
            [pscustomobject] @{ Path = $path; Line = [int]$line; Text = "not covered" }
        }

        $coverage.Branches.Values | Group-Object { "$($_.Path)|$($_.Line)" } | ForEach-Object {
            $uncovered = @($_.Group | Where-Object { -not $_.Covered }).Count
            if ($uncovered -gt 0) {
                $path, $line = $_.Name.Split('|')
                [pscustomobject] @{ Path = $path; Line = [int]$line; Text = "$uncovered of $($_.Count) branches not covered" }
            }
        }
    )

    $uncoveredLineCount = @($uncoveredByLine.Values | Where-Object { $_ }).Count
    $uncoveredBranchCount = @($coverage.Branches.Values | Where-Object { -not $_.Covered }).Count

    Write-Host ""
    Write-Host "Unit test coverage of the src lines changed since $Base"
    Write-Host "  Lines:    $($uncoveredByLine.Count - $uncoveredLineCount) of $($uncoveredByLine.Count) covered"
    Write-Host "  Branches: $($coverage.Branches.Count - $uncoveredBranchCount) of $($coverage.Branches.Count) covered"

    # A file that no test run loaded has no coverage data, like an interface without code
    $unreportedFiles = @($changedLines.Keys | Where-Object { -not $coverage.Files.Contains($_) } | Sort-Object)
    if ($unreportedFiles.Count -gt 0) {
        Write-Host "  Not in any coverage report:"
        foreach ($path in $unreportedFiles) {
            Write-Host "    $path"
        }
    }

    if ($issues.Count -eq 0) {
        Write-Host "All the changed lines and branches are covered." -ForegroundColor Green
        return
    }

    Write-Host ""
    foreach ($issue in $issues | Sort-Object Path, Line, Text) {
        Write-Host "$($issue.Path):$($issue.Line): $($issue.Text)" -ForegroundColor Yellow
    }
}

if ($ChangedSince) {
    $changedLines = Get-ChangedLine -Base $ChangedSince -Pathspec "src/*.cs"
    if ($changedLines.Count -eq 0) {
        Write-Host "No src C# file changed since $ChangedSince."
        exit 0
    }
}

Push-Location $repositoryPath
try {
    # The E2E project has no test left by the filter and returns exit code 8
    $filterOptions = @()
    if ($UnitOnly -or $ChangedSince) {
        $filterOptions = @("--filter", "FullyQualifiedName!~Silverback.Tests.Integration.E2E", "--ignore-exit-code", "8")
    }

    Invoke-Native dotnet build Silverback.slnx --configuration Release

    # The coverage reports have a timestamp in their name, so remove those of the previous runs
    Remove-Item -Recurse -Force $resultsPath -ErrorAction SilentlyContinue

    $testArguments = @(
        "--solution", "Silverback.slnx",
        "--no-build",
        "--no-restore",
        "--configuration", "Release",
        "--report-trx",
        "--results-directory", $resultsPath,
        "--results-directory-layout", "per-module"
    )
    & dotnet test @testArguments @filterOptions @coverletOptions
    $testExitCode = $LASTEXITCODE

    if ($ChangedSince) {
        Write-ChangedLinesCoverage $ChangedSince $changedLines
    }
    else {
        Invoke-Native dotnet tool restore | Out-Null
        $reportArguments = @(
            "-reports:TestResults/coverage/**/*.opencover.*.xml",
            "-targetdir:coveragereport",
            "-filefilters:-*LoggerMessage.g.cs",
            "-reporttypes:HTMLInline"
        )
        Invoke-Native dotnet tool run reportgenerator @reportArguments
        Invoke-Item ./coveragereport/index.htm
    }

    if ($testExitCode -ne 0) {
        Write-Host "Some tests failed (exit code $testExitCode)." -ForegroundColor Red
        exit $testExitCode
    }
}
finally {
    Pop-Location
}
