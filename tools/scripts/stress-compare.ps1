<#
.SYNOPSIS
    Runs the randomized message-loss stress test on the base and on the working tree with the same seeds and compares the outcomes.

.DESCRIPTION
    Adds stress/MessageLossStress.cs to the E2E test project of two copies of the sources, the base and a snapshot of the working
    tree (see compare-with-base.ps1), and runs it on each, for each broker. Each round of the test consumes 30 messages on the mocked
    broker while random lifecycle calls (start, stop, reconnect, disconnect, connection loss) run concurrently, then recovers as an
    application would and checks that every message was processed. Its seed decides the scenario, so the same seed runs the same
    scenario on both versions, up to the timing.

    The outcomes of a round are: ok, LOST or stuck (some messages never processed), HANG <operation> (a call that didn't complete
    within its timeout) and ERROR (an unexpected exception). The summary counts them per version and broker, per consumer mode, and
    lists the seeds whose outcome differs.

    It's a manual check, not a CI test: it can't prove that no message is ever lost, and "LOST or stuck" doesn't tell a lost message
    from a stuck consumer. The losses by design aren't exercised (MQTT without a persistent session, a subscriber leaving a batch
    early on purpose while nothing stops).

.EXAMPLE
    ./tools/scripts/stress-compare.ps1 -Base origin/main -Rounds 500 -Seed 1000
#>
[CmdletBinding()]
param(
    # The commit to compare with, e.g. origin/main or the merge base of the change
    [Parameter(Mandatory)]
    [string] $Base,

    # The rounds per version and broker
    [int] $Rounds = 400,

    # The seed of the first round: the rounds use the seeds from it on
    [int] $Seed = 0,

    [ValidateSet("kafka", "mqtt", "both")]
    [string] $Broker = "both",

    # The rounds run concurrently
    [int] $Parallelism = 24,

    # Stop a run that takes longer than this (e.g. 30m): all the rounds are a single test, so the timeout covers them all
    [string] $HangTimeout = "30m",

    # Keep the copies (with their build output) instead of deleting them at the end
    [switch] $Keep
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

Import-Module (Join-Path $PSScriptRoot "Repository.psm1") -Force

$projectPath = "tests/Silverback.Integration.Tests.E2E/Silverback.Integration.Tests.E2E.csproj"
$brokers = if ($Broker -eq "both") { @("kafka", "mqtt") } else { @($Broker) }
$settings = [ordered] @{
    SILVERBACK_STRESS_ROUNDS = $Rounds
    SILVERBACK_STRESS_SEED = $Seed
    SILVERBACK_STRESS_PARALLELISM = $Parallelism
    SILVERBACK_STRESS_BROKER = $null
    SILVERBACK_STRESS_OUTPUT = $null
}

function Read-StressOutput {
    # Reads the rounds from the test's output: "seed <n>: <outcome>[|<outcome>] :: <mode> [<plan>] [<plan>] [missing <ids>]"
    param([string] $Path)

    if (-not (Test-Path -LiteralPath $Path)) {
        return $null
    }

    return @(
        foreach ($line in Get-Content -LiteralPath $Path) {
            if ($line -match '^seed (-?\d+): (.*?) :: (\S+)') {
                [pscustomobject] @{ Seed = [int]$Matches[1]; Outcome = $Matches[2]; Mode = $Matches[3].Split('+')[0] }
            }
        }
    )
}

function Write-VersionSummary {
    param([string] $Version, [pscustomobject] $Result)

    if ($null -eq $Result.Rounds) {
        $reason = if ($Result.Run.Hang) { "the run hung" } else { "exit code $($Result.Run.ExitCode)" }
        Write-Host "${Version}: no output ($reason), see $($Result.Run.Log)" -ForegroundColor Red
        return
    }

    $outcomes = $Result.Rounds | ForEach-Object { $_.Outcome.Split('|') } | Group-Object | Sort-Object Name
    Write-Host "${Version}: $(($outcomes | ForEach-Object { "$($_.Count) $($_.Name)" }) -join ', ')"

    $failedByMode = $Result.Rounds | Where-Object Outcome -NE "ok" | Group-Object Mode | Sort-Object Name
    foreach ($mode in $failedByMode) {
        $modeOutcomes = $mode.Group | ForEach-Object { $_.Outcome.Split('|') } | Group-Object
        Write-Host "  $($mode.Name): $(($modeOutcomes | ForEach-Object { "$($_.Count) $($_.Name)" }) -join ', ')"
    }
}

function Write-Difference {
    param([pscustomobject] $BaseResult, [pscustomobject] $ChangeResult)

    if ($null -eq $BaseResult.Rounds -or $null -eq $ChangeResult.Rounds) {
        return
    }

    $baseOutcomes = @{}
    foreach ($round in $BaseResult.Rounds) {
        $baseOutcomes[$round.Seed] = $round.Outcome
    }

    $differences = @(
        $ChangeResult.Rounds |
            Where-Object { $baseOutcomes.ContainsKey($_.Seed) -and $baseOutcomes[$_.Seed] -ne $_.Outcome } |
            Sort-Object Seed |
            ForEach-Object { [pscustomobject] @{ Seed = $_.Seed; Mode = $_.Mode; Base = $baseOutcomes[$_.Seed]; Change = $_.Outcome } }
    )

    if ($differences.Count -eq 0) {
        Write-Host "Same outcome for every seed."
        return
    }

    Write-Host "Seeds with different outcomes ($($differences.Count)):"
    $differences | Format-Table -AutoSize Seed, Mode, Base, Change | Out-String -Width 200 | Write-Host
}

Write-Host "$Rounds rounds per version and broker from seed $Seed, $Parallelism in parallel, on $($brokers -join ' and ')"

$results = @{}
$previousEnvironment = @{}
foreach ($variable in $settings.Keys) {
    $previousEnvironment[$variable] = [Environment]::GetEnvironmentVariable($variable)
}

$comparison = $null
try {
    $comparison = New-ComparisonCopy -Base $Base -Name "stress"

    foreach ($copy in $comparison.Copies) {
        $stressTestDestination = Join-Path $copy.Path (Split-Path $projectPath -Parent)
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot "stress" "MessageLossStress.cs") -Destination $stressTestDestination

        foreach ($brokerName in $brokers) {
            $label = "$($copy.Label)-$brokerName"
            $settings.SILVERBACK_STRESS_BROKER = $brokerName
            $settings.SILVERBACK_STRESS_OUTPUT = Join-Path $comparison.WorkPath "$label.txt"
            foreach ($variable in $settings.Keys) {
                [Environment]::SetEnvironmentVariable($variable, [string]$settings[$variable])
            }

            # The second broker's run finds the build up to date
            $run = Invoke-TestRun -SourcePath $copy.Path -Label $label -Filter "FullyQualifiedName~MessageLossStress" `
                -Project $projectPath -HangTimeout $HangTimeout -ResultsPath (Join-Path $comparison.WorkPath "results")
            if ($run.BuildFailed) {
                throw "The $($copy.Label) build failed, see $($run.Log)."
            }

            $results[$label] = [pscustomobject] @{ Run = $run; Rounds = Read-StressOutput $settings.SILVERBACK_STRESS_OUTPUT }
        }
    }
}
finally {
    foreach ($variable in $settings.Keys) {
        [Environment]::SetEnvironmentVariable($variable, $previousEnvironment[$variable])
    }

    Remove-ComparisonCopy $comparison -Keep:$Keep
}

foreach ($brokerName in $brokers) {
    Write-Host ""
    Write-Host "== $brokerName" -ForegroundColor Cyan

    $baseResult = $results["base-$brokerName"]
    $changeResult = $results["change-$brokerName"]
    Write-VersionSummary "base" $baseResult
    Write-VersionSummary "change" $changeResult
    Write-Difference $baseResult $changeResult
}

Write-Host ""
Write-Host "Each round's scenario and missing messages are in $(Join-Path $comparison.WorkPath '<version>-<broker>.txt')"
