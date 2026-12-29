<#
.SYNOPSIS
    Runs Rider's solution-wide analysis (jb inspectcode) on the main solution and fails on any warning or error.

.DESCRIPTION
    Reports the findings that Rider's solution-wide analysis window shows: the inspection warnings and errors, which the build doesn't
    report. Suggestions and hints don't count. With -Changed, only the findings in the C# files changed since the base fail it. The
    others are listed separately: a change can cause a finding in a file it doesn't touch (e.g. a member it leaves unused), but the
    finding can also predate it. The analysis itself always covers the whole solution: limiting it to the changed files saves little,
    since loading the solution takes most of the time.

    Exits with code 1 if there are findings, other than the ones that -Changed only lists. In GitHub Actions, each finding is also an
    annotation (an error, or a warning if it's only listed) and the result is added to the job summary.

.EXAMPLE
    ./tools/scripts/inspect.ps1 -Changed

    Fails only on the findings in the files changed since the release line the branch was cut from (origin/main or
    origin/release/<major>.x), and lists the others.
#>
[CmdletBinding()]
param(
    # Fail only on the findings in the C# files changed since the base (committed, staged, unstaged or untracked) and list the others
    [switch] $Changed,

    # The base of -Changed: the merge base of HEAD and this ref. By default, the closest of origin/main and origin/release/*.
    [string] $Base,

    # The build configuration, which the inspections read the generated sources from
    [string] $Configuration = "Debug",

    # Don't build the solution first: it must be built already, in the same configuration
    [switch] $NoBuild,

    # Write the result as Markdown to this file too. The file isn't written if the inspection fails to run.
    [string] $ReportPath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

Import-Module (Join-Path $PSScriptRoot "Repository.psm1") -Force

$repositoryPath = Get-RepositoryPath

$changedFiles = $null
if ($Changed) {
    $changedFiles = [Collections.Generic.HashSet[string]]::new(
        [string[]] @(Get-ChangedFile -Base $Base -Pathspec "*.cs"),
        [StringComparer]::OrdinalIgnoreCase)

    Write-Host "Inspecting the solution: only the findings in the $($changedFiles.Count) changed C# files fail the inspection."
}

$sarifPath = Join-Path ([IO.Path]::GetTempPath()) "silverback-inspect-$([Guid]::NewGuid().ToString('N')).sarif"
$inspectArguments = @(
    "jb", "inspectcode", (Join-Path $repositoryPath "Silverback.slnx"),
    "--severity=WARNING",
    "--format=Sarif",
    "--output=$sarifPath",
    "--verbosity=ERROR",
    "--properties:Configuration=$Configuration"
)
if ($NoBuild) {
    $inspectArguments += "--no-build"
}

Push-Location $repositoryPath
try {
    # The tool manifest is found from the current folder
    Invoke-Native dotnet tool restore | Out-Null

    & dotnet @inspectArguments
    if ($LASTEXITCODE -ne 0) {
        throw "jb inspectcode failed with exit code $LASTEXITCODE."
    }

    $report = Get-Content -LiteralPath $sarifPath -Raw | ConvertFrom-Json
}
finally {
    Pop-Location
    Remove-Item -LiteralPath $sarifPath -Force -ErrorAction SilentlyContinue
}

$findings = @(
    foreach ($run in $report.runs) {
        foreach ($result in $run.results) {
            # Suppressed in the code (e.g. with [SuppressMessage]) or in the settings
            if ($result.PSObject.Properties["suppressions"] -and @($result.suppressions).Count -gt 0) {
                continue
            }

            $location = $result.locations[0].physicalLocation
            # Relative to the solution folder, unless the file is outside it
            $path = [Uri]::UnescapeDataString($location.artifactLocation.uri)
            if ($path.StartsWith("file:", [StringComparison]::OrdinalIgnoreCase)) {
                $path = [IO.Path]::GetRelativePath($repositoryPath, ([Uri]$location.artifactLocation.uri).LocalPath)
            }

            $path = $path.Replace('\', '/')

            [pscustomobject] @{
                Path = $path
                Line = if ($location.PSObject.Properties["region"]) { [int]$location.region.startLine } else { 1 }
                Rule = $result.ruleId
                Level = $result.level
                Message = $result.message.text
                Blocking = $null -eq $changedFiles -or $changedFiles.Contains($path)
            }
        }
    }
)

$blockingFindings = @($findings | Where-Object Blocking | Sort-Object Path, Line)
$otherFindings = @($findings | Where-Object { -not $_.Blocking } | Sort-Object Path, Line)

function Write-Finding {
    param(
        [object[]] $Findings,
        [string] $AnnotationLevel
    )

    foreach ($finding in $Findings) {
        Write-Host "$($finding.Path):$($finding.Line): $($finding.Level) $($finding.Rule): $($finding.Message)"
        Write-GitHubAnnotation -Level $AnnotationLevel -Path $finding.Path -Line $finding.Line -Title "Inspection $($finding.Rule)" `
            -Message $finding.Message
    }
}

function ConvertTo-FindingTable {
    param([object[]] $Findings)

    "| Location | Inspection | Message |"
    "|---|---|---|"
    foreach ($finding in $Findings) {
        $cells = @("$($finding.Path):$($finding.Line)", $finding.Rule, $finding.Message) | ForEach-Object { ConvertTo-MarkdownCode $_ }
        "| $($cells -join ' | ') |"
    }
}

$suppression = '[SuppressMessage("ReSharper", "<InspectionId>", Justification = "...")]'
$scope = if ($Changed) { " in the changed C# files" } else { "" }

$markdown = @(
    "## Inspection"
    ""
    if ($blockingFindings.Count -eq 0) {
        ":white_check_mark: No findings$scope."
    }
    else {
        ":x: Findings${scope}: $($blockingFindings.Count). Fix them, or suppress the false positives with ``$suppression``."
    }

    # Before the tables, since the comment on the pull request truncates a long report
    if ($otherFindings.Count -gt 0) {
        ""
        ":warning: Findings in other files (not blocking): $($otherFindings.Count). The change may have caused them, and the nightly " +
            "inspection fails on them once merged."
    }

    if ($blockingFindings.Count -gt 0) {
        ""
        ConvertTo-FindingTable $blockingFindings
    }

    if ($otherFindings.Count -gt 0) {
        ""
        "### Other files (not blocking)"
        ""
        ConvertTo-FindingTable $otherFindings
    }
) -join "`n"

Write-MarkdownReport -Path $ReportPath -Markdown $markdown

if ($otherFindings.Count -gt 0) {
    Write-Host "Findings in the other files (not blocking): $($otherFindings.Count)." -ForegroundColor Yellow
    Write-Finding -Findings $otherFindings -AnnotationLevel warning
}

if ($blockingFindings.Count -eq 0) {
    Write-Host "No inspection findings$scope." -ForegroundColor Green
    exit 0
}

Write-Finding -Findings $blockingFindings -AnnotationLevel error
Write-Host "$($blockingFindings.Count) inspection findings$scope. Fix them, or suppress the false positives with $suppression." `
    -ForegroundColor Red
exit 1
