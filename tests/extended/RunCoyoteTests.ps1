param(
    [int] $Iterations = 5000,

    # Used to repeat a failed run
    [uint32] $Seed = 0
)

$ErrorActionPreference = "Stop"
$env:COYOTE_CLI_TELEMETRY_OPTOUT = "1"
$projectName = "Silverback.Tests.Extended.Coyote"
$projectFolder = Join-Path $PSScriptRoot $projectName
$outputFolder = Join-Path $projectFolder "bin/Release/net10.0"
$rewrittenFolder = Join-Path $outputFolder "rewritten"

function Invoke-Native([string] $Command, [string[]] $Arguments) {
    & $Command @Arguments

    if ($LASTEXITCODE -ne 0) {
        throw "$Command $($Arguments -join ' ') failed with exit code $LASTEXITCODE."
    }
}

Push-Location $PSScriptRoot

try {
    Invoke-Native dotnet @("tool", "restore")
    Invoke-Native dotnet @("build", $projectFolder, "-c", "Release")

    # Coyote would otherwise take the assemblies rewritten before as the ones to be rewritten
    if (Test-Path -LiteralPath $rewrittenFolder) {
        Remove-Item -LiteralPath $rewrittenFolder -Recurse -Force
    }

    Invoke-Native dotnet @("tool", "run", "coyote", "rewrite", (Join-Path $outputFolder "rewrite.coyote.json"))

    $source = Get-Content -LiteralPath (Join-Path $projectFolder "BrokerClientLifecycleTests.cs") -Raw
    $testNames = [regex]::Matches($source, '\[Test\]\s+public static async Task (\w+)\(') | ForEach-Object { $_.Groups[1].Value }
    $failedTests = @()

    foreach ($testName in $testNames) {
        $arguments = @(
            "tool", "run", "coyote", "test", (Join-Path $rewrittenFolder "$projectName.dll"), "-m", $testName, "-i", $Iterations)

        if ($Seed -ne 0) {
            $arguments += @("--seed", $Seed)
        }

        & dotnet @arguments

        if ($LASTEXITCODE -ne 0) {
            $failedTests += $testName
        }
    }

    if ($failedTests.Count -gt 0) {
        throw "Failed: $($failedTests -join ', '). The traces are in the Output folder beside the rewritten assemblies."
    }
}
finally {
    Pop-Location
}
