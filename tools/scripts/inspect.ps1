<#
.SYNOPSIS
    Runs Rider's solution-wide analysis (jb inspectcode) on the main solution and fails on any warning or error.

.DESCRIPTION
    Reports the findings that Rider's solution-wide analysis window shows: the inspection warnings and errors, which the build doesn't
    report. Suggestions and hints don't count. With -Changed, only the findings in the C# files changed since the base are reported,
    so that a finding that predates the change (e.g. one that a newer jb version reports) doesn't fail it. The analysis itself always
    covers the whole solution: limiting it to the changed files saves little, since loading the solution takes most of the time.

    Exits with code 1 if there are findings. In GitHub Actions, each finding is also an error annotation and the result is added to
    the job summary.

.EXAMPLE
    ./tools/scripts/inspect.ps1 -Changed

    Inspects the files changed since the release line the branch was cut from (origin/main or origin/release/<major>.x).
#>
[CmdletBinding()]
param(
    # Report only the findings in the C# files changed since the base: committed, staged, unstaged or untracked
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
    if ($changedFiles.Count -eq 0) {
        Write-Host "No C# file changed since $(if ($Base) { $Base } else { Get-DefaultBase })."
        Write-MarkdownReport -Path $ReportPath -Markdown "## Inspection`n`n:white_check_mark: No C# file changed."
        exit 0
    }

    Write-Host "Inspecting the solution and reporting the findings in $($changedFiles.Count) changed C# files."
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
            if ($null -ne $changedFiles -and -not $changedFiles.Contains($path)) {
                continue
            }

            [pscustomobject] @{
                Path = $path
                Line = if ($location.PSObject.Properties["region"]) { [int]$location.region.startLine } else { 1 }
                Rule = $result.ruleId
                Level = $result.level
                Message = $result.message.text
            }
        }
    }
)

if ($findings.Count -eq 0) {
    Write-Host "No inspection findings." -ForegroundColor Green
    Write-MarkdownReport -Path $ReportPath -Markdown "## Inspection`n`n:white_check_mark: No findings."
    exit 0
}

$suppression = '[SuppressMessage("ReSharper", "<InspectionId>", Justification = "...")]'
$markdown = [Text.StringBuilder]::new()
$markdown.AppendLine("## Inspection").AppendLine() | Out-Null
$markdown.AppendLine(":x: Findings: $($findings.Count). Fix them, or suppress the false positives with ``$suppression``.") | Out-Null
$markdown.AppendLine().AppendLine("| Location | Inspection | Message |").AppendLine("|---|---|---|") | Out-Null

foreach ($finding in $findings | Sort-Object Path, Line) {
    Write-Host "$($finding.Path):$($finding.Line): $($finding.Level) $($finding.Rule): $($finding.Message)"
    Write-GitHubAnnotation -Level error -Path $finding.Path -Line $finding.Line -Title "Inspection $($finding.Rule)" `
        -Message $finding.Message

    $cells = @("$($finding.Path):$($finding.Line)", $finding.Rule, $finding.Message) | ForEach-Object { ConvertTo-MarkdownCode $_ }
    $markdown.AppendLine("| $($cells -join ' | ') |") | Out-Null
}

Write-MarkdownReport -Path $ReportPath -Markdown $markdown.ToString()
Write-Host "$($findings.Count) inspection findings. Fix them, or suppress the false positives with $suppression." -ForegroundColor Red
exit 1
